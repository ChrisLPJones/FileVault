using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.Text.Json;

namespace Backend.Routes
{
    // Unexpected errors (e.g. the database being down) are logged and turned into
    // a 500 { error } response by the exception handler in Program.cs.
    public static class AuthRoutes
    {
        // Accept both "Email" and "email" style property names
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        // Read a JSON body, or null if it's missing or malformed
        private static async Task<T?> ReadJsonAsync<T>(HttpRequest request) where T : class
        {
            try
            {
                return await JsonSerializer.DeserializeAsync<T>(request.Body, JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public static void MapAuthRoutes(this IEndpointRouteBuilder app)
        {
            // Registers a new user
            app.MapPost("/user/register", async (
                HttpRequest request,
                DatabaseServices db,
                AuthServices auth,
                FileServices fs,
                AccountEmailService emails,
                FailureThrottle throttle,
                HostedOptions hosted,
                SecurityEventLog securityLog) =>
            {
                var user = await ReadJsonAsync<UserModel>(request);

                // Require all fields
                if (user is null ||
                    string.IsNullOrWhiteSpace(user.Email) ||
                    string.IsNullOrWhiteSpace(user.Password))
                    return Results.BadRequest(new { error = "Invalid JSON" });

                var validationError = AuthServices.ValidateAccount(user.FirstName, user.LastName, user.Email)
                    ?? AuthServices.ValidatePassword(user.Password);
                if (validationError != null)
                    return Results.BadRequest(new { error = validationError });

                user.LastName = user.LastName?.Trim() ?? "";
                var outcome = await auth.HashAndRegisterUser(user, db, hosted);
                if (outcome == RegisterResult.SignupsPaused)
                {
                    request.HttpContext.Response.Headers.RetryAfter = "3600";
                    return Results.Json(new { error = "New sign-ups are paused for a while. Please try again later." }, statusCode: 429);
                }

                // Here, so that a later step failing can't lose the event
                if (outcome == RegisterResult.Created)
                    securityLog.Log(SecurityEvent.AccountCreated, request.HttpContext, user.Email.Trim().ToLowerInvariant());

                // A taken address gets the same answer as a new one, so sign-up can't be used to find
                // accounts; its owner is told by email instead
                var found = await db.GetUserByEmail(user.Email.Trim().ToLowerInvariant());
                if (found != null)
                {
                    if (outcome == RegisterResult.Created)
                    {
                        // Starter folders (Documents, Pictures, Music, Videos) for the new account
                        await fs.CreateDefaultFoldersAsync(db, found.Id.ToString());
                        // Ask them to confirm the address (they can't sign in until they have)
                        await emails.SendVerificationAsync(found, db);
                    }
                    else if (!(await db.GetUserAuthStateAsync(found.Id.ToString())).Suspended &&
                             throttle.TryAcquire(ThrottleBucket.AddressEmail, $"signup:{FailureThrottle.NormaliseEmail(found.Email)}", out _))
                    {
                        emails.SendAlreadyRegisteredNotice(found.Email);
                    }
                }

                return Results.Ok(new { success = $"User {$"{user.FirstName.Trim()} {user.LastName}".Trim()} registered" });
            })
                .WithTags("Account")
                .WithSummary("Create an account")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(429).RequireRateLimiting("signup");

            // Logs in a user: returns an access token and sets the refresh token cookie
            app.MapPost("/user/login", async (
                HttpContext http,
                AuthServices auth,
                DatabaseServices db,
                TwoFactorService twoFactor,
                FailureThrottle throttle,
                RememberedBrowser remembered,
                SecurityEventLog securityLog) =>
            {
                var login = await ReadJsonAsync<LoginModel>(http.Request);

                if (login == null ||
                    string.IsNullOrWhiteSpace(login.Identifier) ||
                    string.IsNullOrWhiteSpace(login.Password))
                    return Results.BadRequest(new { error = "Invalid JSON" });

                // Wrong passwords make the next try wait, per submitted address whether or not it has an
                // account. A browser that has signed in to the account before has its own count, so
                // strangers can't make its owner wait.
                // The issue time of the token, taken before anything that authorises it
                var issuedAt = DateTime.UtcNow;
                var account = FailureThrottle.NormaliseEmail(login.Identifier);
                var known = await db.GetSignInAccountAsync(login.Identifier);
                // Read before the password is checked: a reset or undo after that must not be signed past
                var seen = new DatabaseServices.UserAuthState(true, known?.TokensValidAfter);
                if (known != null && !string.Equals(known.Email.Trim(), login.Identifier.Trim(), StringComparison.OrdinalIgnoreCase))
                    known = null;
                var browser = remembered.Find(http, known?.Id, known?.TokensValidAfter);
                var countKey = Throttling.SignInCountKey(account, browser);
                if (!throttle.TryAcquire(ThrottleBucket.SignIn, countKey, out var retryAfter, out var delay))
                    return Throttling.SignInDelayed(http, retryAfter, known?.Email ?? SecurityEventLog.UnknownUser);

                var (userRecord, foundAccount) = await auth.CheckLoginAsync(login, db);

                // An unconfirmed address gets exactly the answer a wrong password gets, and the attempt
                // stays counted: otherwise signing up with someone's address and then signing in would
                // tell whether it already had an account
                if (userRecord == null || !await db.IsEmailVerifiedAsync(userRecord.Id.ToString()))
                {
                    securityLog.Log(SecurityEvent.LoginFailed, http, foundAccount?.Email ?? SecurityEventLog.UnknownUser);
                    if (delay > TimeSpan.Zero)
                        securityLog.Log(SecurityEvent.LoginDelayed, http, foundAccount?.Email ?? SecurityEventLog.UnknownUser);
                    return Results.Json(new { error = "Invalid email or password" }, statusCode: 401);
                }

                throttle.Reset(ThrottleBucket.SignIn, countKey);

                // Also only after the password matched. No challenge is issued and nothing is recorded.
                if ((await db.GetUserAuthStateAsync(userRecord.Id.ToString())).Suspended)
                {
                    securityLog.Log(SecurityEvent.LoginSuspended, http, userRecord.Email);
                    return Results.Json(new { error = AuthServices.SuspendedMessage, suspended = true }, statusCode: 403);
                }

                // With two-factor on, the password only earns a short-lived challenge for POST /user/login/2fa
                if ((await db.GetTwoFactorStateAsync(userRecord.Id.ToString()))?.Enabled == true)
                    return Results.Ok(new TwoFactorChallengeResponse(true,
                        await twoFactor.CreateLoginChallengeAsync(userRecord.Id.ToString(), seen)));

                // Null means the token was refused: suspended after the check above, or the password
                // changed since it was checked
                if (await auth.IssueRefreshTokenAsync(userRecord.Id.ToString(), db, http, seen) == null)
                {
                    if (!(await db.GetUserAuthStateAsync(userRecord.Id.ToString())).Suspended)
                    {
                        securityLog.Log(SecurityEvent.LoginFailed, http, userRecord.Email);
                        return Results.Json(new { error = "Invalid email or password" }, statusCode: 401);
                    }
                    securityLog.Log(SecurityEvent.LoginSuspended, http, userRecord.Email);
                    return Results.Json(new { error = AuthServices.SuspendedMessage, suspended = true }, statusCode: 403);
                }

                await db.UpdateUserLastLogin(userRecord.Id.ToString(), DeviceDescription.IpAddress(http));
                remembered.Remember(http, userRecord.Id, browser);

                securityLog.Log(SecurityEvent.LoginOk, http, userRecord.Email);
                return Results.Ok(new { Success = auth.GetJWTToken(userRecord, issuedAt) });
            })
                .WithTags("Account")
                .WithSummary("Log in with email and password: returns an access token and sets the refresh-token cookie " +
                    "(with two-factor authentication on, returns { twoFactorRequired, challengeToken } for POST /user/login/2fa instead)")
                .Produces<TokenResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(401)
                .Produces<ErrorResponse>(403)
                .Produces<ErrorResponse>(429).RequireRateLimiting("auth");

            // Exchanges the refresh token cookie for a new access token (and a new refresh cookie)
            app.MapPost("/user/refresh", async (
                HttpContext http,
                AuthServices auth,
                DatabaseServices db) =>
            {
                var issuedAt = DateTime.UtcNow; // before the rotation that authorises it
                var (user, racedWithinGrace) = await auth.RotateRefreshTokenAsync(db, http);
                if (user == null)
                {
                    // Keep the cookie when another tab just rotated it: it holds that tab's fresh token.
                    // (A rotated-away token used within the grace window normally succeeds, see RotateRefreshTokenAsync.)
                    if (!racedWithinGrace)
                        AuthServices.ClearRefreshCookie(http);
                    // raced tells the client this is transient: retry once before treating the session as over
                    return racedWithinGrace
                        ? Results.Json(new { error = "Session expired", raced = true }, statusCode: 401)
                        : Results.Json(new { error = "Session expired" }, statusCode: 401);
                }

                return Results.Ok(new { Success = auth.GetJWTToken(user, issuedAt) });
            })
                .WithTags("Account")
                .WithSummary("Get a new access token using the refresh-token cookie")
                .Produces<TokenResponse>()
                .Produces<ErrorResponse>(401)
                .Produces<ErrorResponse>(403)
                .Produces<ErrorResponse>(429).RequireRateLimiting("refresh").RequireOwnOrigin();

            // Logs out: revokes the refresh token and clears its cookie
            app.MapPost("/user/logout", async (
                HttpContext http,
                AuthServices auth,
                DatabaseServices db) =>
            {
                await auth.RevokeRefreshCookieAsync(db, http);
                return Results.Ok(new { success = "Logged out" });
            })
                .WithTags("Account")
                .WithSummary("Log out: revokes the refresh token and clears its cookie")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(403).RequireOwnOrigin();

            // Retrieves authenticated user's information
            app.MapGet("/user/info", async (
                ClaimsPrincipal user,
                DatabaseServices db,
                HostedOptions hosted) =>
            {
                var userId = user.GetUserId();
                var userInfo = await db.GetUserByUserId(userId);
                if (userInfo == null)
                    return Results.NotFound(new { error = "User not found" });

                var avatar = await db.GetAvatarAsync(userId);
                var showNotice = hosted.IsHosted && await db.ShouldShowHostedNoticeAsync(userId);
                var verified = await db.IsEmailVerifiedAsync(userId);
                var pending = await db.GetPendingEmailAsync(userId);
                return Results.Ok(showNotice
                    ? new HostedUserInfoResponse(userInfo.FirstName, userInfo.LastName, userInfo.Email, avatar?.UpdatedAt, verified,
                        true, hosted.InactiveDays, hosted.ContactEmail, pending?.Email, pending?.ExpiresAt)
                    : new UserInfoResponse(userInfo.FirstName, userInfo.LastName, userInfo.Email, avatar?.UpdatedAt, verified,
                        pending?.Email, pending?.ExpiresAt));
            })
                .WithTags("Account")
                .WithSummary("Get the current user's name, email, whether it's confirmed, the email change waiting to be confirmed (pendingEmail, pendingEmailExpiresAt) and when their profile picture last changed " +
                    "(hosted mode adds hostedNotice and hostedContactEmail while the first-login notice is due)")
                .Produces<UserInfoResponse>()
                .Produces<ErrorResponse>(404).RequireAuthorization();

            // Hosted mode's first-login notice: remember that this user closed it
            app.MapPost("/user/notices/hosted/dismiss", async (ClaimsPrincipal user, DatabaseServices db) =>
            {
                await db.DismissHostedNoticeAsync(user.GetUserId());
                return Results.Ok(new { success = "Notice dismissed" });
            })
                .WithTags("Account")
                .WithSummary("Dismiss the hosted-mode notice for the current user")
                .Produces<SuccessResponse>().RequireAuthorization();

            // Updates the authenticated user's name (the email changes through POST /user/email/change)
            app.MapPatch("/user/profile", async (
                ClaimsPrincipal user,
                ProfileUpdateRequest request,
                DatabaseServices db,
                AuthServices auth) =>
            {
                var firstName = request?.FirstName?.Trim();
                var lastName = request?.LastName?.Trim() ?? "";
                var email = request?.Email?.Trim().ToLowerInvariant();

                var userId = user.GetUserId();
                var account = await db.GetUserByUserId(userId);
                if (account == null)
                    return Results.NotFound(new { error = "User not found" });

                // The email is optional here; if given it must be the current one
                if (string.IsNullOrEmpty(email))
                    email = account.Email;
                else if (!string.Equals(email, account.Email, StringComparison.OrdinalIgnoreCase))
                    return Results.BadRequest(new { error = "Change your email address with POST /user/email/change" });

                var validationError = AuthServices.ValidateAccount(firstName, lastName, email);
                if (validationError != null || firstName is null)
                    return Results.BadRequest(new { error = validationError ?? "Invalid JSON" });

                await db.UpdateNameAsync(userId, firstName, lastName);

                // The presented token with the new name, no longer lived
                account.FirstName = firstName;
                account.LastName = lastName;

                return Results.Ok(new { Success = "Profile updated", Token = auth.RefreshClaims(account, user) });
            })
                .WithTags("Account")
                .WithSummary("Change first and last name (returns the access token again with the new name, same expiry); the email is optional and must be unchanged, " +
                    "change it with POST /user/email/change")
                .Produces<TokenUpdateResponse>()
                .Produces<ErrorResponse>(400).RequireAuthorization();

            // Changes the authenticated user's password (requires the current one)
            app.MapPost("/user/password", async (
                HttpContext http,
                ClaimsPrincipal user,
                PasswordChangeRequest request,
                DatabaseServices db,
                AuthServices auth,
                AccessTokenGate tokenGate,
                RememberedBrowser remembered,
                FailureThrottle throttle,
                SecurityEventLog securityLog) =>
            {
                var userId = user.GetUserId();
                // Read before the account and its password: the change is written only if nothing
                // has ended the account's sessions since (a reset or an undone email change)
                var seen = await db.GetUserAuthStateAsync(userId);
                var account = await db.GetUserByUserId(userId);
                if (account == null)
                    return Results.NotFound(new { error = "User not found" });

                if (Throttling.CheckCurrentPassword(http, userId, account, request?.CurrentPassword, "Current password is incorrect") is { } refused)
                    return refused;

                var passwordError = AuthServices.ValidatePassword(request!.NewPassword);
                if (passwordError != null || request.NewPassword is null)
                    return Results.BadRequest(new { error = passwordError ?? "New password is required" });

                // Each change ends the reset link the owner may be waiting for, so someone who knows the
                // password must not be able to make them without end. Counted only once the current
                // password is right; a reset by email clears the count
                if (!throttle.TryAcquire(ThrottleBucket.PasswordChange, userId, out var retryAfter))
                    return Throttling.TooManyAttempts(http, retryAfter, account.Email,
                        "You've changed your password too many times. Please try again later.");

                // Looked up before the change, which ends what browsers remembered until now
                var browser = remembered.Find(http, account.Id, seen.TokensValidAfter);

                // Ends every session and the access tokens issued so far (TokensValidAfter), then
                // this client gets a fresh session and an access token issued after that moment
                var result = await db.SetPasswordAndSignOutAsync(userId, auth.GeneratePasswordHash(request.NewPassword), seen: seen);
                if (!result.Success)
                    return Results.Json(new { error = result.Message }, statusCode: result.StatusCode ?? 400);
                var changedAt = result.ChangedAt!.Value; // exactly the TokensValidAfter stored
                tokenGate.Evict(userId);
                Throttling.ResetSignInLimits(http, userId, account.Email, codes: false, browser);
                if (browser != null)
                    remembered.Remember(http, account.Id, browser);

                // A pending email change was started with the old password: drop it
                await db.CancelPendingEmailChangeAsync(userId);

                var session = await auth.IssueRefreshTokenAsync(userId, db, http,
                    new DatabaseServices.UserAuthState(true, changedAt));

                securityLog.Log(SecurityEvent.PasswordChanged, http, account.Email);
                // Ended again already: no new access token for this client
                if (session == null)
                    return Results.Json(new { error = DatabaseServices.SessionEndedMessage }, statusCode: 401);
                return Results.Ok(new { Success = "Password changed", Token = auth.GetJWTToken(account, changedAt) });
            })
                .WithTags("Account")
                .WithSummary("Change password (ends other sessions and stops their access tokens working, returns a new access token)")
                .Produces<TokenUpdateResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(429).RequireAuthorization();

            // Deletes the authenticated user's account and all their files (409 for the last administrator)
            app.MapDelete("/user", async (
                HttpContext http,
                ClaimsPrincipal user,
                DatabaseServices db,
                AccountDeletionService deletion,
                RememberedBrowser remembered) =>
            {
                var userId = user.GetUserId();
                var account = await db.GetUserByUserId(userId);
                if (account == null)
                    return Results.NotFound(new { error = "User not found" });

                // Deleting is for good: a stolen token or an unattended session mustn't be enough
                var password = (await ReadJsonAsync<DeleteAccountRequest>(http.Request))?.Password;
                if (Throttling.CheckCurrentPassword(http, userId, account, password, "Password is incorrect") is { } refused)
                    return refused;

                var response = await deletion.DeleteAsync(userId);
                if (!response.Success)
                    return Results.Json(new { error = response.Message }, statusCode: response.StatusCode ?? 500);

                // Refresh tokens are deleted with the user; clear the cookie too
                AuthServices.ClearRefreshCookie(http);
                remembered.Forget(http, account.Id);

                return Results.Ok(new { response.Message });
            })
                .WithTags("Account")
                .WithSummary("Delete the account and every stored file (body: { password })")
                .Accepts<DeleteAccountRequest>("application/json")
                .Produces(200)
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(429)
                .Produces<ErrorResponse>(404)
                .Produces<ErrorResponse>(409).RequireAuthorization();

            // Sets the profile picture (multipart field "avatar": PNG, JPEG or WebP, up to 2 MB)
            app.MapPut("/user/avatar", async (
                ClaimsPrincipal user,
                HttpRequest request,
                DatabaseServices db,
                AvatarService avatars) =>
            {
                if (!request.HasFormContentType)
                    return Results.BadRequest(new { error = "Expected form-data content type" });

                IFormCollection form;
                try
                {
                    form = await request.ReadFormAsync();
                }
                catch (Exception ex) when (ex is BadHttpRequestException or InvalidDataException)
                {
                    return Results.Json(new { error = "Profile pictures must be 2 MB or smaller" }, statusCode: 413);
                }

                var file = form.Files.GetFile("avatar") ?? form.Files.FirstOrDefault();
                if (file == null)
                    return Results.BadRequest(new { error = "No image uploaded" });

                var result = await avatars.SaveAsync(file, db, user.GetUserId());
                return result.Success
                    ? Results.Ok(new { success = result.Message })
                    : Results.Json(new { error = result.Message }, statusCode: result.StatusCode ?? 400);
            })
                .WithTags("Account")
                .WithSummary("Set the profile picture (multipart field \"avatar\": PNG, JPEG or WebP, up to 2 MB)")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(413)
                .WithMetadata(new MultipartUploadMetadata("avatar", "PNG, JPEG or WebP image, up to 2 MB", IncludeParentId: false),
                    new RequestSizeLimitAttribute(AvatarService.MaxBytes + RequestLimits.DefaultBodyBytes)).RequireAuthorization();

            // Returns the profile picture
            app.MapGet("/user/avatar", async (
                HttpContext http,
                ClaimsPrincipal user,
                DatabaseServices db,
                AvatarService avatars) =>
            {
                var avatar = await avatars.OpenAsync(db, user.GetUserId());
                if (avatar == null)
                    return Results.NotFound(new { error = "No profile picture" });

                http.Response.Headers.CacheControl = "private, no-cache";
                return Results.File(avatar.Stream, avatar.MimeType,
                    lastModified: new DateTimeOffset(DateTime.SpecifyKind(avatar.UpdatedAt, DateTimeKind.Utc)));
            })
                .WithTags("Account")
                .WithSummary("Get the profile picture")
                .Produces(200, contentType: "image/png", additionalContentTypes: ["image/jpeg", "image/webp"])
                .Produces<ErrorResponse>(404).RequireAuthorization();

            // Removes the profile picture
            app.MapDelete("/user/avatar", async (
                ClaimsPrincipal user,
                DatabaseServices db,
                AvatarService avatars) =>
            {
                await avatars.DeleteAsync(db, user.GetUserId());
                return Results.Ok(new { success = "Profile picture removed" });
            })
                .WithTags("Account")
                .WithSummary("Remove the profile picture")
                .Produces<SuccessResponse>().RequireAuthorization();
        }
    }
}
