using System.Threading.RateLimiting;

namespace Backend.Services;

// How many of one kind of request each key may have running at once, with a short, bounded queue for
// the rest (RateLimiting:<name>:PermitLimit, :QueueLimit and :WaitSeconds, per key)
public abstract class QueuedSlots : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter;
    private readonly TimeSpan _wait;

    protected QueuedSlots(IConfiguration config, string name, int permits, int queue)
    {
        _wait = TimeSpan.FromSeconds(config.GetValue($"RateLimiting:{name}:WaitSeconds", 10));
        _limiter = PartitionedRateLimiter.Create<string, string>(key => RateLimitPartition.GetConcurrencyLimiter(key, _ =>
            new ConcurrencyLimiterOptions
            {
                PermitLimit = config.GetValue($"RateLimiting:{name}:PermitLimit", permits),
                QueueLimit = config.GetValue($"RateLimiting:{name}:QueueLimit", queue),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst
            }));
    }

    // A slot to dispose when the request is done, or null when the queue is full or the wait ran out
    public async Task<IDisposable?> EnterAsync(string key, CancellationToken aborted = default)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        waiting.CancelAfter(_wait);
        try
        {
            var lease = await _limiter.AcquireAsync(key, 1, waiting.Token);
            if (lease.IsAcquired)
                return lease;
            lease.Dispose();
            return null;
        }
        catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _limiter.Dispose();
        GC.SuppressFinalize(this);
    }
}

// The full file list and recycle bin, together, per account: each holds every item in memory
public sealed class ListingSlots(IConfiguration config) : QueuedSlots(config, "listing", 2, 8);

// A shared folder's page, per share link
public sealed class ShareListingSlots(IConfiguration config) : QueuedSlots(config, "share-listing", 2, 16);

// One of those at a time for each visitor's address, so one visitor can't fill a link's queue. Another
// tab's request waits here, without taking a place in the link's queue. Not configurable.
public sealed class ShareVisitorSlots() : QueuedSlots(new ConfigurationBuilder().Build(), "share-visitor", 1, 2);
