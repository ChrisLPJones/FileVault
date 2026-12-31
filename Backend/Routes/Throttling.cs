using Backend.Services;

namespace Backend.Routes
{
    // The answer when a FailureThrottle bucket is full
    public static class Throttling
    {
        // Takes a queued slot for as long as the request lasts, the response's writing included, however
        // it ends. Null once held; otherwise the 429 to send.
        public static async Task<IResult?> HoldSlotAsync(HttpContext http, QueuedSlots slots, string key, string? user, string busyMessage)
        {
            var slot = await slots.EnterAsync(key, http.RequestAborted);
            if (slot != null)
            {
                http.Response.RegisterForDispose(slot);
                return null;
            }

            http.RequestServices.GetRequiredService<SecurityEventLog>().Log(SecurityEvent.RateLimited, http, user);
            return Results.Json(new { error = busyMessage }, statusCode: 429);
        }

        public static IResult TooManyAttempts(HttpContext http, TimeSpan retryAfter, string? user = null, string? message = null)
        {
            var log = http.RequestServices.GetRequiredService<SecurityEventLog>();
            log.Log(SecurityEvent.RateLimited, http, user ?? SecurityEventLog.EmailClaim(http.User));
            http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
            return Results.Json(new { error = message ?? "Too many attempts. Please try again later." }, statusCode: 429);
        }

        // What a sign-in step counts against. From the address the account last signed in from that is
        // the higher limit for that account and address; from anywhere else, the account's limit.
        public static (ThrottleBucket Bucket, string Key) SignInKey(ThrottleBucket bucket, ThrottleBucket knownAddressBucket,
            string account, string? lastLoginIp, System.Net.IPAddress? current) =>
            ClientIpKey.SameClient(lastLoginIp, current)
                ? (knownAddressBucket, $"{account}|{ClientIpKey.From(current)}")
                : (bucket, account);

        // After a new password: clear the account's counts of failed sign-ins and passwords. The counts of
        // wrong codes are cleared only when the password came by email or from an administrator (codes):
        // otherwise whoever knows the password could change it between rounds of guessing codes.
        public static async Task ResetSignInLimitsAsync(HttpContext http, DatabaseServices db, string userId, string email, bool codes)
        {
            var throttle = http.RequestServices.GetRequiredService<FailureThrottle>();
            var account = FailureThrottle.NormaliseEmail(email);
            throttle.Reset(ThrottleBucket.SignIn, account);
            throttle.Reset(ThrottleBucket.ConfirmPassword, userId);
            if (codes)
            {
                throttle.Reset(ThrottleBucket.TwoFactor, userId);
                throttle.Reset(ThrottleBucket.ConfirmCode, userId);
            }

            if (System.Net.IPAddress.TryParse(await db.GetLastLoginIpByIdAsync(userId), out var lastIp))
            {
                var address = ClientIpKey.From(lastIp);
                throttle.Reset(ThrottleBucket.SignInKnownAddress, $"{account}|{address}");
                if (codes)
                    throttle.Reset(ThrottleBucket.TwoFactorKnownAddress, $"{userId}|{address}");
            }
        }

        // For the confirmations made while signed in. A stolen session can use up the attempts, so the
        // answer says how the owner gets back in: a reset ends every session and clears the count.
        // With no mail server there is no reset email to ask for
        public static string ConfirmationsExhausted(HttpContext http) =>
            http.RequestServices.GetRequiredService<IEmailSender>() is LogEmailSender
                ? "Too many attempts. Please try again later, or ask an administrator to set a new password."
                : "Too many attempts. Please try again later, or use \"Forgot password\" to set a new password.";

        // Checks the signed-in user's current password against the failure limit. Null when it is
        // right; otherwise the response to send (429, or 400 with `wrongMessage`).
        public static IResult? CheckCurrentPassword(HttpContext http, string userId, Backend.Models.UserModel account,
            string? password, string wrongMessage)
        {
            var throttle = http.RequestServices.GetRequiredService<FailureThrottle>();
            if (!throttle.TryAcquire(ThrottleBucket.ConfirmPassword, userId, out var retryAfter))
                return TooManyAttempts(http, retryAfter, account.Email, ConfirmationsExhausted(http));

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
