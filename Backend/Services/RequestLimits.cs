namespace Backend.Services;

// Limits on what one bulk request (zip, copy, move, delete, restore) may name and touch
public static class RequestLimits
{
    private const string IdsKey = "Limits:MaxIdsPerRequest";
    private const string ItemsKey = "Limits:MaxItemsPerRequest";

    public static int MaxIds(IConfiguration config) => config.GetValue(IdsKey, 10_000);

    // Files and folders in one zip or copy, counting everything inside the selected folders
    public static int MaxItems(IConfiguration config) => config.GetValue(ItemsKey, 100_000);

    public static void Validate(IConfiguration config)
    {
        foreach (var (key, value) in new[] { (IdsKey, MaxIds(config)), (ItemsKey, MaxItems(config)) })
            if (value <= 0)
                throw new InvalidOperationException($"{key} must be a whole number greater than 0, but it is {value}.");
    }

    // One spelling per id ("{ID}", " id " and ID are the same), then each once. Text that isn't an
    // id is left as it is, for the caller to refuse.
    public static List<string> DistinctIds(IEnumerable<string> ids) =>
        ids.Select(id => Guid.TryParse(id, out var guid) ? guid.ToString() : id).Distinct().ToList();

    public static string TooManyIds(int max) => $"Too many items selected (the most is {max:N0} at once)";

    public static string TooManyItems(int max) => $"Too much selected (the most is {max:N0} files and folders at once)";
}
