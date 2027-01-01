using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.Text.Json;

namespace Backend.Routes
{
    // Unexpected errors are logged and turned into a 500 { error } response by
    // the exception handler in Program.cs.
    public static class FileRoutes
    {
        // Also for the recycle bin, which shares the limit
        public const string ListingBusy = "Your files are already being loaded several times. Please try again in a moment.";

        // Error response using the result's status code (400 by default)
        private static IResult Error(HttpReturnResult result) =>
            Results.Json(new { error = result.Message }, statusCode: result.StatusCode ?? 400);

        private static IResult Success(HttpReturnResult result) =>
            result.Success ? Results.Ok(new { success = result.Message }) : Error(result);

        private static IEnumerable<string?> TransferIds(EndpointFilterInvocationContext context)
        {
            var request = context.Body<TransferRequest>();
            return (request?.SourceIds ?? []).Append(request?.DestinationId);
        }

        private static bool HasMoreIdsThan(DeleteRequest? request, int max) =>
            request?.ids.ValueKind == JsonValueKind.Array && request.ids.GetArrayLength() > max;

        // The ids of a bulk delete (one string or a list of them), or null if the body is neither. An
        // entry that isn't an id in the 36-character form is null: its text is never copied, as it can
        // be as long as the request allows.
        private static List<Guid?>? ReadIds(DeleteRequest? request)
        {
            static Guid? Read(JsonElement element) => element.TryGetGuid(out var id) ? id : null;

            if (request?.ids.ValueKind == JsonValueKind.String)
                return [Read(request.ids)];
            if (request?.ids.ValueKind != JsonValueKind.Array)
                return null;

            var ids = new List<Guid?>();
            foreach (var element in request.ids.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String)
                    return null;
                ids.Add(Read(element));
            }
            return ids;
        }

        // Maps all file-related API endpoints
        public static void MapFileRoutes(this IEndpointRouteBuilder app)
        {
            var idList = IdListLimit.For(app);
            var uploadLimit = new RequestSizeLimitAttribute(
                RequestLimits.MaxUploadRequestBytes(app.ServiceProvider.GetRequiredService<IConfiguration>()));

            // Uploads a file and stores metadata in the database
            app.MapPost("/upload", async (
                ClaimsPrincipal user,
                HttpRequest request,
                FileServices fs,
                DatabaseServices db) =>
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
                    // Body larger than the server's request size limit
                    return Results.Json(new { error = "File is too large to upload" }, statusCode: 413);
                }

                var parentId = form["parentId"].FirstOrDefault() ?? "";
                var file = form.Files.Count > 0 ? form.Files[0] : null;

                if (file == null || file.Length == 0)
                    return Results.BadRequest(new { error = "No file uploaded" });

                var result = await fs.UploadFile(file, db, user.GetUserId(), parentId, file.ContentType);

                return result.Success
                    ? Results.Ok(new { success = $"File Uploaded: {result.FileName}" })
                    : Error(result);
            })
                .WithTags("Files")
                .WithSummary("Upload a file (multipart form: file, optional parentId)")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(413)
                .Produces<ErrorResponse>(507)
                .WithMetadata(new MultipartUploadMetadata(), uploadLimit).RequireAuthorization()
                .LogsOtherAccountIds(OwnedKind.Item,
                    // Only a form that was read: one that was too large can't be read again
                    c => [c.HttpContext.Features.Get<IFormFeature>()?.Form?["parentId"].FirstOrDefault()]);

            // Create folder metadata in the database
            app.MapPost("/folder", async (
                ClaimsPrincipal user,
                [FromBody] FolderModel request,
                FileServices fs,
                DatabaseServices db) =>
            {
                if (string.IsNullOrWhiteSpace(request?.Name))
                    return Results.BadRequest(new { error = "Folder name is required" });

                var result = await fs.CreateFolder(request, db, user.GetUserId());
                return result.Success ? Results.Ok(result.Folder) : Error(result);
            })
                .WithTags("Files")
                .WithSummary("Create a folder")
                .Produces<FolderModel>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(409)
                .Produces<ErrorResponse>(413).RequireAuthorization()
                .LogsOtherAccountIds(OwnedKind.Item, c => [c.Body<FolderModel>()?.ParentId]);

            // Returns a list of all files stored for the authenticated user
            app.MapGet("/files", async (
                HttpContext http,
                ClaimsPrincipal user,
                ListingSlots slots,
                IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> json,
                DatabaseServices db) =>
            {
                if (await Throttling.HoldSlotAsync(http, slots, user.GetUserId(), SecurityEventLog.EmailClaim(user), ListingBusy) is { } busy)
                    return busy;
                var listing = await db.GetFilesJsonAsync(user.GetUserId(), json.Value.SerializerOptions);
                return Results.Stream(listing, "application/json; charset=utf-8");
            })
                .WithTags("Files")
                .WithSummary("List every file and folder the user owns")
                .Produces<List<FileModel>>()
                .Produces<ErrorResponse>(429).RequireAuthorization();

            // Storage used, quota and upload size limit for the authenticated user
            app.MapGet("/user/usage", async (
                ClaimsPrincipal user,
                FileServices fs,
                DatabaseServices db) =>
            {
                return Results.Ok(await fs.GetUsageAsync(db, user.GetUserId()));
            })
                .WithTags("Account")
                .WithSummary("Storage used, storage quota and the upload size limit (bytes)")
                .Produces<StorageUsage>().RequireAuthorization();

            // Streams a file belonging to the authenticated user (supports range requests)
            app.MapGet("/download/{fileId}", async (
                HttpContext http,
                ClaimsPrincipal user,
                string fileId,
                FileServices fs,
                DatabaseServices db) =>
            {
                // Any file type can be stored, so downloads are always attachments (fileDownloadName)
                // and the browser must not guess a different type than the one sent
                http.Response.Headers["X-Content-Type-Options"] = "nosniff";
                var download = await fs.GetDownloadAsync(fileId, db, user.GetUserId());
                if (!download.Ok)
                    return Error(download.Error);

                var (file, stream) = download.Value;
                return Results.File(
                    fileStream: stream,
                    contentType: string.IsNullOrEmpty(file.MimeType) ? "application/octet-stream" : file.MimeType,
                    fileDownloadName: file.Name,
                    enableRangeProcessing: true
                );
            })
                .WithTags("Files")
                .WithSummary("Download a file (supports Range requests)")
                .Produces(200, contentType: "application/octet-stream")
                .Produces<ErrorResponse>(404).RequireAuthorization()
                .LogsOtherAccountIds(OwnedKind.Item, DeniedAccess.RouteId("fileId"));

            // Downloads several files and/or folders as a single zip
            app.MapPost("/download/zip", async (
                HttpContext http,
                ClaimsPrincipal user,
                [FromBody] ZipDownloadRequest request,
                FileServices fs,
                ILoggerFactory loggers,
                UserZipLimiter zipLimiter,
                SecurityEventLog securityLog,
                DatabaseServices db) =>
            {
                http.Response.Headers["X-Content-Type-Options"] = "nosniff";
                var slot = zipLimiter.TryEnter(user.GetUserId());
                if (slot == null)
                {
                    securityLog.Log(SecurityEvent.RateLimited, http, SecurityEventLog.EmailClaim(user));
                    return Results.Json(new { error = "You already have zip downloads running. Please wait for one to finish." },
                        statusCode: 429);
                }
                http.Response.RegisterForDispose(slot); // given back when the request ends, however it ends

                var zip = await fs.PrepareZipAsync(request?.Ids, db, user.GetUserId());
                if (!zip.Ok)
                    return Error(zip.Error);

                return ZipResults.Zip(http, fs, zip.Value, loggers.CreateLogger(nameof(FileRoutes)));
            })
                .WithTags("Files")
                .WithSummary("Download files and folders as one zip")
                .Produces(200, contentType: "application/zip")
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(429)
                .Produces<ErrorResponse>(404).RequireAuthorization().WithMetadata(idList)
                .LogsOtherAccountIds(OwnedKind.Item, c => c.Body<ZipDownloadRequest>()?.Ids);

            // Renames a file or folder
            app.MapPatch("/rename", async (
                ClaimsPrincipal user,
                [FromBody] RenameRequest request,
                FileServices fs,
                DatabaseServices db) =>
            {
                return Success(await fs.Rename(request, db, user.GetUserId()));
            })
                .WithTags("Files")
                .WithSummary("Rename a file or folder")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(404)
                .Produces<ErrorResponse>(409).RequireAuthorization()
                .LogsOtherAccountIds(OwnedKind.Item, c => [c.Body<RenameRequest>()?.Id]);

            // Moves files/folders into another folder (destinationId null = root)
            app.MapPut("/move", async (
                ClaimsPrincipal user,
                [FromBody] TransferRequest request,
                FileServices fs,
                DatabaseServices db) =>
            {
                return Success(await fs.Move(request, db, user.GetUserId()));
            })
                .WithTags("Files")
                .WithSummary("Move files/folders into a folder (omit destinationId for the root)")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(404)
                .Produces<ErrorResponse>(409).RequireAuthorization().WithMetadata(idList)
                .LogsOtherAccountIds(OwnedKind.Item, TransferIds);

            // Copies files/folders into another folder (destinationId null = root)
            app.MapPost("/copy", async (
                HttpContext http,
                ClaimsPrincipal user,
                [FromBody] TransferRequest request,
                FileServices fs,
                UserCopyLimiter copyLimiter,
                SecurityEventLog securityLog,
                DatabaseServices db) =>
            {
                using var slot = copyLimiter.TryEnter(user.GetUserId());
                if (slot == null)
                {
                    securityLog.Log(SecurityEvent.RateLimited, http, SecurityEventLog.EmailClaim(user));
                    return Results.Json(new { error = "A copy is already running. Please wait for it to finish." }, statusCode: 429);
                }
                return Success(await fs.Copy(request, db, user.GetUserId()));
            })
                .WithTags("Files")
                .WithSummary("Copy files/folders into a folder (omit destinationId for the root)")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(404)
                .Produces<ErrorResponse>(413)
                .Produces<ErrorResponse>(429)
                .Produces<ErrorResponse>(507).RequireAuthorization().WithMetadata(idList)
                .LogsOtherAccountIds(OwnedKind.Item, TransferIds);

            // Moves a file or folder (and everything inside it) to the recycle bin
            app.MapDelete("/delete/{fileId}", async (
                ClaimsPrincipal user,
                string fileId,
                TrashService trash,
                DatabaseServices db) =>
            {
                return Success(await trash.MoveToTrashAsync(fileId, db, user.GetUserId()));
            })
                .WithTags("Files")
                .WithSummary("Move a file or folder and everything inside it to the recycle bin")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(404).RequireAuthorization()
                .LogsOtherAccountIds(OwnedKind.Item, DeniedAccess.RouteId("fileId"));

            // Moves several files/folders to the recycle bin
            app.MapDelete("/delete", async (
                ClaimsPrincipal user,
                [FromBody] DeleteRequest request,
                TrashService trash,
                IConfiguration config,
                DatabaseServices db) =>
            {
                var userId = user.GetUserId();
                // Counted before the list is built
                if (HasMoreIdsThan(request, RequestLimits.MaxIds(config)))
                    return Results.BadRequest(new { error = RequestLimits.TooManyIds(RequestLimits.MaxIds(config)) });

                var ids = ReadIds(request);
                if (ids == null)
                    return Results.BadRequest(new { error = "Invalid ids format" });

                // All or nothing: one answer for another account's ID, one that doesn't exist and text
                // that isn't an ID
                var distinct = ids.OfType<Guid>().Distinct().ToList();
                if (ids.Contains(null) || !await db.OwnsAllItemsAsync(distinct, userId))
                    return Results.NotFound(new { error = "File not found." });

                var failed = new List<string>();
                foreach (var fileId in distinct.Select(id => id.ToString()))
                {
                    // Skip items already gone or in the bin, e.g. a child of a folder deleted earlier in this request
                    if (await db.GetItemAsync(fileId, userId) == null)
                        continue;

                    var result = await trash.MoveToTrashAsync(fileId, db, userId);
                    if (!result.Success)
                        failed.Add(fileId);
                }

                if (failed.Count > 0)
                    return Results.Json(new { error = "Some items could not be deleted", failed }, statusCode: 500);

                return Results.Ok(new { success = "Moved to the recycle bin" });
            })
                .WithTags("Files")
                .WithSummary("Move several files/folders to the recycle bin (body: { ids: [...] })")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(400)
                .Produces<ErrorResponse>(404)
                .Produces<ErrorResponse>(500).RequireAuthorization().WithMetadata(idList)
                .LogsOtherAccountIds(OwnedKind.Item, c =>
                {
                    var request = c.Body<DeleteRequest>();
                    var max = RequestLimits.MaxIds(c.HttpContext.RequestServices.GetRequiredService<IConfiguration>());
                    return HasMoreIdsThan(request, max) ? null : ReadIds(request)?.Select(id => id?.ToString());
                });
        }
    }
}
