using Backend.Models;

namespace Backend.Services;

// The recycle bin. Deleting moves an item (and what's inside it) into the bin; it can be restored
// to where it was, or deleted for good, which removes the rows and the encrypted files on disk.
// Items in the bin still count towards the quota. StorageCleanupService empties out entries older
// than Storage:TrashRetentionDays.
public class TrashService(IConfiguration config, FileServices fs, ILogger<TrashService> logger)
{
    public const int DefaultRetentionDays = 30;

    private const string RetentionKey = "Storage:TrashRetentionDays";
    private const int MaxRetentionDays = 36_500;

    public TimeSpan Retention => TimeSpan.FromDays(RetentionDays(config));

    // Unset or empty means the default. Anything else must be a sensible number of days: 0 or less
    // would empty the bin at once, so the API refuses to start instead (see Program).
    public static int RetentionDays(IConfiguration config)
    {
        var value = config[RetentionKey];
        if (string.IsNullOrWhiteSpace(value))
            return DefaultRetentionDays;
        return int.TryParse(value, out var days) && days is > 0 and <= MaxRetentionDays
            ? days
            : throw new InvalidOperationException($"{RetentionKey} must be a whole number of days from 1 to {MaxRetentionDays}.");
    }

    // Move one item to the bin
    public async Task<HttpReturnResult> MoveToTrashAsync(string fileId, DatabaseServices db, string userId)
    {
        if (!Guid.TryParse(fileId, out _) || !await db.MoveToTrashAsync(fileId, userId))
            return HttpReturnResult.NotFound("File not found.");

        return new HttpReturnResult(true, "Moved to the recycle bin");
    }

    public async Task<List<TrashItem>> ListAsync(DatabaseServices db, string userId)
    {
        var retention = Retention;
        return (await db.GetTrashAsync(userId))
            .Select(e => new TrashItem(
                e.item.Guid,
                e.item.Name,
                e.item.IsDirectory,
                e.item.Path[..Math.Max(0, e.item.Path.LastIndexOf('/'))],
                e.item.IsDirectory ? e.size : e.item.Size,
                e.deletedAt,
                e.deletedAt + retention))
            .ToList();
    }

    // Put bin entries back in their original folder, or the root if that folder is gone (deleted
    // or itself in the bin). A name that is taken there gets a number: "report (1).pdf".
    public async Task<HttpReturnResult> RestoreAsync(List<string>? ids, DatabaseServices db, string userId)
    {
        if (ids == null || ids.Count == 0)
            return new HttpReturnResult(false, "No items selected");
        if (ids.Count > RequestLimits.MaxIds(config))
            return new HttpReturnResult(false, RequestLimits.TooManyIds(RequestLimits.MaxIds(config)));

        // Check everything before changing anything
        var entries = new List<string>();
        var takenForCheck = new Dictionary<string, NameSet>();
        foreach (var id in RequestLimits.DistinctIds(ids))
        {
            var entry = Guid.TryParse(id, out _) ? await db.GetTrashEntryAsync(id, userId) : null;
            if (entry == null)
                return HttpReturnResult.NotFound("Item not found in the recycle bin.");
            var folder = entry.ParentId == null ? null : await db.GetFolderById(entry.ParentId, userId);
            var (height, longest) = await db.GetTreeShapeAsync(entry.Guid, userId);
            if (FileServices.DepthError(folder?.Path ?? "", height) is { } depthError)
                return depthError;
            var name = await FreeNameAsync(entry, folder?._id, takenForCheck, db, userId);
            if (PathErrorFor(entry, longest, folder?.Path, name) is { } pathError)
                return pathError;
            entries.Add(entry.Guid);
        }

        // Names already used per destination folder, including ones given out in this request
        var takenByFolder = new Dictionary<string, NameSet>();

        var restored = 0;
        try
        {
            foreach (var id in entries)
            {
                // Read again: restoring an entry above this one has rewritten its path
                var entry = await db.GetTrashEntryAsync(id, userId);
                if (entry == null) // restored or deleted by another request meanwhile
                    continue;
                var longest = (await db.GetTreeShapeAsync(id, userId)).LongestPath;
                var parent = entry.ParentId == null ? null : await db.GetFolderById(entry.ParentId, userId);
                var name = await FreeNameAsync(entry, parent?._id, takenByFolder, db, userId);
                // The original folder can have come back under a longer path earlier in this request,
                // after the check above: the root then
                if (parent != null && PathErrorFor(entry, longest, parent.Path, name) != null)
                {
                    takenByFolder[parent._id!].Release(name);
                    parent = null;
                    name = await FreeNameAsync(entry, null, takenByFolder, db, userId);
                }

                await db.RestoreFromTrashAsync(entry, parent?._id, name, $"{parent?.Path ?? ""}/{name}", userId);
                restored++;
            }

            return new HttpReturnResult(true, $"Restored {restored} item(s)");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Restore failed for user {UserId}", userId);
            return new HttpReturnResult(false, "Error restoring items") { StatusCode = 500 };
        }
    }

    // The entry's name in the folder (null = root), numbered if taken, and now counted as taken
    private static async Task<string> FreeNameAsync(FileRecord entry, string? folderId,
        Dictionary<string, NameSet> takenByFolder, DatabaseServices db, string userId)
    {
        if (!takenByFolder.TryGetValue(folderId ?? "", out var taken))
            takenByFolder[folderId ?? ""] = taken = new NameSet(await db.GetNamesInFolderAsync(folderId, userId));

        return taken.Take(entry.Name, entry.IsDirectory);
    }

    // An error if restoring the entry there would make its longest path too long
    private static HttpReturnResult? PathErrorFor(FileRecord entry, int longest, string? folderPath, string name) =>
        FileServices.PathError(longest - entry.Path.Length + $"{folderPath}/{name}".Length, longest);

    // Delete one bin entry for good (rows and stored files)
    public async Task<HttpReturnResult> DeletePermanentlyAsync(string id, DatabaseServices db, string userId)
    {
        if (!Guid.TryParse(id, out _) || await db.GetTrashEntryAsync(id, userId) == null)
            return HttpReturnResult.NotFound("Item not found in the recycle bin.");

        await db.DetachTrashedChildrenAsync(id, userId);
        var result = await fs.DeleteFile(id, db, userId);
        return result.Success
            ? new HttpReturnResult(true, "Deleted permanently")
            : new HttpReturnResult(false, "Error deleting item") { StatusCode = 500 };
    }

    // Delete everything in the user's bin for good; returns how many entries were deleted
    public async Task<int> EmptyAsync(DatabaseServices db, string userId)
    {
        var count = 0;
        foreach (var (item, _, _) in await db.GetTrashAsync(userId))
        {
            if ((await DeletePermanentlyAsync(item.Guid, db, userId)).Success)
                count++;
        }
        return count;
    }

    // Delete bin entries (all users) older than the retention period; returns how many
    public async Task<int> PurgeExpiredAsync(DatabaseServices db)
    {
        var count = 0;
        foreach (var (guid, userId) in await db.GetExpiredTrashAsync(DateTime.UtcNow - Retention))
        {
            if ((await DeletePermanentlyAsync(guid, db, userId)).Success)
                count++;
            else
                logger.LogWarning("Could not purge bin entry {FileGuid} for user {UserId}", guid, userId);
        }
        return count;
    }
}
