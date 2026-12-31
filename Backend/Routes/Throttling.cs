using Backend.Services;

namespace Backend.Routes
{
    // The answer when a FailureThrottle bucket is full
    public static class Throttling
    {
        public static IResult TooManyAttempts(HttpContext http, TimeSpan retryAfter, string? user = null)
        {
            var log = http.RequestServices.GetRequiredService<SecurityEventLog>();
            log.Log(SecurityEvent.RateLimited, http, user ?? SecurityEventLog.EmailClaim(http.User));
            http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
            return Results.Json(new { error = "Too many attempts. Please try again later." }, statusCode: 429);
        }

        // What a sign-in step counts against. From the address the account last signed in from that is
        // the higher limit for that account and address; from anywhere else, the account's limit.
        public static (ThrottleBucket Bucket, string Key) SignInKey(ThrottleBucket bucket, ThrottleBucket knownAddressBucket,
            string account, string? lastLoginIp, System.Net.IPAddress? current) =>
            ClientIpKey.SameClient(lastLoginIp, current)
                ? (knownAddressBucket, $"{account}|{ClientIpKey.From(current)}")
                : (bucket, account);

        // After a new password: clear the account's counts of failed sign-ins and codes
        public static async Task ResetSignInLimitsAsync(HttpContext http, DatabaseServices db, string userId, string email)
        {
            var throttle = http.RequestServices.GetRequiredService<FailureThrottle>();
            var account = FailureThrottle.NormaliseEmail(email);
            throttle.Reset(ThrottleBucket.SignIn, account);
            throttle.Reset(ThrottleBucket.TwoFactor, userId);

            if (System.Net.IPAddress.TryParse(await db.GetLastLoginIpByIdAsync(userId), out var lastIp))
            {
                var address = ClientIpKey.From(lastIp);
                throttle.Reset(ThrottleBucket.SignInKnownAddress, $"{account}|{address}");
                throttle.Reset(ThrottleBucket.TwoFactorKnownAddress, $"{userId}|{address}");
            }
        }

        // Checks the signed-in user's current password against the failure limit. Null when it is
        // right; otherwise the response to send (429, or 400 with `wrongMessage`).
        public static IResult? CheckCurrentPassword(HttpContext http, string userId, Backend.Models.UserModel account,
            string? password, string wrongMessage)
        {
            var throttle = http.RequestServices.GetRequiredService<FailureThrottle>();
            if (!throttle.TryAcquire(ThrottleBucket.ConfirmPassword, userId, out var retryAfter))
                return TooManyAttempts(http, retryAfter, account.Email);

            if (string.IsNullOrEmpty(password) || !BCrypt.Net.BCrypt.Verify(password, account.Password))
            {
                http.RequestServices.GetRequiredService<SecurityEventLog>()
                    .Log(SecurityEvent.PasswordCheckFailed, http, account.Email);
                return Results.BadRequest(new { error = wrongMessage });
            }

            throttle.Reset(ThrottleBucket.ConfirmPassword, userId);
            return null;
        }
    }
}
