using System.Security.Cryptography;
using System.Text;

namespace Backend.Services;

// What is being counted. Each bucket has its own limit and keys.
public enum ThrottleBucket
{
    SignIn,          // wrong passwords at sign-in, per submitted email
    TwoFactor,       // wrong codes at the second sign-in step, per account
    ConfirmPassword, // wrong current passwords while signed in, per account
    ConfirmCode,     // wrong authenticator codes while signed in, per account
    AddressEmail     // emails sent to one address, per address and purpose
}

// Counts failed attempts (and emails sent) per key in a fixed window, in memory. Settings are
// RateLimiting:<name>:PermitLimit and :WindowSeconds (0 or less is refused at start-up).
//
// An attempt is counted when it starts, so parallel requests can't all get past the limit; a
// success calls Reset, which leaves only the failures counted. Keys are stored hashed (fixed size,
// whatever was typed) and the number of entries is bounded.
public sealed class FailureThrottle(IConfiguration config, TimeProvider clock)
{
    public const int DefaultMaxEntries = 100_000;

    private readonly Dictionary<string, Entry> _entries = new();
    private readonly object _lock = new();

    public int MaxEntries { get; init; } = DefaultMaxEntries;

    private record struct Entry(int Count, DateTimeOffset Expires);

    public static (string Name, int Limit, int WindowSeconds) Settings(ThrottleBucket bucket) => bucket switch
    {
        ThrottleBucket.SignIn => ("signin-failures", 50, 3600),
        ThrottleBucket.TwoFactor => ("2fa-failures", 20, 3600),
        ThrottleBucket.ConfirmPassword or ThrottleBucket.ConfirmCode => ("confirm-failures", 10, 900),
        _ => ("address-email", 5, 3600),
    };

    public static string NormaliseEmail(string email) => email.Trim().ToLowerInvariant();

    // Counts one attempt and returns true, or returns false (counting nothing) with how long to wait
    public bool TryAcquire(ThrottleBucket bucket, string key, out TimeSpan retryAfter)
    {
        var (name, defaultLimit, defaultWindow) = Settings(bucket);
        var limit = config.GetValue($"RateLimiting:{name}:PermitLimit", defaultLimit);
        var window = TimeSpan.FromSeconds(config.GetValue($"RateLimiting:{name}:WindowSeconds", defaultWindow));
        var hashed = Hash(bucket, key);

        lock (_lock)
        {
            var now = clock.GetUtcNow();
            if (!_entries.TryGetValue(hashed, out var entry) || entry.Expires <= now)
            {
                if (_entries.Count >= MaxEntries)
                    Trim(now);
                entry = new Entry(0, now + window);
            }

            if (entry.Count >= limit)
            {
                retryAfter = entry.Expires - now;
                return false;
            }

            _entries[hashed] = entry with { Count = entry.Count + 1 };
            retryAfter = TimeSpan.Zero;
            return true;
        }
    }

    public void Reset(ThrottleBucket bucket, string key)
    {
        var hashed = Hash(bucket, key);
        lock (_lock)
            _entries.Remove(hashed);
    }

    public int Count
    {
        get { lock (_lock) return _entries.Count; }
    }

    // Full: drop expired entries, then the least-used tenth (so a flood of new keys pushes out each
    // other before the keys that are being attacked)
    private void Trim(DateTimeOffset now)
    {
        foreach (var key in _entries.Where(e => e.Value.Expires <= now).Select(e => e.Key).ToList())
            _entries.Remove(key);

        var excess = _entries.Count - (MaxEntries - Math.Max(1, MaxEntries / 10));
        if (excess > 0)
            foreach (var key in _entries.OrderBy(e => e.Value.Count).ThenBy(e => e.Value.Expires)
                         .Take(excess).Select(e => e.Key).ToList())
                _entries.Remove(key);
    }

    private static string Hash(ThrottleBucket bucket, string key) =>
        $"{(int)bucket}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))}";
}

// How many folder-zip downloads each client address may have running at once on share links
// (RateLimiting:share-zip:PermitLimit, default 2)
public sealed class ShareZipLimiter(IConfiguration config)
{
    public const int DefaultLimit = 2;

    private readonly Dictionary<string, int> _active = new();
    private readonly object _lock = new();

    // A slot to dispose when the download ends, or null when the address already has the limit running
    public IDisposable? TryEnter(string clientKey)
    {
        var limit = config.GetValue("RateLimiting:share-zip:PermitLimit", DefaultLimit);
        lock (_lock)
        {
            var active = _active.GetValueOrDefault(clientKey);
            if (active >= limit)
                return null;
            _active[clientKey] = active + 1;
        }
        return new Slot(this, clientKey);
    }

    private void Leave(string clientKey)
    {
        lock (_lock)
        {
            if (_active.GetValueOrDefault(clientKey) <= 1)
                _active.Remove(clientKey);
            else
                _active[clientKey]--;
        }
    }

    private sealed class Slot(ShareZipLimiter owner, string key) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
                owner.Leave(key);
        }
    }
}
