using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Backend.Services;

// A cookie saying "the password of this account was given in this browser", set after a sign-in that got
// all the way through and after a password reset by email link. It also records which two-factor setup a
// code was entered for here; only while that is still the account's setup does the browser get its own
// count of wrong codes. It only picks which count of wrong attempts is used, so that someone guessing
// elsewhere can't make the owner wait. It never takes the place of the password or the code, and a cookie
// that is missing, forged, expired, another account's or older than a password change counts as none.
//
// The value holds up to MaxAccounts entries (several accounts can share a browser), each a random
// browser ID, the account, a short hash of that two-factor setup (zeros if no code was entered), and
// when it was issued and expires, sealed with a key derived from the master key (so a master key
// rotation forgets every browser).
public sealed class RememberedBrowser(SecretProtector protector, TimeProvider clock)
{
    public const string CookieName = "fv_browser";
    public const int MaxAccounts = 5;
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(180);

    private const string Context = "remembered-browser";
    private const int PayloadSize = 56;
    private const int EnrolmentSize = 8;
    private const int MaxCookieLength = 2000;

    private readonly record struct Entry(Guid UserId, Guid BrowserId, long IssuedMs, long ExpiresMs, byte[] Enrolment,
        string Sealed);

    // Identifies one two-factor setup: turning it off and on again makes a new secret
    public static byte[] EnrolmentOf(string protectedTotpSecret) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(protectedTotpSecret))[..EnrolmentSize];

    // The ID this browser is remembered by for the account, or null. validAfter is the account's
    // TokensValidAfter: a password change, reset or suspension ends what was remembered before it.
    public string? Find(HttpContext http, Guid? userId, DateTime? validAfter) =>
        Find(http, userId, validAfter, null, out _);

    // passedTwoFactor: a code of this enrolment (EnrolmentOf) has been entered in this browser
    public string? Find(HttpContext http, Guid? userId, DateTime? validAfter, byte[]? enrolment,
        out bool passedTwoFactor)
    {
        passedTwoFactor = false;
        var since = validAfter is { } at
            ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)).ToUnixTimeMilliseconds()
            : long.MinValue;
        // Every entry is opened whether or not there is an account, so both take as long
        foreach (var entry in Read(http))
            if (entry.UserId == userId && entry.IssuedMs >= since)
            {
                passedTwoFactor = enrolment != null && entry.Enrolment.AsSpan().SequenceEqual(enrolment);
                return entry.BrowserId.ToString("N");
            }
        return null;
    }

    // Remember this browser for the account, keeping its ID (and the setup a code was entered for) if
    // the caller found one. enrolment: a code of this setup was just proved here.
    public void Remember(HttpContext http, Guid userId, string? browserId = null, byte[]? enrolment = null)
    {
        var now = clock.GetUtcNow();
        var expires = now.Add(Lifetime);

        var id = browserId == null ? new Guid(RandomNumberGenerator.GetBytes(16)) : Guid.Parse(browserId);
        var known = Read(http);
        var payload = new byte[PayloadSize];
        userId.TryWriteBytes(payload);
        id.TryWriteBytes(payload.AsSpan(16));
        (enrolment ?? known.FirstOrDefault(e => e.UserId == userId && e.BrowserId == id).Enrolment)
            ?.CopyTo(payload.AsSpan(48));
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(32), now.ToUnixTimeMilliseconds());
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(40), expires.ToUnixTimeMilliseconds());

        var entries = known.Where(e => e.UserId != userId).Select(e => e.Sealed)
            .Prepend(protector.Protect(payload, Context, SecretProtector.Purpose.RememberedBrowser))
            .Take(MaxAccounts);
        Write(http, string.Join('.', entries), expires);
    }

    // For a deleted account: its entry goes, other accounts' stay
    public void Forget(HttpContext http, Guid userId)
    {
        var others = Read(http).Where(e => e.UserId != userId).ToList();
        if (others.Count == 0)
            http.Response.Cookies.Delete(CookieName, AuthServices.AccountCookieOptions(http, null));
        else
            Write(http, string.Join('.', others.Select(e => e.Sealed)),
                DateTimeOffset.FromUnixTimeMilliseconds(others.Max(e => e.ExpiresMs)));
    }

    private static void Write(HttpContext http, string value, DateTimeOffset expires) =>
        http.Response.Cookies.Append(CookieName, value, AuthServices.AccountCookieOptions(http, expires.UtcDateTime));

    // The entries that are genuine and not expired
    private List<Entry> Read(HttpContext http)
    {
        var entries = new List<Entry>();
        if (!http.Request.Cookies.TryGetValue(CookieName, out var value) || value.Length > MaxCookieLength)
            return entries;

        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        foreach (var part in value.Split('.').Take(MaxAccounts))
        {
            byte[] payload;
            try
            {
                payload = protector.Unprotect(part, Context, SecretProtector.Purpose.RememberedBrowser);
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException)
            {
                continue;
            }

            if (payload.Length != PayloadSize)
                continue;
            var entry = new Entry(new Guid(payload.AsSpan(0, 16)), new Guid(payload.AsSpan(16, 16)),
                BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(32)),
                BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(40)), payload[48..], part);
            if (entry.ExpiresMs > now)
                entries.Add(entry);
        }
        return entries;
    }
}
