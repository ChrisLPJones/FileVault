using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;

namespace Backend.Services
{
    // The fixed list of security events. Callers pick one; free text never reaches the log line.
    public enum SecurityEvent
    {
        LoginFailed,
        LoginSuspended,
        LoginOk,
        TwoFactorFailed,
        RateLimited,
        PasswordChanged,
        TwoFactorChanged,
        ShareDenied,
        AccessDenied,
        PasswordCheckFailed,
        AccountCreated,
        LoginDelayed,
        TwoFactorDelayed,
    }

    // One warning line per security event, for a log collector (Wazuh) to match:
    //   FV_SECURITY event=<name> user=<username> ip=<address>
    // Never pass passwords, codes, tokens, cookies or request bodies in here: only the event, the
    // account's email and the request's connection.
    public sealed class SecurityEventLog(ILogger<SecurityEventLog> logger)
    {
        public const string UnknownUser = "unknown";
        private const int MaxUserLength = 64;

        public static string Name(SecurityEvent securityEvent) => securityEvent switch
        {
            SecurityEvent.LoginFailed => "login_failed",
            SecurityEvent.LoginSuspended => "login_suspended",
            SecurityEvent.LoginOk => "login_ok",
            SecurityEvent.TwoFactorFailed => "2fa_failed",
            SecurityEvent.RateLimited => "rate_limited",
            SecurityEvent.PasswordChanged => "password_changed",
            SecurityEvent.TwoFactorChanged => "2fa_changed",
            SecurityEvent.ShareDenied => "share_denied",
            SecurityEvent.AccessDenied => "access_denied",
            SecurityEvent.PasswordCheckFailed => "password_check_failed",
            SecurityEvent.AccountCreated => "account_created",
            SecurityEvent.LoginDelayed => "login_delayed",
            SecurityEvent.TwoFactorDelayed => "2fa_delayed",
            _ => "unknown_event",
        };

        // A logging failure must never break a request
        public void Log(SecurityEvent securityEvent, HttpContext http, string? user)
        {
            try
            {
                logger.LogWarning("FV_SECURITY event={Event} user={User} ip={Ip}",
                    Name(securityEvent), SanitiseUser(user), ClientIp(http));
            }
            catch
            {
                // Deliberately ignored
            }
        }

        // For call sites without the service injected: resolves it and reads the signed-in email
        // (unless another account is the subject) inside the same try/catch, so nothing here can
        // break a request
        public static void TryLog(SecurityEvent securityEvent, HttpContext http, string? user = null)
        {
            try
            {
                http.RequestServices.GetRequiredService<SecurityEventLog>().Log(securityEvent, http, user ?? EmailClaim(http.User));
            }
            catch
            {
                // Deliberately ignored
            }
        }

        // The email claim of a signed-in request (null when anonymous or absent)
        public static string? EmailClaim(ClaimsPrincipal? principal) =>
            principal?.Identity?.IsAuthenticated == true
                ? (principal.FindFirst(ClaimTypes.Email) ?? principal.FindFirst("email"))?.Value
                : null;

        // Only ASCII letters, digits and @ . _ + - survive (so no spaces, "=", quotes or line breaks
        // can forge fields or lines), at most 64 characters; "-" when nothing is left
        public static string SanitiseUser(string? user)
        {
            if (string.IsNullOrEmpty(user))
                return "-";

            var kept = new StringBuilder(Math.Min(user.Length, MaxUserLength));
            foreach (var c in user)
            {
                if (kept.Length >= MaxUserLength)
                    break;
                if (c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '@' or '.' or '_' or '+' or '-')
                    kept.Append(c);
            }
            return kept.Length == 0 ? "-" : kept.ToString();
        }

        // CF-Connecting-IP (set by Cloudflare; trustworthy only because the API port is reachable
        // just through the tunnel, see docs/DEPLOYMENT.md), else the connection's address, else "-".
        // X-Forwarded-For is never read.
        public static string ClientIp(HttpContext http)
        {
            var cf = http.Request.Headers["CF-Connecting-IP"];
            return ChooseIp(cf.Count == 1 ? cf[0] : null, http.Connection.RemoteIpAddress);
        }

        public static string ChooseIp(string? cfConnectingIp, IPAddress? remote)
        {
            var fromHeader = ParseStrict(cfConnectingIp);
            if (fromHeader != null)
                return Unwrap(fromHeader).ToString();
            return remote != null ? Unwrap(remote).ToString() : "-";
        }

        // A plain IPv4 or IPv6 literal and nothing else (no "1" shorthand, scope id, port or extra text)
        private static IPAddress? ParseStrict(string? text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > 45)
                return null;
            foreach (var c in text)
                if (!(c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F') or '.' or ':'))
                    return null;
            if (!text.Contains('.') && !text.Contains(':'))
                return null;
            return IPAddress.TryParse(text, out var ip) && ip.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6
                ? ip
                : null;
        }

        private static IPAddress Unwrap(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
    }
}
