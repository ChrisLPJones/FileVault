using Backend.Models;
using Backend.Services;
using System.Security.Claims;
using System.Text.Json;

namespace Backend.Routes
{
    // Share links: the owner's endpoints (/shares) need a login; the public ones (/s/{token})
    // don't, and are rate-limited per IP instead.
    public static class ShareRoutes
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        private static IResult Error(HttpReturnResult result) =>
            Results.Json(new { error = result.Message }, statusCode: result.StatusCode ?? 400);

        // The link password from a JSON body ({ "password": "..." }) or a form post (password=...).
        // The share page downloads with a plain form post so the browser streams the file to disk.
        private static async Task<string?> ReadPasswordAsync(HttpRequest request)
        {
            if (request.HasFormContentType)
                return (await request.ReadFormAsync())["password"].FirstOrDefault();

            try
            {
                return (await JsonSerializer.DeserializeAsync<SharePasswordRequest>(request.Body, JsonOptions))?.Password;
            }
            catch (JsonException)
            {
                return null; // no body or not JSON: treated as no password
            }
        }

        // Public responses are per-link and may be password-protected: never cache them
        private static void NoStore(HttpContext http)
        {
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        }

        private const string ShareBusy = "This link is being opened by several people at once. Please try again in a moment.";

        // Listing a folder is work, so only a few at once per link. The slots are given back as soon
        // as the listing is made: a slow reader of the answer doesn't keep others waiting.
        private static async Task<IResult> DescribeInTurnAsync(HttpContext http, ShareService.ResolvedShare shared,
            DatabaseServices db, ShareListingSlots slots, ShareVisitorSlots visitors, SecurityEventLog securityLog)
        {
            if (!shared.Item.IsDirectory)
                return Results.Ok(await ShareService.DescribeAsync(shared, db));

            var link = shared.Share.Id.ToString();
            using var turn = await visitors.EnterAsync($"{link}|{ClientIpKey.From(http.Connection.RemoteIpAddress)}", http.RequestAborted);
            using var slot = turn == null ? null : await slots.EnterAsync(link, http.RequestAborted);
            if (slot == null)
            {
                securityLog.Log(SecurityEvent.RateLimited, http, null);
                return Results.Json(new { error = ShareBusy }, statusCode: 429);
            }
            return Results.Ok(await ShareService.DescribeAsync(shared, db));
        }

        public static void MapShareRoutes(this IEndpointRouteBuilder app)
        {
            // Creates a link to one of the user's files or folders
            app.MapPost("/shares", async (
                ClaimsPrincipal user,
                CreateShareRequest request,
                ShareService shares,
                DatabaseServices db) =>
            {
                var result = await shares.CreateAsync(request, db, user.GetUserId());
                return result.Ok ? Results.Ok(result.Value) : Error(result.Error);
            })
                .WithTags("Shares")
                .WithSummary("Create a share link to a file or folder (optional expiresAt and password). The token is only returned here.")
                .Produces<CreatedShare>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(403)
                .Produces<ErrorResponse>(404).RequireAuthorization()
                .LogsOtherAccountIds(OwnedKind.Item, c => [c.Body<CreateShareRequest>()?.ItemId]);

            // Lists the user's links (not revoked; expired ones included), with each link's token
            app.MapGet("/shares", async (
                HttpContext http,
                ClaimsPrincipal user,
                ShareService shares,
                DatabaseServices db) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await shares.ListAsync(db, user.GetUserId()));
            })
                .WithTags("Shares")
                .WithSummary("List your share links with their item names and links (token is null for links made before links were kept)")
                .Produces<List<ShareSummary>>().RequireAuthorization();

            // One link's password, only when asked for (it isn't part of the list)
            app.MapGet("/shares/{id}/password", async (
                HttpContext http,
                ClaimsPrincipal user,
                string id,
                ShareService shares,
                DatabaseServices db) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                if (!Guid.TryParse(id, out var shareId))
                    return Results.NotFound(new { error = "Link not found" });

                var result = await shares.GetPasswordAsync(shareId, db, user.GetUserId());
                return result.Ok ? Results.Ok(result.Value) : Error(result.Error);
            })
                .WithTags("Shares")
                .WithSummary("Show the password of one of your share links")
                .Produces<SharePassword>()
                .Produces<ErrorResponse>(404).RequireAuthorization()
                .LogsOtherAccountIds(OwnedKind.Share, DeniedAccess.RouteId("id"));

            // Revokes one of the user's links
            app.MapDelete("/shares/{id}", async (
                ClaimsPrincipal user,
                string id,
                DatabaseServices db) =>
            {
                if (!Guid.TryParse(id, out var shareId) || !await db.RevokeShareAsync(shareId, user.GetUserId()))
                    return Results.NotFound(new { error = "Link not found" });

                return Results.Ok(new { success = "Link revoked" });
            })
                .WithTags("Shares")
                .WithSummary("Revoke a share link")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(404).RequireAuthorization()
                .LogsOtherAccountIds(OwnedKind.Share, DeniedAccess.RouteId("id"));

            // What a link points to. A password-protected link only says that it needs a password.
            app.MapGet("/s/{token}", async (
                HttpContext http,
                string token,
                DatabaseServices db,
                ShareListingSlots slots,
                ShareVisitorSlots visitors,
                SecurityEventLog securityLog) =>
            {
                NoStore(http);
                var resolved = await ShareService.ResolveAsync(token, db);
                if (!resolved.Ok)
                {
                    securityLog.Log(SecurityEvent.ShareDenied, http, null);
                    return Error(resolved.Error);
                }

                if (resolved.Value.Share.PasswordHash != null)
                    return Results.Ok(new PublicShareInfo(PasswordRequired: true));

                // Only now that the link has been checked
                return await DescribeInTurnAsync(http, resolved.Value, db, slots, visitors, securityLog);
            })
                .WithTags("Shares")
                .WithSummary("Public: name, size and folder contents of a share link (no login)")
                .Produces<PublicShareInfo>()
                .Produces<ErrorResponse>(404)
                .Produces<ErrorResponse>(429).RequireRateLimiting("share");

            // Unlocks a password-protected link's details
            app.MapPost("/s/{token}", async (
                HttpContext http,
                string token,
                DatabaseServices db,
                ShareListingSlots slots,
                ShareVisitorSlots visitors,
                SecurityEventLog securityLog) =>
            {
                NoStore(http);
                var resolved = await ShareService.ResolveAsync(token, db);
                if (!resolved.Ok)
                {
                    securityLog.Log(SecurityEvent.ShareDenied, http, null);
                    return Error(resolved.Error);
                }

                if (!ShareService.CheckPassword(resolved.Value.Share, await ReadPasswordAsync(http.Request)))
                {
                    securityLog.Log(SecurityEvent.ShareDenied, http, null);
                    return Error(ShareService.PasswordRejected);
                }

                // Only now that the link has been checked
                return await DescribeInTurnAsync(http, resolved.Value, db, slots, visitors, securityLog);
            })
                .WithTags("Shares")
                .WithSummary("Public: a share link's details, giving its password (body: { password })")
                .Produces<PublicShareInfo>()
                .Produces<ErrorResponse>(401)
                .Produces<ErrorResponse>(404)
                .Produces<ErrorResponse>(429).RequireRateLimiting("share-download");

            // Downloads the shared file, or the shared folder as a zip
            app.MapPost("/s/{token}/download", async (
                HttpContext http,
                string token,
                ShareService shares,
                FileServices fs,
                ShareZipLimiter zipLimiter,
                ILoggerFactory loggers,
                DatabaseServices db,
                SecurityEventLog securityLog) =>
            {
                NoStore(http);
                var resolved = await ShareService.ResolveAsync(token, db);
                if (!resolved.Ok)
                {
                    securityLog.Log(SecurityEvent.ShareDenied, http, null);
                    return Error(resolved.Error);
                }

                if (!ShareService.CheckPassword(resolved.Value.Share, await ReadPasswordAsync(http.Request)))
                {
                    securityLog.Log(SecurityEvent.ShareDenied, http, null);
                    return Error(ShareService.PasswordRejected);
                }

                var (share, item) = resolved.Value;
                if (item.IsDirectory)
                {
                    // Zipping is work a visitor can make the server do, so only a few at once per address
                    var slot = zipLimiter.TryEnter(ClientIpKey.From(http.Connection.RemoteIpAddress));
                    if (slot == null)
                    {
                        securityLog.Log(SecurityEvent.RateLimited, http, null);
                        return Results.Json(new { error = "Too many downloads at once. Please wait for one to finish." }, statusCode: 429);
                    }
                    http.Response.RegisterForDispose(slot); // however the request ends

                    var zip = await fs.PrepareZipAsync([item.Guid], db, share.UserId);
                    if (!zip.Ok)
                        return Error(zip.Error);

                    await db.IncrementShareDownloadsAsync(share.Id);
                    http.AllowDownloadInFrontendFrame();
                    return ZipResults.Zip(http, fs, zip.Value, loggers.CreateLogger(nameof(ShareRoutes)));
                }

                var download = await shares.OpenDownloadAsync(resolved.Value, db);
                if (!download.Ok)
                    return Error(download.Error);

                await db.IncrementShareDownloadsAsync(share.Id);
                http.AllowDownloadInFrontendFrame();
                return Results.File(download.Value.Stream, download.Value.ContentType, download.Value.FileName);
            })
                .WithTags("Shares")
                .WithSummary("Public: download a shared file, or a shared folder as a zip (JSON or form body: password)")
                .Produces(200, contentType: "application/octet-stream")
                .Produces<ErrorResponse>(401)
                .Produces<ErrorResponse>(404)
                .Produces<ErrorResponse>(429).RequireRateLimiting("share-download");
        }
    }
}
