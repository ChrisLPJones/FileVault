using Backend.Models;
using Backend.Services;
using System.Security.Claims;
using System.Text.Json;

namespace Backend.Routes
{
    // The admin page. Every /admin endpoint except /admin/me checks the database on each
    // request, so removing someone's admin rights takes effect straight away (not when
    // their access token expires).
    public static class AdminRoutes
    {
        public const long MaxQuotaBytes = 1L << 50; // 1 PB, a sanity limit

        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        public static void MapAdminRoutes(this IEndpointRouteBuilder app)
        {
            // Whether the current user can use the admin page (for showing the link to it)
            app.MapGet("/admin/me", async (ClaimsPrincipal user, DatabaseServices db) =>
                Results.Ok(new AdminStatusResponse(await db.IsAdminAsync(user.GetUserId()))))
                .WithTags("Admin")
                .WithSummary("Whether the current user is an administrator")
                .Produces<AdminStatusResponse>().RequireAuthorization();

            var admin = app.MapGroup("/admin")
                .WithTags("Admin")
                .RequireAuthorization()
                .AddEndpointFilter(async (context, next) =>
                {
                    var db = context.HttpContext.RequestServices.GetRequiredService<DatabaseServices>();
                    if (await db.IsAdminAsync(context.HttpContext.User.GetUserId()))
                        return await next(context);

                    SecurityEventLog.TryLog(SecurityEvent.AccessDenied, context.HttpContext);
                    return Results.Json(new { error = "Administrators only" }, statusCode: StatusCodes.Status403Forbidden);
                });

            // Every account with its usage and quota
            admin.MapGet("/users", async (DatabaseServices db, IConfiguration config, GeoIpService geoIp, HostedOptions hosted) =>
            {
                // The location is looked up now, not stored, so it always reflects the current database
                var users = await db.GetUsersForAdminAsync(DefaultQuota(config), hosted);
                return Results.Ok(users.Select(u => geoIp.TryLookup(u.LastLoginIp) is { } loc
                    ? u with
                    {
                        LastLoginCountryCode = loc.IsoCode,
                        LastLoginCountry = loc.Country,
                        LastLoginCity = loc.City,
                        LastLoginRegion = loc.Region,
                        LastLoginGeoFromDbIp = loc.FromDbIp,
                    }
                    : u).ToList());
            })
                .WithSummary("List users: name, email, created, last login (with address, country and, when a City database is installed, city and region), last active, removal due (hosted mode), bytes used, file count and quota (admins only)")
                .Produces<List<AdminUser>>()
                .Produces<ErrorResponse>(403);

            // Change one user's storage quota (null = back to the default)
            admin.MapPatch("/users/{userId}/quota", async (string userId, HttpRequest http, DatabaseServices db) =>
            {
                // Read the body here so malformed JSON is a 400, not an unhandled binding error
                QuotaUpdateRequest? request;
                try
                {
                    request = await JsonSerializer.DeserializeAsync<QuotaUpdateRequest>(http.Body, JsonOptions);
                }
                catch (JsonException)
                {
                    request = null;
                }

                if (request == null)
                    return Results.BadRequest(new { error = "Invalid JSON" });
                if (request.QuotaBytes is < 0 or > MaxQuotaBytes)
                    return Results.BadRequest(new { error = "Quota must be between 0 bytes and 1 PB" });
                if (!Guid.TryParse(userId, out _) || !await db.SetStorageQuotaAsync(userId, request.QuotaBytes))
                    return Results.NotFound(new { error = "User not found" });

                Audit(http.HttpContext, "set-quota", userId);
                return Results.Ok(new { success = request.QuotaBytes == null ? "Quota reset to the default" : "Quota updated" });
            })
                .WithSummary("Set a user's storage quota in bytes (body: { quotaBytes }; null = the default) (admins only)")
                .Accepts<QuotaUpdateRequest>("application/json")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(403)
                .Produces<ErrorResponse>(404);

            // Make a user an administrator or take it away (never from the last one)
            admin.MapPut("/users/{userId}/admin", async (string userId, HttpRequest http, DatabaseServices db) =>
            {
                AdminUpdateRequest? request;
                try
                {
                    request = await JsonSerializer.DeserializeAsync<AdminUpdateRequest>(http.Body, JsonOptions);
                }
                catch (JsonException)
                {
                    request = null;
                }

                if (request?.IsAdmin == null)
                    return Results.BadRequest(new { error = "Invalid JSON" });
                if (!Guid.TryParse(userId, out _))
                    return Results.NotFound(new { error = "User not found" });

                var result = await db.SetAdminAsync(userId, request.IsAdmin.Value);
                if (result.Success)
                    Audit(http.HttpContext, request.IsAdmin.Value ? "grant-admin" : "remove-admin", userId);
                return result.Success
                    ? Results.Ok(new { success = result.Message })
                    : Results.Json(new { error = result.Message }, statusCode: result.StatusCode ?? 400);
            })
                .WithSummary("Grant or remove administrator rights (body: { isAdmin }); the last administrator can't be removed (admins only)")
                .Accepts<AdminUpdateRequest>("application/json")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(403)
                .Produces<ErrorResponse>(404)
                .Produces<ErrorResponse>(409);

            // Create an account that works straight away: the administrator vouches for the email
            // address, so there is no confirmation email
            admin.MapPost("/users", async (HttpContext http, DatabaseServices db, AuthServices auth, FileServices fs) =>
            {
                var request = await ReadJsonAsync<AdminCreateUserRequest>(http.Request);
                if (request == null)
                    return Results.BadRequest(new { error = "Invalid JSON" });

                var validationError = AuthServices.ValidateAccount(request.FirstName, request.LastName, request.Email)
                    ?? AuthServices.ValidatePassword(request.Password);
                if (validationError != null)
                    return Results.BadRequest(new { error = validationError });

                if (request.QuotaBytes is < 0 or > MaxQuotaBytes)
                    return Results.BadRequest(new { error = "Quota must be between 0 bytes and 1 PB" });

                var user = new UserModel
                {
                    FirstName = request.FirstName!.Trim(),
                    LastName = request.LastName?.Trim() ?? "",
                    Email = request.Email!.Trim(),
                    Password = auth.GeneratePasswordHash(request.Password!)
                };
                var id = await db.CreateUserByAdminAsync(user, request.IsAdmin == true, request.IsPermanent == true, request.QuotaBytes);
                if (id == null)
                    return Results.Json(new { error = "Email already exists" }, statusCode: StatusCodes.Status409Conflict);

                // The new account's address, with the administrator's IP
                SecurityEventLog.TryLog(SecurityEvent.AccountCreated, http, user.Email.ToLowerInvariant());

                await fs.CreateDefaultFoldersAsync(db, id.Value.ToString());
                Audit(http, "create-user", id.Value.ToString());
                return Results.Ok(new AdminCreatedUserResponse($"Account created for {user.Email.ToLowerInvariant()}", id.Value));
            })
                .WithSummary("Create an account (body: { firstName, lastName, email, password, isAdmin?, isPermanent?, quotaBytes? }); administrators are always permanent; " +
                    "its email counts as confirmed, so it can sign in straight away (admins only)")
                .Accepts<AdminCreateUserRequest>("application/json")
                .Produces<AdminCreatedUserResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(403)
                .Produces<ErrorResponse>(409);

            // Delete another user's account and every file they stored
            admin.MapDelete("/users/{userId}", async (string userId, HttpContext http, AccountDeletionService deletion) =>
            {
                if (!Guid.TryParse(userId, out var id))
                    return Results.NotFound(new { error = "User not found" });
                if (id.ToString() == http.User.GetUserId())
                    return Results.BadRequest(new { error = "Use Settings to delete your own account" });

                var result = await deletion.DeleteAsync(id.ToString(), refuseAdmin: true);
                if (!result.Success)
                    return Results.Json(new { error = result.Message }, statusCode: result.StatusCode ?? 500);

                Audit(http, "delete-user", id.ToString());
                return Results.Ok(new { success = "Account deleted" });
            })
                .WithSummary("Delete an account and all its files; not your own, and never the last administrator (admins only)")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(403)
                .Produces<ErrorResponse>(404)
                .Produces<ErrorResponse>(409);

            // Set another user's password. They are signed out everywhere, and the access tokens
            // they hold stop working immediately.
            admin.MapPut("/users/{userId}/password", async (string userId, HttpContext http, DatabaseServices db,
                AuthServices auth, AccessTokenGate tokenGate) =>
            {
                var request = await ReadJsonAsync<AdminSetPasswordRequest>(http.Request);
                if (request == null)
                    return Results.BadRequest(new { error = "Invalid JSON" });
                if (!Guid.TryParse(userId, out var id))
                    return Results.NotFound(new { error = "User not found" });
                if (id.ToString() == http.User.GetUserId())
                    return Results.BadRequest(new { error = "Use Settings to change your own password" });

                var validationError = AuthServices.ValidatePassword(request.Password);
                if (validationError != null)
                    return Results.BadRequest(new { error = validationError });

                var result = await db.SetPasswordAndSignOutAsync(id.ToString(), auth.GeneratePasswordHash(request.Password!), refuseAdmin: true);
                if (!result.Success)
                    return Results.Json(new { error = result.Message }, statusCode: result.StatusCode ?? 400);

                tokenGate.Evict(id.ToString());
                if (await db.GetUserByUserId(id.ToString()) is { } changed)
                    Throttling.ResetSignInLimits(http, id.ToString(), changed.Email, codes: true);
                Audit(http, "set-password", id.ToString()); // never the password itself
                return Results.Ok(new { success = "Password set; the user has been signed out everywhere" });
            })
                .WithSummary("Set another user's password (body: { password }) and sign them out everywhere, " +
                    "including access tokens they already hold (admins only)")
                .Accepts<AdminSetPasswordRequest>("application/json")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(403)
                .Produces<ErrorResponse>(404);

            // Suspend an account (it can't sign in; its data is kept) or lift the suspension
            admin.MapPut("/users/{userId}/suspended", async (string userId, HttpContext http, DatabaseServices db,
                AccessTokenGate tokenGate) =>
            {
                var request = await ReadJsonAsync<AdminSuspendRequest>(http.Request);
                if (request?.Suspended == null)
                    return Results.BadRequest(new { error = "Invalid JSON" });
                if (!Guid.TryParse(userId, out var id))
                    return Results.NotFound(new { error = "User not found" });
                if (id.ToString() == http.User.GetUserId())
                    return Results.BadRequest(new { error = "You can't suspend your own account" });

                var result = await db.SetSuspendedAsync(id.ToString(), request.Suspended.Value, refuseAdmin: true);
                if (!result.Success)
                    return Results.Json(new { error = result.Message }, statusCode: result.StatusCode ?? 400);

                tokenGate.Evict(id.ToString()); // the change applies to their access tokens at once
                Audit(http, request.Suspended.Value ? "suspend" : "unsuspend", id.ToString());
                return Results.Ok(new { success = result.Message });
            })
                .WithSummary("Suspend or unsuspend an account (body: { suspended }); a suspended user is signed out everywhere and can't sign in, " +
                    "their files are kept; not your own, and never the last administrator (admins only)")
                .Accepts<AdminSuspendRequest>("application/json")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(403)
                .Produces<ErrorResponse>(404)
                .Produces<ErrorResponse>(409);

            // Mark an account permanent, so inactive-account removal (hosted mode) skips it
            admin.MapPut("/users/{userId}/permanent", async (string userId, HttpContext http, DatabaseServices db) =>
            {
                var request = await ReadJsonAsync<AdminPermanentRequest>(http.Request);
                if (request?.IsPermanent == null)
                    return Results.BadRequest(new { error = "Invalid JSON" });
                if (!Guid.TryParse(userId, out var id))
                    return Results.NotFound(new { error = "User not found" });
                var result = await db.SetPermanentAsync(id.ToString(), request.IsPermanent.Value);
                if (!result.Success)
                    return Results.Json(new { error = result.Message }, statusCode: result.StatusCode ?? 400);

                Audit(http, request.IsPermanent.Value ? "mark-permanent" : "unmark-permanent", id.ToString());
                return Results.Ok(new { success = request.IsPermanent.Value ? "Account marked permanent" : "Account no longer permanent" });
            })
                .WithSummary("Mark an account permanent or not (body: { isPermanent }) (admins only)")
                .Accepts<AdminPermanentRequest>("application/json")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(403)
                .Produces<ErrorResponse>(404);

            // Another user's profile picture, for the users list
            admin.MapGet("/users/{userId}/avatar", async (string userId, HttpContext http, DatabaseServices db, AvatarService avatars) =>
            {
                var avatar = Guid.TryParse(userId, out var id) ? await avatars.OpenAsync(db, id.ToString()) : null;
                if (avatar == null)
                    return Results.NotFound(new { error = "No profile picture" });

                http.Response.Headers.CacheControl = "private, no-cache";
                return Results.File(avatar.Stream, avatar.MimeType,
                    lastModified: new DateTimeOffset(DateTime.SpecifyKind(avatar.UpdatedAt, DateTimeKind.Utc)));
            })
                .WithSummary("A user's profile picture (admins only)")
                .Produces(200, contentType: "image/png", additionalContentTypes: ["image/jpeg", "image/webp"])
                .Produces<ErrorResponse>(403)
                .Produces<ErrorResponse>(404);

            // Totals and disk space
            admin.MapGet("/stats", async (ClaimsPrincipal user, DatabaseServices db, IConfiguration config, HostedOptions hosted, DiskSpace disk) =>
            {
                var (users, admins, files, folders, bytes, suspended) = await db.GetAdminTotalsAsync();
                var (onDisk, diskIncomplete) = StorageBytesOnDisk(config.GetValue<string>("StorageRoot") ?? "");
                var read = disk.Read();
                long? total = read?.total, free = read?.available;
                var state = await disk.GetStateAsync(db);
                var permanentQuota = DefaultQuota(config);
                var newSignupQuota = hosted.DefaultQuotaFor(permanentQuota, false);
                return Results.Ok(new AdminStats(users, admins, files, folders, bytes, newSignupQuota, onDisk, total, free,
                    Guid.Parse(user.GetUserId()), suspended, hosted.ModeName,
                    newSignupQuota != permanentQuota ? permanentQuota : null,
                    disk.MaxPercent == 0 ? null : disk.MaxPercent, state?.UploadsPaused ?? false, diskIncomplete));
            })
                .WithSummary("User and file counts, bytes stored, disk use of the storage folder, the disk limit and whether uploads are paused by it, and the mode (self-hosted or hosted) (admins only)")
                .Produces<AdminStats>()
                .Produces<ErrorResponse>(403);
        }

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

        // One log line per change an administrator makes to someone's account: who, to whom and
        // what, as IDs. Never passwords or email addresses.
        private static void Audit(HttpContext http, string action, string targetUserId) =>
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Backend.AdminAudit")
                .LogInformation("Admin {AdminId} did {Action} on user {TargetUserId}", http.User.GetUserId(), action, targetUserId);

        private static long DefaultQuota(IConfiguration config) => FileServices.StorageDefaultQuota(config);

        // Bytes used by the storage folder (encrypted files, avatars and thumbnails, so a little
        // more than the files' sizes). A folder or file that can't be read is left out and Incomplete
        // is true, so the figure is never silently too low; Bytes is null if the storage folder
        // itself can't be read.
        public static (long? Bytes, bool Incomplete) StorageBytesOnDisk(string storageRoot)
        {
            try
            {
                var root = new DirectoryInfo(Path.GetFullPath(storageRoot));
                if (!root.Exists)
                    return (0, false);

                // Every file counts, hidden ones too
                var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0 };
                long total = 0;
                var incomplete = false;
                var folders = new Stack<DirectoryInfo>([root]);
                while (folders.TryPop(out var folder))
                {
                    try
                    {
                        foreach (var entry in folder.EnumerateFileSystemInfos("*", options))
                        {
                            if (entry is DirectoryInfo child)
                            {
                                folders.Push(child);
                                continue;
                            }
                            // Uploads and deletes run while this counts: a file or folder that vanishes
                            // between being listed and being measured is skipped, it isn't unreadable
                            try { total += ((FileInfo)entry).Length; }
                            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { incomplete = true; }
                        }
                    }
                    catch (DirectoryNotFoundException) when (folder != root) { }
                    catch (Exception ex) when (folder != root && ex is IOException or UnauthorizedAccessException)
                    {
                        incomplete = true;
                    }
                }
                return (total, incomplete);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return (null, false);
            }
        }
    }
}
