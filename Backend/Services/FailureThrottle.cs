using System.Security.Cryptography;
using System.Text;

namespace Backend.Services;

// What is being counted. Each bucket has its own limit and keys.
public enum ThrottleBucket
{
    SignIn,          // wrong passwords at sign-in, per submitted email (or remembered browser)
    TwoFactor,       // wrong codes at the second sign-in step, per account (or remembered browser)
    ConfirmPassword, // wrong current passwords while signed in, per account
    ConfirmCode,     // wrong authenticator codes while signed in, per account
    AddressEmail,    // emails sent to one address, per address and purpose
    PasswordChange   // password changes made while signed in (successful ones), per account
}

// Counts failed attempts (and emails sent) per key, in memory. The two sign-in buckets make each
// further failure wait longer (see SignInDelays). The others allow a number in a fixed window; their
// settings are RateLimiting:<name>:PermitLimit and :WindowSeconds (0 or less is refused at start-up).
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

    private record struct Entry(int Count, DateTimeOffset Expires, DateTimeOffset BlockedUntil = default);

    public static (string Name, int Limit, int WindowSeconds) Settings(ThrottleBucket bucket) => bucket switch
    {
        ThrottleBucket.ConfirmPassword or ThrottleBucket.ConfirmCode => ("confirm-failures", 10, 900),
        ThrottleBucket.PasswordChange => ("password-changes", 5, 3600),
        _ => ("address-email", 5, 3600),
    };

    // Upper case first: spellings that compare equal ignoring case then share one key
    public static string NormaliseEmail(string email) => email.Trim().ToUpperInvariant().ToLowerInvariant();

    // Counts one attempt and returns true, or returns false (counting nothing) with how long to wait
    public bool TryAcquire(ThrottleBucket bucket, string key, out TimeSpan retryAfter) =>
        TryAcquire(bucket, key, out retryAfter, out _);

    // delayStarted is the wait that this attempt, should it fail, leaves behind (sign-in buckets only)
    public bool TryAcquire(ThrottleBucket bucket, string key, out TimeSpan retryAfter, out TimeSpan delayStarted)
    {
        delayStarted = TimeSpan.Zero;
        if (bucket is ThrottleBucket.SignIn or ThrottleBucket.TwoFactor)
            return TryAcquireDelayed(Hash(bucket, key), out retryAfter, out delayStarted);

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

    private bool TryAcquireDelayed(string hashed, out TimeSpan retryAfter, out TimeSpan delayStarted)
    {
        var delays = SignInDelays.From(config);

        lock (_lock)
        {
            var now = clock.GetUtcNow();
            if (!_entries.TryGetValue(hashed, out var entry) || entry.Expires <= now)
            {
                if (_entries.Count >= MaxEntries)
                    Trim(now);
                entry = new Entry(0, now);
            }

            // Refused attempts count nothing and don't lengthen the wait
            if (now < entry.BlockedUntil)
            {
                retryAfter = entry.BlockedUntil - now;
                delayStarted = TimeSpan.Zero;
                return false;
            }

            // Counted, and the wait set, before the attempt is checked: parallel ones can't get past it
            var count = Math.Min(entry.Count + 1, 1_000_000);
            delayStarted = delays.After(count);
            _entries[hashed] = new Entry(count, now + delays.ResetAfter, now + delayStarted);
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

// How many of one kind of long operation each key may have running at once
public abstract class DownloadSlots(IConfiguration config, string setting, int defaultLimit = DownloadSlots.DefaultLimit)
{
    public const int DefaultLimit = 2;

    private readonly Dictionary<string, int> _active = new();
    private readonly object _lock = new();

    // A slot to dispose when the download ends, or null when the key already has the limit running
    public IDisposable? TryEnter(string key)
    {
        var limit = config.GetValue(setting, defaultLimit);
        lock (_lock)
        {
            var active = _active.GetValueOrDefault(key);
            if (active >= limit)
                return null;
            _active[key] = active + 1;
        }
        return new Slot(this, key);
    }

    private void Leave(string key)
    {
        lock (_lock)
        {
            if (_active.GetValueOrDefault(key) <= 1)
                _active.Remove(key);
            else
                _active[key]--;
        }
    }

    private sealed class Slot(DownloadSlots owner, string key) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
                owner.Leave(key);
        }
    }
}

// Folder-zip downloads on share links, per client address (RateLimiting:share-zip:PermitLimit, default 2)
public sealed class ShareZipLimiter(IConfiguration config) : DownloadSlots(config, "RateLimiting:share-zip:PermitLimit");

// Zip downloads by signed-in users, per account (RateLimiting:user-zip:PermitLimit, default 2)
public sealed class UserZipLimiter(IConfiguration config) : DownloadSlots(config, "RateLimiting:user-zip:PermitLimit");

// Copies by signed-in users, per account: each is checked against the quota and item limit on its own,
// so one at a time by default (RateLimiting:user-copy:PermitLimit)
public sealed class UserCopyLimiter(IConfiguration config) : DownloadSlots(config, "RateLimiting:user-copy:PermitLimit", 1);

// Restores from the recycle bin, per account, for the same reason (RateLimiting:user-restore:PermitLimit)
public sealed class UserRestoreLimiter(IConfiguration config) : DownloadSlots(config, "RateLimiting:user-restore:PermitLimit", 1);
