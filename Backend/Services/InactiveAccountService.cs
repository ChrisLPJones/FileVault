namespace Backend.Services;

// Hosted mode only: warns, then removes, accounts that haven't been used for Hosted:InactiveDays
// (30). "Used" means signed in or had the app open (see DatabaseServices.TouchActivityAsync).
// Administrator, permanent and suspended accounts are skipped.
//
// Two phases per run:
//  1. Warn: accounts inactive for InactiveDays - WarningDays are marked warned in one statement
//     and, if email is set up, a confirmed address is emailed. An address that was never confirmed
//     is not mailed (it could be anyone's). The email is sent there and then; if that fails the
//     mark is cleared, so the account is warned again next run and never removed unwarned.
//  2. Remove: accounts inactive for InactiveDays that were warned at least WarningDays ago, so
//     everyone gets at least WarningDays of notice, even on the day hosted mode is first turned on.
//     Each is checked again inside the delete transaction, so someone who signed in meanwhile is
//     kept. An account with a confirmed address is only removed once the mail server took its warning.
// Each phase handles at most Hosted:MaxRemovalsPerRun accounts per run.
// Counts removals in the last 24 hours (in memory, per process) for Hosted:MaxRemovalsPerDay
public class RemovalTracker
{
    private readonly object _lock = new();
    private readonly Queue<DateTime> _removals = new();

    public int CountLastDay()
    {
        lock (_lock)
        {
            var cutoff = DateTime.UtcNow.AddDays(-1);
            while (_removals.Count > 0 && _removals.Peek() < cutoff)
                _removals.Dequeue();
            return _removals.Count;
        }
    }

    public void Record()
    {
        lock (_lock)
            _removals.Enqueue(DateTime.UtcNow);
    }
}

public class InactiveAccountService(
    DatabaseServices db,
    RemovalTracker tracker,
    AccountDeletionService deletion,
    AccountEmailService emails,
    IEmailSender sender,
    HostedOptions hosted,
    ILogger<InactiveAccountService> logger)
{
    public record RunResult(int Warned, int Removed);

    // onlyUsers narrows the run to those accounts; production passes null (everyone). It exists so
    // tests sharing a database with real accounts can't touch anyone else's.
    public async Task<RunResult> RunAsync(IReadOnlyCollection<Guid>? onlyUsers = null)
    {
        if (!hosted.IsHosted)
            return new RunResult(0, 0);

        var warnings = await db.ClaimInactivityWarningsAsync(hosted, hosted.MaxRemovalsPerRun, onlyUsers);
        // Several at once, each with its own time limit, so a slow or refused address holds up no other
        var failed = 0;
        await Parallel.ForEachAsync(warnings.Where(w => w.EmailVerified), new ParallelOptions { MaxDegreeOfParallelism = 5 },
            async (warning, _) =>
            {
                var due = DatabaseServices.RemovalDueAt(hosted, false, false, false, warning.LastActiveAt, warning.WarnedAt);
                var message = emails.InactivityWarning(warning.Email, warning.FirstName,
                    due ?? warning.WarnedAt.AddDays(hosted.WarningDays), hosted.InactiveDays, hosted.ContactEmail);
                try
                {
                    var timeout = TimeSpan.FromSeconds(hosted.WarningSendTimeoutSeconds);
                    using var cancel = new CancellationTokenSource(timeout);
                    await sender.SendAsync(message, cancel.Token).WaitAsync(timeout);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    // Only the kind of error: mail errors often quote the address
                    logger.LogWarning("Sending the inactivity warning to account {UserId} failed ({Error}); it will be tried again",
                        warning.UserId, ex.GetType().Name);
                    try
                    {
                        await db.ClearInactivityWarningAsync(warning.UserId);
                    }
                    catch (Exception clearError)
                    {
                        // Must not stop the warnings to the other accounts
                        logger.LogError(clearError, "Could not clear the inactivity warning mark of account {UserId}: it was not told by email", warning.UserId);
                    }
                }
            });

        if (warnings.Count >= hosted.MaxRemovalsPerRun)
            logger.LogWarning("{Count} accounts were warned in one run (the per-run limit): check that this many inactive accounts is expected",
                warnings.Count);

        var removed = 0;
        var remainingToday = hosted.MaxRemovalsPerDay - tracker.CountLastDay();
        if (remainingToday <= 0)
        {
            logger.LogWarning("Daily limit of {Max} inactive-account removals reached; no more accounts will be removed today",
                hosted.MaxRemovalsPerDay);
            return new RunResult(warnings.Count - failed, 0);
        }

        foreach (var userId in await db.GetAccountsDueForRemovalAsync(hosted, Math.Min(hosted.MaxRemovalsPerRun, remainingToday), onlyUsers))
        {
            try
            {
                var result = await deletion.DeleteAsync(userId, hosted);
                if (result.Success)
                {
                    removed++;
                    tracker.Record();
                }
                else if (result.StatusCode != 409)
                    logger.LogWarning("Removing inactive account {UserId} failed: {Message}", userId, result.Message);
            }
            catch (Exception ex)
            {
                // Keep going: one failure shouldn't stop the others (it is tried again next run)
                logger.LogError(ex, "Removing inactive account {UserId} failed", userId);
            }
        }

        return new RunResult(warnings.Count - failed, removed);
    }
}
