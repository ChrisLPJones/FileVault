using Backend.Models;
using System.IO.Compression;
using System.Text;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace Backend.Services;

public class FileServices(IConfiguration config, FileEncryption encryption, ILogger<FileServices> logger, HostedOptions hosted, DiskSpace disk)
{
    private readonly string _storageRoot = config.GetValue<string>("StorageRoot")
        ?? throw new InvalidOperationException("StorageRoot is not set.");

    public const long DefaultQuotaBytes = 1L * 1024 * 1024 * 1024; // 1 GB
    public const long DefaultMaxUploadBytes = 100L * 1024 * 1024;  // 100 MB

    public static long MaxUploadBytes(IConfiguration config) =>
        config.GetValue("Storage:MaxUploadBytes", DefaultMaxUploadBytes);

    // The default quota (Storage:DefaultQuotaBytes, 1 GB)
    public static long StorageDefaultQuota(IConfiguration config) =>
        config.GetValue("Storage:DefaultQuotaBytes", DefaultQuotaBytes);

    // How much the user has stored, their quota and the upload size limit. The quota is the per-user
    // override, else the default for their tier: in hosted mode accounts that are neither permanent
    // nor admin get Hosted:DefaultQuotaBytes (when set), everyone else Storage:DefaultQuotaBytes.
    public async Task<StorageUsage> GetUsageAsync(DatabaseServices db, string userId)
    {
        var (used, quota, permanentOrAdmin) = await db.GetStorageUsageAsync(userId);
        return new StorageUsage(used, quota ?? hosted.DefaultQuotaFor(StorageDefaultQuota(config), permanentOrAdmin), MaxUploadBytes(config),
            ChunkedUploadService.MaxFileBytes(config));
    }

    // Returns a 507 if the server's drive is too full to take `incoming` more bytes (see DiskSpace)
    public Task<HttpReturnResult?> CheckDiskAsync(long incoming) =>
        disk.CheckAsync(incoming);

    public static readonly string[] DefaultFolderNames = ["Documents", "Pictures", "Music", "Videos"];

    // Give a new account the usual starter folders (Storage:DefaultFolders / Storage:CreateDefaultFolders).
    // Failures are logged, not thrown, so they never block registration.
    public async Task CreateDefaultFoldersAsync(DatabaseServices db, string userId)
    {
        if (!config.GetValue("Storage:CreateDefaultFolders", true))
            return;

        var names = config.GetSection("Storage:DefaultFolders").Get<string[]>() ?? DefaultFolderNames;
        try
        {
            var existing = await db.GetNamesInFolderAsync(null, userId);
            foreach (var name in names.Where(n => !existing.Contains(n)))
            {
                var result = await CreateFolder(new FolderModel { Name = name }, db, userId, checkItemLimit: false);
                if (!result.Success)
                    logger.LogWarning("Could not create default folder {Folder} for user {UserId}: {Error}", name, userId, result.Message);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Creating default folders failed for user {UserId}", userId);
        }
    }

    // Returns an error if adding `bytes` would exceed the user's quota
    private async Task<HttpReturnResult?> CheckQuotaAsync(DatabaseServices db, string userId, long bytes)
    {
        var usage = await GetUsageAsync(db, userId);
        if (usage.Used + bytes <= usage.Quota)
            return null;

        return new HttpReturnResult(false,
            $"Not enough storage space: {FormatBytes(usage.Quota - usage.Used)} free of {FormatBytes(usage.Quota)}")
        { StatusCode = 413 };
    }

    // Returns an error if `adding` more files and folders would take the account past its item limit
    public async Task<HttpReturnResult?> CheckItemLimitAsync(DatabaseServices db, string userId, int adding)
    {
        var max = RequestLimits.MaxAccountItems(config);
        return (long)await db.CountItemsAsync(userId) + adding <= max
            ? null
            : new HttpReturnResult(false, RequestLimits.AccountFull(max)) { StatusCode = 413 };
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.#} {units[unit]}";
    }

    // Open a stored file as plaintext. Rows without a key predate encryption and are read as-is.
    public Stream OpenStoredFile(FileRecord file)
    {
        var path = StoredPath(file.Guid);
        if (file.WrappedKey == null)
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);

        var dataKey = encryption.UnwrapKey(file.WrappedKey, file.Guid);
        try
        {
            return FileEncryption.OpenDecryptedRead(path, dataKey, file.Size);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    // A copied file reuses the same ciphertext, so re-wrap its data key for the new GUID
    private string? RewrapKey(string? wrappedKey, string oldGuid, string newGuid)
    {
        if (wrappedKey == null)
            return null;

        var dataKey = encryption.UnwrapKey(wrappedKey, oldGuid);
        try
        {
            return encryption.WrapKey(dataKey, newGuid);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    // Uploads a file, saves it to disk, and stores metadata in the database
    public async Task<HttpReturnResult> UploadFile(IFormFile file, DatabaseServices db, string userId, string parentId, string mimeType)
    {
        // The per-request limit, and the file size limit that chunked uploads also enforce
        var maxUpload = Math.Min(MaxUploadBytes(config), ChunkedUploadService.MaxFileBytes(config));
        if (file.Length > maxUpload)
            return new HttpReturnResult(false, $"File is larger than the {FormatBytes(maxUpload)} upload limit") { StatusCode = 413 };

        // The same name rules as chunked uploads
        var uploadName = Path.GetFileName(file.FileName)?.Trim();
        if (!TryValidateName(uploadName, out var nameError))
            return new HttpReturnResult(false, nameError);

        if (await CheckItemLimitAsync(db, userId, 1) is { } full)
            return full;

        var quotaError = await CheckQuotaAsync(db, userId, file.Length);
        if (quotaError != null)
            return quotaError;

        var diskError = await CheckDiskAsync(file.Length);
        if (diskError != null)
            return diskError;

        var guid = Guid.NewGuid().ToString(); // Generate unique ID for storage
        int isDirectory = 0;
        var folderPath = "";
        if (!string.IsNullOrEmpty(parentId))
        {
            var folder = await db.GetFolderById(parentId, userId);
            if (folder == null)
                return new HttpReturnResult(false, "Parent folder not found");

            folderPath = folder.Path;
        }

        if (DepthError(folderPath, 1) is { } depthError)
            return depthError;

        // A name already in the folder gets a number, like paste: "report.pdf" -> "report (1).pdf"
        var taken = await db.GetNamesInFolderAsync(string.IsNullOrEmpty(parentId) ? null : parentId, userId);
        var fileName = GetUniqueName(uploadName, false, taken);
        var filePath = $"{folderPath}/{fileName}";
        if (PathError(filePath.Length) is { } pathError)
            return pathError;

        var fullFilePath = Path.Combine(_storageRoot, guid); // Path to save file
        var (dataKey, wrappedKey) = encryption.CreateDataKey(guid);

        try
        {
            // Encrypt the upload straight to disk
            long size;
            await using (var input = file.OpenReadStream())
            await using (var output = new FileStream(fullFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                size = await FileEncryption.EncryptAsync(input, output, dataKey);

            // Add file metadata (including the wrapped key) to database
            await db.AddFile(fileName, isDirectory, filePath, guid, userId, size, parentId, mimeType, wrappedKey);

            return new HttpReturnResult(true, null, fileName); // Success
        }
        catch (Exception ex)
        {
            // If the save or the metadata insert failed, delete the stored file
            if (File.Exists(fullFilePath))
                File.Delete(fullFilePath);

            logger.LogError(ex, "Upload failed for user {UserId}", userId);
            return new HttpReturnResult(false, "Error saving file"); // Failure
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }


    // checkItemLimit is off only for a new account's starter folders
    public async Task<HttpReturnResult> CreateFolder(FolderModel request, DatabaseServices db, string userId, bool checkItemLimit = true)
    {
        var name = request.Name?.Trim();
        if (!TryValidateName(name, out var nameError))
            return new HttpReturnResult(false, nameError);
        request.Name = name;

        request._id = Guid.NewGuid().ToString(); // Unique ID
        request.IsDirectory = true;
        request.UserId = userId;
        if (string.IsNullOrEmpty(request.ParentId))
            request.ParentId = null;

        string parentPath = "";
        if (request.ParentId != null)
        {
            // Get parent folder from DB
            var parentFolder = await db.GetFolderById(request.ParentId, userId);
            if (parentFolder == null)
                return new HttpReturnResult(false, "Parent folder not found");

            parentPath = parentFolder.Path;
        }

        if (DepthError(parentPath, 1) is { } depthError)
            return depthError;

        if (checkItemLimit && await CheckItemLimitAsync(db, userId, 1) is { } full)
            return full;

        if ((await db.GetNamesInFolderAsync(request.ParentId, userId)).Contains(name))
            return HttpReturnResult.Conflict($"An item named \"{name}\" already exists here");

        request.Path = $"{parentPath}/{name}".Replace("//", "/"); // construct full path
        if (PathError(request.Path.Length) is { } pathError)
            return pathError;
        request.Size = 0;
        request.MimeType = "";

        try
        {
            await db.AddFolder(request);
            return new HttpReturnResult(true, null, request);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Creating a folder failed for user {UserId}", userId);
            return new HttpReturnResult(false, "Error creating folder");
        }
    }



    private static readonly char[] InvalidNameChars = ['/', '\\', ':', '*', '?', '"', '<', '>', '|'];

    // True if the name can be used for a file or folder; otherwise `error` says why
    public static bool TryValidateName([NotNullWhen(true)] string? name, [NotNullWhen(false)] out string? error)
    {
        error = string.IsNullOrWhiteSpace(name) ? "Name is required"
            : name.Length > 255 ? "Name must be 255 characters or fewer"
            : name == "." || name == ".." ? "Name is not allowed"
            : name.IndexOfAny(InvalidNameChars) >= 0 || name.Any(char.IsControl) ? "Name can't contain \\ / : * ? \" < > |"
            : null;
        return error == null;
    }

    // Folders (and the files in them) can be nested this deep. SQL Server's recursive queries stop at
    // 100 levels, so anything deeper couldn't be deleted, renamed or downloaded.
    public const int MaxDepth = 90;

    // An error if something `height` levels tall put in the folder with this path would end up too deep
    public static HttpReturnResult? DepthError(string parentPath, int height) =>
        parentPath.Count(c => c == '/') + height > MaxDepth
            ? new HttpReturnResult(false, $"Folders can't be nested more than {MaxDepth} levels deep")
            : null;

    // The longest path ("/folder/file.txt") that can be stored
    public const int MaxPathLength = 1024;

    // An error if a path of `length` characters is too long. Something that already has a longer one
    // (`lengthNow`, from before the limit) may still be changed as long as it gets no longer.
    public static HttpReturnResult? PathError(int length, int lengthNow = 0) =>
        length > MaxPathLength && length > lengthNow
            ? new HttpReturnResult(false,
                $"That path would be longer than {MaxPathLength:N0} characters: use shorter names or fewer folders")
            : null;

    // Absolute path of a stored file on disk
    private string StoredPath(string guid) => Path.GetFullPath(Path.Combine(_storageRoot, guid));

    // Path of the parent folder for a stored item path ("/a/b.txt" -> "/a", "/b.txt" -> "")
    private static string ParentPath(string path) => path[..Math.Max(0, path.LastIndexOf('/'))];

    // A folder to move/copy into: Id null means the root (Path "")
    private sealed record Destination(string? Id, string Path);

    // Resolve a destination folder; null/empty id means the root
    private static async Task<ServiceResult<Destination>> ResolveDestinationAsync(
        string? destinationId, DatabaseServices db, string userId)
    {
        if (string.IsNullOrEmpty(destinationId))
            return ServiceResult<Destination>.Success(new Destination(null, ""));

        var folder = await db.GetFolderById(destinationId, userId);
        return folder == null
            ? HttpReturnResult.NotFound("Destination folder not found")
            : ServiceResult<Destination>.Success(new Destination(folder._id, folder.Path));
    }

    // "report.pdf" -> "report (1).pdf" until the name is free
    public static string GetUniqueName(string name, bool isDirectory, HashSet<string> taken)
    {
        var from = 1;
        return GetUniqueName(name, isDirectory, taken, ref from);
    }

    // Numbering starts at `from`, left at the number used (see NameSet)
    public static string GetUniqueName(string name, bool isDirectory, HashSet<string> taken, ref int from)
    {
        if (!taken.Contains(name))
            return name;

        var dot = isDirectory ? -1 : name.LastIndexOf('.');
        var stem = dot > 0 ? name[..dot] : name;
        var extension = dot > 0 ? name[dot..] : "";

        for (; ; from++)
        {
            var candidate = $"{stem} ({from}){extension}";
            if (!taken.Contains(candidate))
                return candidate;
        }
    }



    // Open a file for download as a seekable plaintext stream
    public async Task<ServiceResult<DownloadFile>> GetDownloadAsync(
        string fileId, DatabaseServices db, string userId)
    {
        if (!Guid.TryParse(fileId, out _))
            return HttpReturnResult.NotFound("File not found.");

        var file = await db.GetItemAsync(fileId, userId);
        if (file == null || file.IsDirectory || !File.Exists(StoredPath(file.Guid)))
            return HttpReturnResult.NotFound("File not found.");

        try
        {
            return ServiceResult<DownloadFile>.Success(new DownloadFile(file, OpenStoredFile(file)));
        }
        catch (CryptographicException ex)
        {
            logger.LogError(ex, "Could not decrypt stored file {FileGuid}", file.Guid);
            return new HttpReturnResult(false, "File could not be decrypted") { StatusCode = 500 };
        }
    }



    // Everything that can be refused is checked here, before the first byte of the zip is sent: the
    // items exist, their stored files are there and their keys unwrap. WriteZipAsync then streams it.
    public async Task<ServiceResult<ZipPlan>> PrepareZipAsync(
        List<string>? ids, DatabaseServices db, string userId)
    {
        if (ids == null || ids.Count == 0)
            return new HttpReturnResult(false, "No items selected");
        if (ids.Count > RequestLimits.MaxIds(config))
            return new HttpReturnResult(false, RequestLimits.TooManyIds(RequestLimits.MaxIds(config)));

        // A selected item inside another selected folder is in the zip with that folder, so no item
        // is held twice: covered ids are not loaded, and a folder replaces trees loaded from inside it
        var maxItems = RequestLimits.MaxItems(config);
        var trees = new List<List<FileRecord>>();
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = 0;
        foreach (var id in RequestLimits.DistinctIds(ids))
        {
            if (covered.Contains(id))
                continue;

            // One more than allowed is enough to know it is too much
            var tree = Guid.TryParse(id, out _) ? await db.GetTreeAsync(id, userId, maxItems + 1) : [];
            if (tree.Count == 0)
                return HttpReturnResult.NotFound("File not found.");
            if (tree.Count > maxItems)
                return new HttpReturnResult(false, RequestLimits.TooManyItems(maxItems));

            var inTree = tree.Select(t => t.Guid).ToHashSet(StringComparer.OrdinalIgnoreCase);
            items -= trees.Where(t => inTree.Contains(t[0].Guid)).Sum(t => t.Count);
            trees.RemoveAll(t => inTree.Contains(t[0].Guid));
            trees.Add(tree);
            covered.UnionWith(inTree);

            items += tree.Count;
            if (items > maxItems)
                return new HttpReturnResult(false, RequestLimits.TooManyItems(maxItems));
        }

        foreach (var item in trees.SelectMany(t => t).Where(t => !t.IsDirectory))
        {
            try
            {
                if (!File.Exists(StoredPath(item.Guid)))
                    throw new FileNotFoundException("The stored file is missing.");
                if (item.WrappedKey != null)
                    CryptographicOperations.ZeroMemory(encryption.UnwrapKey(item.WrappedKey, item.Guid));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Creating a zip failed for user {UserId}: stored file {FileGuid}", userId, item.Guid);
                return new HttpReturnResult(false, "Error creating zip") { StatusCode = 500 };
            }
        }

        var fileName = trees.Count == 1 && trees[0][0].IsDirectory ? $"{trees[0][0].Name}.zip" : "FileVault.zip";
        return ServiceResult<ZipPlan>.Success(new ZipPlan(fileName, ZipEntries(trees)));
    }

    // Entry names are built from safe versions of each item's name, unique within their folder
    private static List<ZipEntrySource> ZipEntries(List<List<FileRecord>> trees)
    {
        var entries = new List<ZipEntrySource>();
        var taken = new Dictionary<string, NameSet>(StringComparer.Ordinal);

        foreach (var tree in trees)
        {
            var names = new Dictionary<string, string>(); // item id -> entry name; parents come first
            foreach (var item in tree)
            {
                var parent = item != tree[0] && item.ParentId != null && names.TryGetValue(item.ParentId, out var p) ? p + "/" : "";
                if (!taken.TryGetValue(parent, out var siblings))
                    taken[parent] = siblings = new NameSet(new HashSet<string>(StringComparer.OrdinalIgnoreCase));

                var name = siblings.Take(SafeEntryName(item.Name), item.IsDirectory);
                names[item.Guid] = parent + name;
                entries.Add(new ZipEntrySource(parent + name, item));
            }
        }

        return entries;
    }

    // Names stored before they were validated (e.g. "..\..\evil.txt") must not escape the folder the
    // zip is extracted into
    private static string SafeEntryName(string name)
    {
        if (name is "" or "." or "..")
            return "_";

        var safe = new StringBuilder(name.Length);
        foreach (var c in name)
            safe.Append(char.IsControl(c) || InvalidNameChars.Contains(c) ? '_' : c);
        return safe.ToString();
    }

    // Stream the zip to `output` (the response), writing nothing to disk and nothing synchronously
    // (see DeferredSyncWriteStream). Throws if anything goes wrong part way; the archive is then
    // deliberately not closed, so what was sent doesn't end like a complete zip.
    public async Task WriteZipAsync(ZipPlan plan, Stream output, CancellationToken ct)
    {
        var body = new DeferredSyncWriteStream(output);
        var zip = await ZipArchive.CreateAsync(body, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, ct);

        foreach (var (name, item) in plan.Entries)
        {
            if (item.IsDirectory)
            {
                zip.CreateEntry(name + "/");
                continue;
            }

            var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
            await using var source = OpenStoredFile(item);
            var target = await entry.OpenAsync(ct);
            await source.CopyToAsync(target, ct);
            await target.DisposeAsync();
            await body.FlushAsync(ct);
        }

        await zip.DisposeAsync();
        await body.FlushAsync(ct);
    }



    // Rename a file or folder; folder renames update the paths of everything inside
    public async Task<HttpReturnResult> Rename(RenameRequest request, DatabaseServices db, string userId)
    {
        var newName = request?.NewName?.Trim();
        if (!TryValidateName(newName, out var nameError))
            return new HttpReturnResult(false, nameError);

        var item = request?.Id is string id && Guid.TryParse(id, out _) ? await db.GetItemAsync(id, userId) : null;
        if (item == null)
            return HttpReturnResult.NotFound("File not found.");

        if (item.Name == newName)
            return new HttpReturnResult(true, "Name unchanged");

        if ((await db.GetNamesInFolderAsync(item.ParentId, userId, item.Guid)).Contains(newName))
            return HttpReturnResult.Conflict($"An item named \"{newName}\" already exists here");

        // The paths below change by as much as the item's own
        var newPath = $"{ParentPath(item.Path)}/{newName}";
        var longest = (await db.GetTreeShapeAsync(item.Guid, userId)).LongestPath;
        if (PathError(longest - item.Path.Length + newPath.Length, longest) is { } pathError)
            return pathError;

        try
        {
            await db.RelocateAsync(item, item.ParentId, newName, newPath, userId);
            return new HttpReturnResult(true, $"Renamed to {newName}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Rename failed for user {UserId}", userId);
            return new HttpReturnResult(false, "Error renaming item") { StatusCode = 500 };
        }
    }



    // Move files/folders into a destination folder (null = root)
    public async Task<HttpReturnResult> Move(TransferRequest request, DatabaseServices db, string userId)
    {
        if (request?.SourceIds == null || request.SourceIds.Count == 0)
            return new HttpReturnResult(false, "No items selected");
        if (request.SourceIds.Count > RequestLimits.MaxIds(config))
            return new HttpReturnResult(false, RequestLimits.TooManyIds(RequestLimits.MaxIds(config)));

        var destination = await ResolveDestinationAsync(request.DestinationId, db, userId);
        if (!destination.Ok)
            return destination.Error;
        var (destId, destPath) = destination.Value;

        // Validate everything before changing anything
        var takenNames = await db.GetNamesInFolderAsync(destId, userId);
        var toMove = new List<FileRecord>();
        // A folder can't go into itself or below itself: that is, not if it is the destination or above it
        var destinationChain = destId == null ? [] : await db.GetSelfAndAncestorsAsync(destId, userId, MaxDepth);

        foreach (var id in RequestLimits.DistinctIds(request.SourceIds))
        {
            var item = Guid.TryParse(id, out _) ? await db.GetItemAsync(id, userId) : null;
            if (item == null)
                return HttpReturnResult.NotFound("File not found.");

            if (item.ParentId == destId)
                continue; // already there

            if (item.IsDirectory && destinationChain.Contains(item.Guid))
                return new HttpReturnResult(false, $"Can't move \"{item.Name}\" into itself");

            var (height, longest) = item.IsDirectory
                ? await db.GetTreeShapeAsync(item.Guid, userId)
                : (1, item.Path.Length);
            if (DepthError(destPath, height) is { } depthError)
                return depthError;
            if (PathError(longest - item.Path.Length + $"{destPath}/{item.Name}".Length, longest) is { } pathError)
                return pathError;

            if (!takenNames.Add(item.Name))
                return HttpReturnResult.Conflict($"An item named \"{item.Name}\" already exists in the destination");

            toMove.Add(item);
        }

        try
        {
            foreach (var item in toMove)
                await db.RelocateAsync(item, destId, item.Name, $"{destPath}/{item.Name}", userId);

            return new HttpReturnResult(true, $"Moved {toMove.Count} item(s)");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Move failed for user {UserId}", userId);
            return new HttpReturnResult(false, "Error moving items") { StatusCode = 500 };
        }
    }



    // Copy files/folders (including stored files) into a destination folder (null = root)
    public async Task<HttpReturnResult> Copy(TransferRequest request, DatabaseServices db, string userId)
    {
        if (request?.SourceIds == null || request.SourceIds.Count == 0)
            return new HttpReturnResult(false, "No items selected");
        if (request.SourceIds.Count > RequestLimits.MaxIds(config))
            return new HttpReturnResult(false, RequestLimits.TooManyIds(RequestLimits.MaxIds(config)));

        var destination = await ResolveDestinationAsync(request.DestinationId, db, userId);
        if (!destination.Ok)
            return destination.Error;
        var (destId, destPath) = destination.Value;

        // Validate everything before copying anything. Each selected item is copied, also one inside
        // another selected folder, so the limit is on all the copies together.
        var maxItems = RequestLimits.MaxItems(config);
        var trees = new List<List<FileRecord>>();
        var rootNames = new List<string>();
        var takenNames = new NameSet(await db.GetNamesInFolderAsync(destId, userId));
        var items = 0;
        foreach (var id in RequestLimits.DistinctIds(request.SourceIds))
        {
            // One more than there is room for is enough to know it is too much
            var tree = Guid.TryParse(id, out _) ? await db.GetTreeAsync(id, userId, maxItems - items + 1) : [];
            if (tree.Count == 0)
                return HttpReturnResult.NotFound("File not found.");
            items += tree.Count;
            if (items > maxItems)
                return new HttpReturnResult(false, RequestLimits.TooManyItems(maxItems));

            if (destId != null && tree.Any(t => t.Guid == destId))
                return new HttpReturnResult(false, $"Can't copy \"{tree[0].Name}\" into itself");

            // How many levels the tree has: the root's path is one of them
            var height = tree.Max(t => t.Path.Count(c => c == '/')) - tree[0].Path.Count(c => c == '/') + 1;
            if (DepthError(destPath, height) is { } depthError)
                return depthError;

            // The copy's name, numbered if taken, and from it the longest path it will have. Checked
            // here, before any new path is built.
            var rootName = takenNames.Take(tree[0].Name, tree[0].IsDirectory);
            var below = tree.Max(t => t.Path.Length) - tree[0].Path.Length;
            if (PathError(destPath.Length + 1 + rootName.Length + below) is { } pathError)
                return pathError;

            trees.Add(tree);
            rootNames.Add(rootName);
        }

        if (await CheckItemLimitAsync(db, userId, items) is { } full)
            return full;

        var bytes = trees.SelectMany(t => t).Where(t => !t.IsDirectory).Sum(t => t.Size);
        var quotaError = await CheckQuotaAsync(db, userId, bytes);
        if (quotaError != null)
            return quotaError;

        var diskError = await CheckDiskAsync(bytes);
        if (diskError != null)
            return diskError;

        var copiedFiles = new List<string>();

        try
        {
            foreach (var (tree, rootName) in trees.Zip(rootNames))
            {
                var root = tree[0];
                var rootPath = $"{destPath}/{rootName}";

                var newGuids = tree.ToDictionary(t => t.Guid, _ => Guid.NewGuid().ToString());
                var newItems = tree.Select(t => new FileRecord
                {
                    Guid = newGuids[t.Guid],
                    Name = t == root ? rootName : t.Name,
                    IsDirectory = t.IsDirectory,
                    Path = t == root ? rootPath : rootPath + t.Path[root.Path.Length..],
                    ParentId = t == root || t.ParentId is null ? destId : newGuids[t.ParentId],
                    Size = t.Size,
                    MimeType = t.MimeType,
                    WrappedKey = RewrapKey(t.WrappedKey, t.Guid, newGuids[t.Guid])
                }).ToList();

                foreach (var source in tree.Where(t => !t.IsDirectory))
                {
                    var target = StoredPath(newGuids[source.Guid]);
                    File.Copy(StoredPath(source.Guid), target);
                    copiedFiles.Add(newGuids[source.Guid]);
                }

                await db.InsertItemsAsync(newItems, userId);
            }

            return new HttpReturnResult(true, $"Copied {trees.Count} item(s)");
        }
        catch (Exception ex)
        {
            // Remove stored copies whose metadata was never committed
            var committed = new HashSet<string>();
            foreach (var guid in copiedFiles)
                if (await db.IsFileAsync(guid, userId) != null)
                    committed.Add(guid);
            await DeleteAllFilesFromUser(copiedFiles.Where(g => !committed.Contains(g)).ToList());

            logger.LogError(ex, "Copy failed for user {UserId}", userId);
            return new HttpReturnResult(false, "Error copying items") { StatusCode = 500 };
        }
    }

    // Deletes a file or folder (including everything inside it) for the given user
    public async Task<HttpReturnResult> DeleteFile(string fileId, DatabaseServices db, string userId)
    {
        if (!Guid.TryParse(fileId, out _))
            return new HttpReturnResult(false, "Error: File not found.");

        if (await db.IsFileAsync(fileId, userId) == null)
            return new HttpReturnResult(false, "Error: File not found.");

        try
        {
            // Collect stored files first; the delete trigger removes child rows
            var storedFiles = await db.GetFileGuidsInTreeAsync(fileId, userId);

            await db.DeleteFileMetadata(fileId, userId);
            await db.DeleteThumbnailRecordsAsync(storedFiles);

            // Metadata is gone, so remove the stored files (missing ones are ignored)
            await DeleteAllFilesFromUser(storedFiles);

            return new HttpReturnResult(true, $"File deleted: {fileId}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Delete failed for {FileId}", fileId);
            return new HttpReturnResult(false, "Error: File delete failed.");
        }
    }

    // Deletes all files from the user based on a list of file GUIDs
    public async Task DeleteAllFilesFromUser(List<string> files)
    {
        foreach (var file in files)
        {
            try
            {
                var fullPath = Path.Combine(_storageRoot, file);

                if (File.Exists(fullPath))
                    await Task.Run(() => File.Delete(fullPath));

                // Its thumbnail, if one was made
                var thumbnailPath = ThumbnailService.StoredPath(_storageRoot, file);
                if (File.Exists(thumbnailPath))
                    File.Delete(thumbnailPath);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not delete stored file {FileGuid}", file);
            }
        }
    }
}
