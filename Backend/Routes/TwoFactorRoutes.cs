using Backend.Models;
using Backend.Services;
using System.Security.Claims;

namespace Backend.Routes
{
    // Two-factor authentication with an authenticator app (TOTP).
    // POST /user/login returns a challenge instead of tokens when 2FA is on; the second step is here.
    public static class TwoFactorRoutes
    {
        public static void MapTwoFactorRoutes(this IEndpointRouteBuilder app)
        {
            // Second login step: exchanges the challenge and a code for tokens, like a normal login
            app.MapPost("/user/login/2fa", async (
                HttpContext http,
                TwoFactorLoginRequest? request,
                TwoFactorService twoFactor,
                AuthServices auth,
                DatabaseServices db,
                FailureThrottle throttle,
                RememberedBrowser remembered,
                SecurityEventLog securityLog) =>
            {
                if (request == null ||
                    (string.IsNullOrWhiteSpace(request.Code) && string.IsNullOrWhiteSpace(request.RecoveryCode)))
                    return Results.BadRequest(new { error = "Enter the code from your authenticator app or a recovery code" });

                var issuedAt = DateTime.UtcNow; // before anything that authorises the session
                var retryAfter = TimeSpan.Zero;
                var delay = TimeSpan.Zero;
                string? browser = null;
                byte[]? enrolment = null;
                DatabaseServices.UserAuthState? seen = null;
                var countKey = "";
                var (outcome, userId) = await twoFactor.RedeemLoginChallengeAsync(
                    request.ChallengeToken, request.Code, request.RecoveryCode, async id =>
                    {
                        // Read while the challenge still stands: whatever ends the sessions also deletes
                        // it, and after this moment the new session is refused
                        seen = await db.GetUserAuthStateAsync(id);
                        // Counted apart from wrong passwords, and apart for a remembered browser in which a
                        // code of this setup was entered before: the password alone must not earn a count
                        enrolment = (await db.GetTwoFactorStateAsync(id))?.ProtectedSecret is { } secret
                            ? RememberedBrowser.EnrolmentOf(secret)
                            : null;
                        browser = remembered.Find(http, Guid.Parse(id), (await db.GetUserAuthStateAsync(id)).TokensValidAfter,
                            enrolment, out var passedTwoFactor);
                        countKey = Throttling.SignInCountKey(id, passedTwoFactor ? browser : null);
                        return throttle.TryAcquire(ThrottleBucket.TwoFactor, countKey, out retryAfter, out delay);
                    });

                if (outcome == TwoFactorService.ChallengeOutcome.Refused)
                    return Throttling.SignInDelayed(http, retryAfter, (await db.GetUserByUserId(userId!))?.Email);
                if (outcome == TwoFactorService.ChallengeOutcome.Success)
                    throttle.Reset(ThrottleBucket.TwoFactor, countKey);

                if (outcome == TwoFactorService.ChallengeOutcome.WrongCode)
                {
                    // No claim here (not signed in); a failing lookup must not break the response
                    string? failedUser = SecurityEventLog.UnknownUser;
                    try { failedUser = userId == null ? null : (await db.GetUserByUserId(userId))?.Email ?? SecurityEventLog.UnknownUser; }
                    catch { failedUser = null; }
                    securityLog.Log(SecurityEvent.TwoFactorFailed, http, failedUser);
                    if (delay > TimeSpan.Zero)
                        securityLog.Log(SecurityEvent.TwoFactorDelayed, http, failedUser);
                    return Results.Json(new { error = "That code isn't valid" }, statusCode: 401);
                }

                var user = userId == null ? null : await db.GetUserByUserId(userId);
                if (user == null)
                    return Results.Json(new { error = "This login has expired. Please log in again." }, statusCode: 401);

                // Suspended between the password and the code
                if ((await db.GetUserAuthStateAsync(user.Id.ToString())).Suspended)
                {
                    securityLog.Log(SecurityEvent.LoginSuspended, http, user.Email);
                    return Results.Json(new { error = AuthServices.SuspendedMessage, suspended = true }, statusCode: 403);
                }

                // Null means the token was refused: suspended after the check above, or signed out
                // everywhere since the challenge was redeemed
                if (await auth.IssueRefreshTokenAsync(user.Id.ToString(), db, http, seen) == null)
                {
                    if (!(await db.GetUserAuthStateAsync(user.Id.ToString())).Suspended)
                        return Results.Json(new { error = "This login has expired. Please log in again." }, statusCode: 401);
                    securityLog.Log(SecurityEvent.LoginSuspended, http, user.Email);
                    return Results.Json(new { error = AuthServices.SuspendedMessage, suspended = true }, statusCode: 403);
                }

                await db.UpdateUserLastLogin(user.Id.ToString(), DeviceDescription.IpAddress(http));
                remembered.Remember(http, user.Id, browser, enrolment);
                securityLog.Log(SecurityEvent.LoginOk, http, user.Email);
                return Results.Ok(new { Success = auth.GetJWTToken(user, issuedAt) });
            })
                .WithTags("Account")
                .WithSummary("Finish logging in with two-factor authentication: send the challenge from /user/login with a code (or recovery code)")
                .Produces<TokenResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(401)
                .Produces<ErrorResponse>(403)
                .Produces<ErrorResponse>(429).RequireRateLimiting("two-factor");

            // Whether 2FA is on, and how many recovery codes are left
            app.MapGet("/user/2fa", async (
                ClaimsPrincipal user,
                DatabaseServices db) =>
            {
                var state = await db.GetTwoFactorStateAsync(user.GetUserId());
                if (state == null)
                    return Results.NotFound(new { error = "User not found" });

                return Results.Ok(new TwoFactorStatusResponse(state.Enabled, state.Enabled ? state.RecoveryCodesLeft : 0));
            })
                .WithTags("Two-factor authentication")
                .WithSummary("Get whether two-factor authentication is on and how many recovery codes are left")
                .Produces<TwoFactorStatusResponse>()
                .Produces<ErrorResponse>(404).RequireAuthorization();

            // Step 1 of setup: a new secret for the authenticator app (needs the password)
            app.MapPost("/user/2fa/setup", async (
                HttpContext http,
                ClaimsPrincipal user,
                TwoFactorSetupRequest? request,
                DatabaseServices db,
                TwoFactorService twoFactor) =>
            {
                var userId = user.GetUserId();
                var account = await db.GetUserByUserId(userId);
                if (account == null)
                    return Results.NotFound(new { error = "User not found" });

                if (Throttling.CheckCurrentPassword(http, userId, account, request?.Password, "Password is incorrect") is { } refused)
                    return refused;

                var setup = await twoFactor.StartSetupAsync(userId, account.Email);
                if (setup == null)
                    return Results.Conflict(new { error = "Two-factor authentication is already on" });

                return Results.Ok(new TwoFactorSetupResponse(setup.Secret, setup.OtpAuthUri));
            })
                .WithTags("Two-factor authentication")
                .WithSummary("Start setting up two-factor authentication: returns a secret and an otpauth:// link for the QR code")
                .Produces<TwoFactorSetupResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(409)
                .Produces<ErrorResponse>(429).RequireAuthorization().RequireRateLimiting("two-factor");

            // Step 2 of setup: confirm a code from the app, which turns 2FA on and signs out every
            // other session (they were started without a code). This device stays logged in.
            app.MapPost("/user/2fa/enable", async (
                HttpContext http,
                ClaimsPrincipal user,
                TwoFactorCodeRequest? request,
                TwoFactorService twoFactor,
                DatabaseServices db,
                AuthServices auth,
                RememberedBrowser remembered,
                SecurityEventLog securityLog,
                ILoggerFactory loggers) =>
            {
                var userId = user.GetUserId();
                var codes = await twoFactor.EnableAsync(userId, request?.Code);
                if (codes == null)
                {
                    // Logged when a setup was waiting for its code, not when there was nothing to turn on
                    if (await db.GetTwoFactorStateAsync(userId) is { Enabled: false, ProtectedSecret: not null })
                        securityLog.Log(SecurityEvent.TwoFactorFailed, http, SecurityEventLog.EmailClaim(user));
                    return Results.BadRequest(new { error = "That code isn't valid. Check the time on your device and try again." });
                }

                securityLog.Log(SecurityEvent.TwoFactorChanged, http, SecurityEventLog.EmailClaim(user));

                // 2FA is on and these codes are shown only once: nothing below may lose the answer
                var logger = loggers.CreateLogger("Backend.TwoFactor");
                // Without a refresh cookie we can't tell which session is this one, so all are signed out
                Guid? current = null;
                var others = 0;
                var revokeFailed = false;
                try
                {
                    current = await auth.CurrentSessionIdAsync(db, http);
                    others = (await db.GetActiveSessionsAsync(userId)).Count(s => s.Id != current);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Could not count the other sessions of user {UserId} after turning on two-factor", userId);
                }

                try
                {
                    await db.RevokeOtherSessionsAsync(userId, current);
                }
                catch (Exception ex)
                {
                    others = 0; // none were signed out
                    revokeFailed = true;
                    logger.LogError(ex, "Could not sign out the other sessions of user {UserId} after turning on two-factor", userId);
                }

                // A code was just proved here. Only for a browser already remembered: no new IDs from here.
                try
                {
                    var id = Guid.Parse(userId);
                    if (remembered.Find(http, id, (await db.GetUserAuthStateAsync(userId)).TokensValidAfter) is { } browser &&
                        (await db.GetTwoFactorStateAsync(userId))?.ProtectedSecret is { } secret)
                        remembered.Remember(http, id, browser, RememberedBrowser.EnrolmentOf(secret));
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Could not renew the remembered browser of user {UserId} after turning on two-factor", userId);
                }

                return Results.Ok(new TwoFactorEnabledResponse(codes, others, revokeFailed));
            })
                .WithTags("Two-factor authentication")
                .WithSummary("Turn on two-factor authentication by confirming a code; signs out every other session " +
                    "and returns 10 single-use recovery codes (shown once)")
                .Produces<TwoFactorEnabledResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(429).RequireAuthorization().RequireRateLimiting("two-factor");

            // Turns 2FA off (needs the password and a code or recovery code)
            app.MapPost("/user/2fa/disable", async (
                HttpContext http,
                ClaimsPrincipal user,
                TwoFactorDisableRequest? request,
                DatabaseServices db,
                TwoFactorService twoFactor,
                FailureThrottle throttle,
                SecurityEventLog securityLog) =>
            {
                var userId = user.GetUserId();
                var account = await db.GetUserByUserId(userId);
                if (account == null)
                    return Results.NotFound(new { error = "User not found" });

                if (Throttling.CheckCurrentPassword(http, userId, account, request?.Password, "Password is incorrect") is { } refused)
                    return refused;

                if (!throttle.TryAcquire(ThrottleBucket.ConfirmCode, userId, out var retryAfter))
                    return Throttling.TooManyAttempts(http, retryAfter, account.Email, Throttling.ConfirmationsExhausted(http));

                if (!await twoFactor.VerifyAsync(userId, request!.Code, request.RecoveryCode))
                {
                    securityLog.Log(SecurityEvent.TwoFactorFailed, http, account.Email);
                    return Results.BadRequest(new { error = "That code isn't valid" });
                }

                throttle.Reset(ThrottleBucket.ConfirmCode, userId);
                await twoFactor.DisableAsync(userId);
                securityLog.Log(SecurityEvent.TwoFactorChanged, http, account.Email);
                return Results.Ok(new { success = "Two-factor authentication turned off" });
            })
                .WithTags("Two-factor authentication")
                .WithSummary("Turn off two-factor authentication (needs the password and a code or recovery code)")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(429).RequireAuthorization().RequireRateLimiting("two-factor");

            // New recovery codes (needs a code); the old ones stop working
            app.MapPost("/user/2fa/recovery-codes", async (
                HttpContext http,
                ClaimsPrincipal user,
                TwoFactorCodeRequest? request,
                TwoFactorService twoFactor,
                DatabaseServices db,
                FailureThrottle throttle,
                SecurityEventLog securityLog) =>
            {
                var userId = user.GetUserId();
                if (!throttle.TryAcquire(ThrottleBucket.ConfirmCode, userId, out var retryAfter))
                    return Throttling.TooManyAttempts(http, retryAfter, null, Throttling.ConfirmationsExhausted(http));

                if (!await twoFactor.VerifyAsync(userId, request?.Code, null))
                {
                    securityLog.Log(SecurityEvent.TwoFactorFailed, http, SecurityEventLog.EmailClaim(user));
                    return Results.BadRequest(new { error = "That code isn't valid" });
                }

                throttle.Reset(ThrottleBucket.ConfirmCode, userId);
                var recoveryCodes = await twoFactor.RegenerateRecoveryCodesAsync(userId);
                securityLog.Log(SecurityEvent.TwoFactorChanged, http, SecurityEventLog.EmailClaim(user));
                return Results.Ok(new RecoveryCodesResponse(recoveryCodes));
            })
                .WithTags("Two-factor authentication")
                .WithSummary("Replace the recovery codes (needs a code from the authenticator app); the old ones stop working")
                .Produces<RecoveryCodesResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(429).RequireAuthorization().RequireRateLimiting("two-factor");
        }
    }
}
