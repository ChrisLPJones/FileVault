namespace Backend.Services;

// Hosted mode only: warns, then removes, accounts that haven't been used for Hosted:InactiveDays
// (30). "Used" means signed in or had the app open (see DatabaseServices.TouchActivityAsync).
// Administrator, permanent and suspended accounts are skipped.
//
// Two phases per run:
//  1. Warn: accounts inactive for InactiveDays - WarningDays are picked and, if email is set up,
//     a confirmed address is emailed. An account is marked warned only after the mail server took
//     its message, so a failure, a shutdown or a database error at any point leaves it unmarked and
//     never removed unwarned (at worst the email is sent twice). An address that was never confirmed
//     is not mailed (it could be anyone's): those accounts are marked straight away.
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

        var candidates = await db.GetInactivityWarningCandidatesAsync(hosted, hosted.MaxRemovalsPerRun, onlyUsers);
        var warned = 0;
        // Several at once, each with its own time limit, so a slow or refused address holds up no other
        await Parallel.ForEachAsync(candidates, new ParallelOptions { MaxDegreeOfParallelism = 5 },
            async (candidate, _) =>
            {
                try
                {
                    if (candidate.EmailVerified)
                    {
                        var due = DatabaseServices.RemovalDueAt(hosted, false, false, false, candidate.LastActiveAt, DateTime.UtcNow);
                        var message = emails.InactivityWarning(candidate.Email, candidate.FirstName,
                            due!.Value, hosted.InactiveDays, hosted.ContactEmail);
                        var timeout = TimeSpan.FromSeconds(hosted.WarningSendTimeoutSeconds);
                        using var cancel = new CancellationTokenSource(timeout);
                        await sender.SendAsync(message, cancel.Token).WaitAsync(timeout);
                    }
                    if (await db.MarkInactivityWarnedAsync(candidate.UserId, hosted))
                        Interlocked.Increment(ref warned);
                }
                catch (Exception ex)
                {
                    // Only the kind of error: mail errors often quote the address. Must not stop the
                    // warnings to the other accounts.
                    logger.LogWarning("The inactivity warning for account {UserId} failed ({Error}); it will be tried again",
                        candidate.UserId, ex.GetType().Name);
                }
            });

        if (candidates.Count >= hosted.MaxRemovalsPerRun)
            logger.LogWarning("{Count} accounts were due a warning in one run (the per-run limit): check that this many inactive accounts is expected",
                candidates.Count);

        var removed = 0;
        var remainingToday = hosted.MaxRemovalsPerDay - tracker.CountLastDay();
        if (remainingToday <= 0)
        {
            logger.LogWarning("Daily limit of {Max} inactive-account removals reached; no more accounts will be removed today",
                hosted.MaxRemovalsPerDay);
            return new RunResult(warned, 0);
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

        return new RunResult(warned, removed);
    }
}
