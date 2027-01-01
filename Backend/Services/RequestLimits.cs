namespace Backend.Services;

// Limits on what one bulk request (zip, copy, move, delete, restore) may name and touch, and on how
// many items an account may hold
public static class RequestLimits
{
    private const string IdsKey = "Limits:MaxIdsPerRequest";
    private const string ItemsKey = "Limits:MaxItemsPerRequest";
    private const string AccountKey = "Limits:MaxItemsPerAccount";

    // The largest request body of a route that doesn't set its own limit
    public const long DefaultBodyBytes = 1024 * 1024;

    // A single-request upload: the configured file limit plus room for the multipart wrapper
    public static long MaxUploadRequestBytes(IConfiguration config) => FileServices.MaxUploadBytes(config) + DefaultBodyBytes;

    public static int MaxIds(IConfiguration config) => config.GetValue(IdsKey, 10_000);

    // The largest body of a request that lists IDs, so that a huge one isn't parsed. At least 1 MB,
    // and it grows with a raised Limits:MaxIdsPerRequest (an ID takes under 40 bytes of JSON).
    public static long MaxIdListBytes(IConfiguration config) => Math.Max(1024 * 1024, MaxIds(config) * 64L + 64 * 1024);

    // Files and folders in one zip or copy, counting everything inside the selected folders
    // (Kept below int.MaxValue: one more than this is asked of the database)
    public static int MaxItems(IConfiguration config) => Math.Min(config.GetValue(ItemsKey, 100_000), int.MaxValue - 1);

    // Files and folders one account may hold, the recycle bin included
    public static int MaxAccountItems(IConfiguration config) => config.GetValue(AccountKey, 200_000);

    public static void Validate(IConfiguration config)
    {
        foreach (var (key, value) in new[] { (IdsKey, MaxIds(config)), (ItemsKey, MaxItems(config)), (AccountKey, MaxAccountItems(config)) })
            if (value <= 0)
                throw new InvalidOperationException($"{key} must be a whole number greater than 0, but it is {value}.");
    }

    // One spelling per id ("{ID}", " id " and ID are the same), then each once. Text that isn't an
    // id is left as it is, for the caller to refuse.
    public static List<string> DistinctIds(IEnumerable<string> ids) =>
        ids.Select(id => Guid.TryParse(id, out var guid) ? guid.ToString() : id).Distinct().ToList();

    public static string TooManyIds(int max) => $"Too many items selected (the most is {max:N0} at once)";

    public static string TooManyItems(int max) => $"Too much selected (the most is {max:N0} files and folders at once)";

    public static string AccountFull(int max) =>
        $"Item limit reached: you can keep at most {max:N0} files and folders, the recycle bin included";
}
