using Backend.Models;
using Backend.Services;
using System.Security.Claims;

namespace Backend.Routes
{
    // Changing a signed-in account's email address. The new address is only pending (it is not the
    // login, and it does not block anyone registering it) until its owner opens the emailed link
    // while signed in as the account that asked. See DatabaseService.EmailChange.cs.
    public static class EmailChangeRoutes
    {
        private const string InvalidLinkMessage =
            "This confirmation link is invalid, has expired, or was sent for a different account. " +
            "Sign in as the account that asked for the change and open the link again, or ask for a new one.";

        // Sends the link to the new address unless the account has asked for too many lately
        // (EmailChange:MaxPerDay (5) links per 24 hours, EmailChange:ResendCooldownSeconds (60) between
        // them). The check and the storing are one step, so parallel requests can't all pass it.
        // Returns the expiry, or the 429 result.
        private static async Task<(DateTime? Expires, IResult? Limited)> TrySendConfirmationAsync(
            Backend.Models.UserModel account, string email, DatabaseServices db, AccountEmailService emails,
            FailureThrottle throttle, IConfiguration config, DatabaseServices.UserAuthState seen)
        {
            var maxPerDay = config.GetValue("EmailChange:MaxPerDay", 5);
            var cooldown = TimeSpan.FromSeconds(config.GetValue("EmailChange:ResendCooldownSeconds", 60));

            // Only real accounts count; other people's pending addresses are not stored anywhere that conflicts.
            // A taken address is not refused: the answer and the pending change look the same as for a free one.
            var taken = await db.FindAccountConflictAsync(email, account.Id.ToString()) != null;
            // Held for another account's undo link: answered like any other address, and nothing is
            // sent to it (its owner asked for nothing)
            var reserved = await db.IsAddressReservedAsync(email, account.Id.ToString());
            var (outcome, expires) = await emails.TrySendEmailChangeConfirmationAsync(account, email, db, maxPerDay, cooldown, taken,
                () => throttle.TryAcquire(ThrottleBucket.AddressEmail, $"change:{FailureThrottle.NormaliseEmail(email)}", out _),
                reserved, seen);
            return outcome switch
            {
                DatabaseServices.EmailChangeStoreOutcome.DailyLimit => (null,
                    Results.Json(new { error = "Too many email change requests today. Please try again later." }, statusCode: 429)),
                DatabaseServices.EmailChangeStoreOutcome.SessionEnded => (null,
                    Results.Json(new { error = DatabaseServices.SessionEndedMessage }, statusCode: 401)),
                DatabaseServices.EmailChangeStoreOutcome.NotFound => (null,
                    Results.NotFound(new { error = "User not found" })),
                DatabaseServices.EmailChangeStoreOutcome.Cooldown => (null,
                    Results.Json(new { error = "Please wait a minute before asking for another link." }, statusCode: 429)),
                _ => (expires, null)
            };
        }

        public static void MapEmailChangeRoutes(this IEndpointRouteBuilder app)
        {
            // Starts a change: emails a confirmation link to the new address (and, if the current
            // address is confirmed, a notice with a cancel link to it). Nothing else changes yet.
            app.MapPost("/user/email/change", async (
                HttpContext http,
                ClaimsPrincipal user,
                ChangeEmailRequest request,
                DatabaseServices db,
                AccountEmailService emails,
                FailureThrottle throttle,
                IConfiguration config) =>
            {
                var userId = user.GetUserId();
                // Read before the account and its password (see TryStoreEmailChangeTokenAsync)
                var seen = await db.GetUserAuthStateAsync(userId);
                var account = await db.GetUserByUserId(userId);
                if (account == null)
                    return Results.NotFound(new { error = "User not found" });

                var email = request?.Email?.Trim().ToLowerInvariant();
                var validationError = AuthServices.ValidateAccount(account.FirstName, account.LastName, email);
                if (validationError != null || email is null)
                    return Results.BadRequest(new { error = validationError ?? "Invalid JSON" });

                // Re-authenticate: a stolen access token or an unattended session must not be enough to move the account
                if (Throttling.CheckCurrentPassword(http, userId, account, request?.CurrentPassword, "Current password is incorrect") is { } refused)
                    return refused;

                if (string.Equals(email, account.Email, StringComparison.OrdinalIgnoreCase))
                    return Results.BadRequest(new { error = "That's already your email address" });

                // Asking again for the address already pending just sends its link again
                var pending = await db.GetPendingEmailAsync(userId);
                var again = pending != null && string.Equals(pending.Email, email, StringComparison.OrdinalIgnoreCase);

                var (expires, limited) = await TrySendConfirmationAsync(account, email, db, emails, throttle, config, seen);
                if (limited != null)
                    return limited;
                if (!again && await db.IsEmailVerifiedAsync(userId))
                    await emails.SendEmailChangeRequestedNoticeAsync(account, email, db);

                return Results.Ok(new EmailChangeRequestedResponse($"We've sent a confirmation link to {email}", email, expires!.Value));
            })
                .WithTags("Account")
                .WithSummary("Ask to change the email address (needs the current password). The new address is pending until " +
                    "its emailed link is confirmed with POST /user/email/confirm; until then the current address stays the login")
                .Produces<EmailChangeRequestedResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(429).RequireAuthorization().RequireRateLimiting("email");

            // Sends the pending address its link again
            app.MapPost("/user/email/resend", async (
                ClaimsPrincipal user,
                DatabaseServices db,
                AccountEmailService emails,
                FailureThrottle throttle,
                IConfiguration config) =>
            {
                var userId = user.GetUserId();
                var account = await db.GetUserByUserId(userId);
                if (account == null)
                    return Results.NotFound(new { error = "User not found" });

                // Read before the pending change: an undo in between drops it or stops the store
                var seen = await db.GetUserAuthStateAsync(userId);
                var pending = await db.GetPendingEmailAsync(userId);
                if (pending == null)
                    return Results.BadRequest(new { error = "There is no email change waiting to be confirmed" });

                var (expires, limited) = await TrySendConfirmationAsync(account, pending.Email, db, emails, throttle, config, seen);
                if (limited != null)
                    return limited;
                return Results.Ok(new EmailChangeRequestedResponse($"We've sent a new confirmation link to {pending.Email}", pending.Email, expires!.Value));
            })
                .WithTags("Account")
                .WithSummary("Send the confirmation link for the pending email change again")
                .Produces<EmailChangeRequestedResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(429).RequireAuthorization().RequireRateLimiting("email");

            // Drops the pending change; its links stop working
            app.MapDelete("/user/email/pending", async (ClaimsPrincipal user, DatabaseServices db) =>
            {
                await db.CancelPendingEmailChangeAsync(user.GetUserId());
                return Results.Ok(new { success = "Email change cancelled" });
            })
                .WithTags("Account")
                .WithSummary("Cancel the pending email change (does nothing if there is none)")
                .Produces<SuccessResponse>().RequireAuthorization();

            // Completes the change with the token from the email sent to the new address. Only the
            // account that asked for it can: opening someone else's link (even the real owner of
            // the address) does nothing.
            app.MapPost("/user/email/confirm", async (
                ClaimsPrincipal user,
                EmailChangeTokenRequest request,
                DatabaseServices db,
                AuthServices auth,
                AccountEmailService emails) =>
            {
                var hash = AccountEmailService.HashIfWellFormed(request?.Token);
                if (hash == null)
                    return Results.BadRequest(new { error = InvalidLinkMessage });

                var userId = user.GetUserId();
                var undo = emails.NewUndoLink();
                var result = await db.ConfirmEmailChangeAsync(userId, hash, undo);
                if (result.Outcome == DatabaseServices.EmailChangeOutcome.Taken)
                    return Results.Conflict(new { error = "That address now belongs to another account" });
                if (result.Outcome != DatabaseServices.EmailChangeOutcome.Changed)
                    return Results.BadRequest(new { error = InvalidLinkMessage });

                var account = await db.GetUserByUserId(userId);
                if (account == null)
                    return Results.NotFound(new { error = "User not found" });

                // Tell the old mailbox, if it was a confirmed one, with a link to undo the change (the
                // cancel link died with it)
                if (result.OldEmailWasVerified && result.OldEmail != null)
                    emails.SendEmailChangedNotice(result.OldEmail, account.FirstName, account.Email, undo);

                // Access token with the new email claim, no longer lived than the one presented; sessions are kept
                return Results.Ok(new EmailChangeConfirmedResponse("Email address changed", account.Email, auth.RefreshClaims(account, user)));
            })
                .WithTags("Account")
                .WithSummary("Confirm the pending email change with the token from the email sent to the new address (sign in as the account that asked)")
                .Produces<EmailChangeConfirmedResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(409)
                .Produces<ErrorResponse>(429).RequireAuthorization().RequireRateLimiting("auth");

            // "This wasn't me" link sent to the old address: cancels the change and signs out every device
            app.MapPost("/user/email/cancel", async (
                EmailChangeTokenRequest request,
                DatabaseServices db,
                AccessTokenGate tokenGate) =>
            {
                var use = await AccountEmailService.ConsumeAsync(request?.Token, AccountEmailService.CancelChangePurpose, db);
                if (use == null)
                    return Results.BadRequest(new { error = "This link is invalid or has expired." });

                await db.CancelEmailChangeAndSignOutAsync(use.UserId);
                tokenGate.Evict(use.UserId); // access tokens already issued stop working now

                return Results.Ok(new { success = "The email change was cancelled and every device has been signed out. We recommend resetting your password." });
            })
                .WithTags("Account")
                .WithSummary("Cancel a pending email change with the token from the notice sent to the old address, and sign out every device")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(429).RequireRateLimiting("auth");

            // The link in the "your address was changed" notice: puts the old address back and takes
            // the account away from whoever holds it (password, sessions). Two-factor stays as it is.
            app.MapPost("/user/undo-email-change", async (
                HttpContext http,
                EmailChangeTokenRequest request,
                DatabaseServices db,
                AccountEmailService emails,
                AccessTokenGate tokenGate,
                SecurityEventLog securityLog,
                ILoggerFactory loggers) =>
            {
                var hash = AccountEmailService.HashIfWellFormed(request?.Token);
                var result = hash == null ? null : await db.UndoEmailChangeAsync(hash);
                if (result?.Outcome == DatabaseServices.EmailUndoOutcome.Taken)
                    return Results.Conflict(new { error = "That address now belongs to another account" });
                if (result is not { Outcome: DatabaseServices.EmailUndoOutcome.Restored, UserId: { } userId, RestoredEmail: { } restored })
                    return Results.BadRequest(new { error = "This link is invalid or has expired." });

                tokenGate.Evict(userId); // access tokens already issued stop working now
                Throttling.ResetSignInLimits(http, userId, restored, codes: true);
                Throttling.ResetSignInLimits(http, userId, result.ReplacedEmail!, codes: true);
                securityLog.Log(SecurityEvent.PasswordChanged, http, restored);

                const string done = "Your old email address is back and every device has been signed out. ";
                // The undo is done and its link used, so nothing from here on may answer as if it had failed
                var logger = loggers.CreateLogger("Backend.EmailUndo");
                var suspended = false;
                try
                {
                    var account = await db.GetUserByUserId(userId);
                    if (account != null && result.ReplacedWasVerified &&
                        !string.Equals(result.ReplacedEmail, restored, StringComparison.OrdinalIgnoreCase))
                        emails.SendEmailChangeUndoneNotice(result.ReplacedEmail!, account.FirstName);

                    // A suspended account stays suspended, and couldn't use a reset link
                    suspended = (await db.GetUserAuthStateAsync(userId)).Suspended;
                    if (!suspended && account != null)
                        await emails.SendPasswordResetAsync(account, db);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Could not send the emails after an email change was undone");
                    return Results.Ok(new { success = done + "Use \"Forgot password\" to choose a new password." });
                }
                return Results.Ok(new { success = done + (suspended
                    ? "This account is suspended; contact your FileVault administrator."
                    : "We've emailed it a link to choose a new password.") });
            })
                .WithTags("Account")
                .WithSummary("Undo a confirmed email change with the token from the notice sent to the old address: " +
                    "restores that address, ends every session and the password, and emails a reset link")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(409)
                .Produces<ErrorResponse>(429).RequireRateLimiting("auth");
        }
    }
}
