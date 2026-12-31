using Microsoft.Data.SqlClient;

namespace Backend.Services;

// dotnet Backend.dll check-paths [--repair]
//
// Reports (and with --repair fixes) stored item paths that don't match the folder tree, see PathCheck.
// Prints counts only: no names, paths or accounts.
//
// Exit codes: 0 the check or repair ran; 1 it failed (nothing changed); 2 usage error.
public static class PathCheckCommand
{
    public const string Usage = "Usage: check-paths [--repair]";

    public static int Run(string[] args) =>
        RunAsync(args, WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] }).Configuration, Console.Out)
            .GetAwaiter().GetResult();

    public static async Task<int> RunAsync(string[] args, IConfiguration config, TextWriter output)
    {
        if (args is not ([] or ["--repair"]))
        {
            await output.WriteLineAsync("Unknown argument.");
            await output.WriteLineAsync(Usage);
            return 2;
        }
        var repair = args.Length == 1;

        var connectionString = config.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            await output.WriteLineAsync("ConnectionStrings:DefaultConnection is not set. Nothing was changed.");
            return 1;
        }

        try
        {
            var result = await PathCheck.RunAsync(connectionString, repair);
            await output.WriteLineAsync($"Items checked: {result.Items}");
            await output.WriteLineAsync($"Wrong or missing paths: {result.Wrong} ({result.WrongLive} in folders, {result.WrongBinned} in the recycle bin)");
            await output.WriteLineAsync($"Unreachable items (parent missing or links in a circle; never changed): {result.Unreachable}");
            await output.WriteLineAsync(repair
                ? $"Repaired: {result.Repaired}"
                : result.Wrong == 0 ? "Nothing to repair." : "Nothing was changed. Run check-paths --repair to fix them.");
            return 0;
        }
        catch (SqlException ex)
        {
            // Not the message: it can quote stored values
            await output.WriteLineAsync($"Database error {ex.Number}. Nothing was changed.");
            return 1;
        }
    }
}
