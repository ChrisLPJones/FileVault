using Backend.Models;
using Microsoft.Data.SqlClient;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace Backend.Services
{
    public class AuthServices
    {
        public const string RefreshCookieName = "fv_refresh";

        private readonly IConfiguration _config;
        public AuthServices(IConfiguration config)
        {
            _config = config;
        }

        // Returns an error message if the password doesn't meet the policy
        public static string? ValidatePassword(string? password)
        {
            if (string.IsNullOrEmpty(password) || password.Length < 8)
                return "Password must be at least 8 characters";
            // BCrypt only uses the first 72 bytes
            if (Encoding.UTF8.GetByteCount(password) > 72)
                return "Password must be 72 bytes or fewer";
            if (!password.Any(char.IsUpper) || !password.Any(char.IsLower) || !password.Any(char.IsDigit))
                return "Password must contain an uppercase letter, a lowercase letter and a number";
            return null;
        }

        // Returns an error message if the name/email can't be used
        public static string? ValidateAccount(string? firstName, string? lastName, string? email)
        {
            firstName = firstName?.Trim();
            lastName = lastName?.Trim();
            email = email?.Trim();

            if (string.IsNullOrEmpty(firstName) || firstName.Length > 50)
                return "First name is required (50 characters or fewer)";
            // Last name is optional (some people have one name, and accounts from before names existed have none)
            if (lastName?.Length > 50)
                return "Last name must be 50 characters or fewer";
            if (string.IsNullOrEmpty(email) || email.Length > 100)
                return "Email must be 100 characters or fewer";

            var at = email.IndexOf('@');
            if (at < 1 || at != email.LastIndexOf('@') || at == email.Length - 1 || email.Contains(' '))
                return "Email is invalid";

            return null;
        }

        // Hashes the user's password and registers them in the database
        public async Task<RegisterResult> HashAndRegisterUser(UserModel user, DatabaseServices db, HostedOptions? hosted = null)
        {
            // The site-wide sign-up limits exist only in hosted mode
            var (perHour, perDay) = hosted is { IsHosted: true } ? (hosted.MaxSignupsPerHour, hosted.MaxSignupsPerDay) : (0, 0);
            // Checked before the hashing, which is slow on purpose, and again under the lock by RegisterUser
            if (await db.SignupsPausedAsync(perHour, perDay))
                return RegisterResult.SignupsPaused;

            user.Password = BCrypt.Net.BCrypt.HashPassword(user.Password);
            return await db.RegisterUser(user, perHour, perDay);
        }

        // Hashes a plain-text password using BCrypt
        public string GeneratePasswordHash(string password)
        {
            return BCrypt.Net.BCrypt.HashPassword(password);
        }

        // Generates a short-lived JWT access token for a valid user. issuedAt is what AccessTokenGate
        // compares with TokensValidAfter: a caller that signs someone in passes the time taken before
        // the database work that authorised it, so a token made while a reset or an undo commits
        // counts as older. The lifetime runs from it unless `expires` is given.
        public string GetJWTToken(UserModel user, DateTime? issuedAt = null, DateTime? expires = null)
        {
            var jwtConfig = _config.GetSection("Jwt");

            var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtConfig["Key"] ?? throw new InvalidOperationException("Jwt:Key is not set.")));
            var credentials = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256);

            var now = issuedAt ?? DateTime.UtcNow;
            var claims = new[]
            {
                new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
                new Claim(JwtRegisteredClaimNames.Email, user.Email),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
                // Issue time to the millisecond, for AccessTokenGate
                new Claim(AccessTokenGate.IssuedAtMillisecondsClaim,
                    new DateTimeOffset(now).ToUnixTimeMilliseconds().ToString(), ClaimValueTypes.Integer64)
            };

            var tokenDescriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(claims),
                IssuedAt = now,
                NotBefore = now,
                Expires = expires ?? now.AddMinutes(jwtConfig.GetValue("ExpireMinutes", 15)),
                Issuer = jwtConfig["Issuer"],
                Audience = jwtConfig["Audience"],
                SigningCredentials = credentials,
            };

            var handler = new JwtSecurityTokenHandler();
            var token = handler.CreateToken(tokenDescriptor);
            return handler.WriteToken(token);
        }

        // The presented access token again with the account's current name and email: same issue time
        // and expiry, so renaming or changing address can't keep a token alive or make it newer than
        // a change that ends it. (A token without the claims counts as the oldest there can be.)
        public string RefreshClaims(UserModel user, ClaimsPrincipal presented)
        {
            var issuedAt = long.TryParse(presented.FindFirst(AccessTokenGate.IssuedAtMillisecondsClaim)?.Value, out var ms)
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime
                : DateTime.UnixEpoch;
            var expires = long.TryParse(presented.FindFirst(JwtRegisteredClaimNames.Exp)?.Value, out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
                : DateTime.UtcNow;
            return GetJWTToken(user, issuedAt, expires);
        }

        // Validates credentials by email address.
        // What login answers (with suspended: true) for a suspended account
        public const string SuspendedMessage = "This account has been suspended";

        // Returns the user, or null if the email/password is wrong. Doesn't record a login: that happens
        // when a session is issued (see DatabaseServices.UpdateUserLastLogin).
        public async Task<UserModel?> ValidateUser(LoginModel user, DatabaseServices db) =>
            (await CheckLoginAsync(user, db)).Valid;

        // Like ValidateUser, but also returns the account found by the identifier (null when there is
        // none) even if the password was wrong, so the caller can log which account was attacked
        public async Task<(UserModel? Valid, UserModel? Account)> CheckLoginAsync(LoginModel user, DatabaseServices db)
        {
            var identifier = user.Identifier;
            var userRecord = await db.GetUserByEmail(identifier);

            // SQL Server treats some other spellings as equal (e.g. full-width letters). Only the address
            // itself counts, so the failure limit, which is per address as typed, can't be multiplied.
            if (userRecord != null && !string.Equals(userRecord.Email.Trim(), identifier.Trim(), StringComparison.OrdinalIgnoreCase))
                userRecord = null;

            if (userRecord == null)
            {
                // Spend the same time as a real check so response timing doesn't reveal which accounts exist
                BCrypt.Net.BCrypt.Verify(user.Password, DummyHash);
                return (null, null);
            }

            if (!BCrypt.Net.BCrypt.Verify(user.Password, userRecord.Password))
                return (null, userRecord);

            return (userRecord, userRecord);
        }

        private static readonly string DummyHash = BCrypt.Net.BCrypt.HashPassword(Guid.NewGuid().ToString());



        // Hash a refresh token for storage; the raw token only ever lives in the cookie
        private static string HashToken(string token) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

        private TimeSpan RefreshLifetime => TimeSpan.FromDays(_config.GetValue("Jwt:RefreshDays", 7));

        // Create a refresh token for the user in a new session (see Active sessions) and set it as an
        // httpOnly cookie, retiring any refresh token this browser already had. Used for sign-in;
        // rotation is RotateRefreshTokenAsync.
        public async Task<Guid?> IssueRefreshTokenAsync(string userId, DatabaseServices db, HttpContext http,
            DatabaseServices.UserAuthState? seen = null)
        {
            var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var expiresAt = DateTime.UtcNow.Add(RefreshLifetime);
            var ipAddress = DeviceDescription.IpAddress(http);

            if (http.Request.Cookies.TryGetValue(RefreshCookieName, out var previous) && !string.IsNullOrEmpty(previous))
                await db.RevokeRefreshTokenAsync(HashToken(previous));

            var sessionId = await db.CreateSessionAsync(
                userId, DeviceDescription.FromUserAgent(http.Request.Headers.UserAgent), ipAddress);

            // Null means refused (the user is suspended or gone, or changed since `seen` was read). Rotation doesn't come through here: it
            // consumes the old token and stores the new one in one transaction (RotateRefreshTokenAsync)
            if (!await db.StoreRefreshTokenAsync(userId, sessionId, HashToken(token), expiresAt, seen))
                return null;

            await FinishRefreshTokenAsync(userId, db, http, token, expiresAt);
            return sessionId;
        }

        // Signing in, and renewing the access token while the app is open, count as use (hosted mode's
        // inactivity clock); written at most about hourly. Then hand the browser its new cookie.
        private async Task FinishRefreshTokenAsync(string userId, DatabaseServices db, HttpContext http, string token, DateTime expiresAt)
        {
            await BestEffortAsync(http, () => db.TouchActivityAsync(userId));
            http.Response.Cookies.Append(RefreshCookieName, token, AccountCookieOptions(http, expiresAt));
        }

        // For bookkeeping after the new token is committed: failing the request now would lose the
        // new cookie, and the old one, used again later, would sign every session out
        private static async Task BestEffortAsync(HttpContext http, Func<Task> write)
        {
            try
            {
                await write();
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
            {
                http.RequestServices.GetRequiredService<ILogger<AuthServices>>()
                    .LogError(ex, "Couldn't record that a session was used");
            }
        }

        // The session the request's refresh cookie belongs to, or null without a known cookie
        public async Task<Guid?> CurrentSessionIdAsync(DatabaseServices db, HttpContext http) =>
            http.Request.Cookies.TryGetValue(RefreshCookieName, out var token) && !string.IsNullOrEmpty(token)
                ? await db.GetSessionIdForTokenAsync(HashToken(token))
                : null;

        public static void ClearRefreshCookie(HttpContext http) =>
            http.Response.Cookies.Delete(RefreshCookieName, AccountCookieOptions(http, null));

        // httpOnly so scripts can't read it; scoped to /user so it's only sent to account endpoints.
        // Secure on HTTPS requests (behind a proxy, see ForwardedHeaders:Enabled), or always with
        // Jwt:SecureRefreshCookie.
        internal static CookieOptions AccountCookieOptions(HttpContext http, DateTime? expiresAt) => new()
        {
            HttpOnly = true,
            Secure = http.Request.IsHttps ||
                http.RequestServices.GetRequiredService<IConfiguration>().GetValue("Jwt:SecureRefreshCookie", false),
            SameSite = SameSiteMode.Strict,
            Path = "/user",
            Expires = expiresAt
        };

        // Exchange the refresh cookie for a new access token and a new refresh cookie.
        // User is null if the cookie is missing, expired, revoked or unknown. RacedWithinGrace is true
        // when the token was just rotated away and could not be replaced (e.g. a second tab refreshing at
        // the same moment): the caller must not clear the cookie then, as it holds the winner's fresh token.
        public async Task<(UserModel? User, bool RacedWithinGrace)> RotateRefreshTokenAsync(DatabaseServices db, HttpContext http)
        {
            if (!http.Request.Cookies.TryGetValue(RefreshCookieName, out var token) || string.IsNullOrEmpty(token))
                return (null, false);

            // The client gave up on this request (a timeout, then a retry): change nothing, so it can't
            // replace the token its own retry is getting. Transient for the client.
            if (http.RequestAborted.IsCancellationRequested)
                return (null, true);

            // The old token is consumed and the new one stored in one transaction, so a request racing
            // this one never sees the old token revoked without its replacement
            var newToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var newExpiresAt = DateTime.UtcNow.Add(RefreshLifetime);
            var use = await db.ConsumeAndReplaceRefreshTokenAsync(HashToken(token), HashToken(newToken), newExpiresAt,
                DeviceDescription.IpAddress(http), DeviceDescription.FromUserAgent(http.Request.Headers.UserAgent));
            if (use == null)
                return (null, false);

            if (!use.Valid)
            {
                // Signed out on purpose (logout, or the session was signed out from another
                // device): just refuse it. Only a rotated-away token suggests theft.
                if (use.SessionId != null && !use.Replaced)
                    return (null, false);

                // A used token being presented again outside the short grace window (two tabs
                // refreshing at once) suggests it was stolen: end every session for this user.
                var grace = TimeSpan.FromSeconds(_config.GetValue("Jwt:RefreshReuseGraceSeconds", 30));
                if (use.SinceRevoked >= grace)
                {
                    await db.RevokeAllRefreshTokensAsync(use.UserId);
                    return (null, false);
                }
                // Within the window a rotated-away token still gets in (the new cookie may have been
                // lost to a reload or an aborted request): the session's live token is replaced, so
                // there is still only one per session and a replay is caught by the next refresh.
                // Refused (the session was signed out meanwhile, or another call won): the client retries once.
                if (use.Replaced && use.SessionId != null)
                {
                    if (http.RequestAborted.IsCancellationRequested)
                        return (null, true);

                    var rejoining = await db.GetUserByUserId(use.UserId);
                    if (rejoining == null || (await db.GetUserAuthStateAsync(use.UserId)).Suspended)
                        return (null, false);

                    if (await db.ReplaceSessionTokenWithinGraceAsync(use.UserId, use.SessionId.Value, HashToken(newToken),
                            newExpiresAt, use.UserTokensValidAfter))
                    {
                        await BestEffortAsync(http, () => db.TouchSessionAsync(use.SessionId.Value, DeviceDescription.IpAddress(http)));
                        await FinishRefreshTokenAsync(use.UserId, db, http, newToken, newExpiresAt);
                        return (rejoining, false);
                    }
                }
                return (null, true);
            }

            // Not stored: the user is suspended (their tokens were cut meanwhile): 401 and clear the cookie
            if (!use.Stored)
                return (null, false);

            await FinishRefreshTokenAsync(use.UserId, db, http, newToken, newExpiresAt);
            return (use.User, false);
        }

        // Revoke the refresh token in the request's cookie (logout)
        public async Task RevokeRefreshCookieAsync(DatabaseServices db, HttpContext http)
        {
            if (http.Request.Cookies.TryGetValue(RefreshCookieName, out var token) && !string.IsNullOrEmpty(token))
                await db.RevokeRefreshTokenAsync(HashToken(token));

            ClearRefreshCookie(http);
        }
    }
}
