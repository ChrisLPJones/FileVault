using Microsoft.Data.SqlClient;

namespace Backend.Services;

// Whether the database answers, for GET /health (anyone can call it). One check at a time, and its
// answer is reused for a few seconds, so any number of requests costs the database at most one small
// query per interval.
public class DatabaseHealth(IConfiguration config, ILogger<DatabaseHealth> logger)
{
    public static readonly TimeSpan ReuseFor = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    private readonly object _gate = new();
    private Task<bool>? _check;
    private long _checkedAt;

    public Task<bool> IsHealthyAsync()
    {
        lock (_gate)
        {
            if (_check == null || (_check.IsCompleted && Environment.TickCount64 - _checkedAt >= ReuseFor.TotalMilliseconds))
                _check = Task.Run(CheckAsync);
            return _check;
        }
    }

    private async Task<bool> CheckAsync()
    {
        using var timeout = new CancellationTokenSource(Timeout);
        try
        {
            await QueryAsync(timeout.Token).WaitAsync(timeout.Token);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Health check: the database did not answer ({Error})", ex.GetType().Name);
            return false;
        }
        finally
        {
            _checkedAt = Environment.TickCount64;
        }
    }

    // A query, not just a connection: a pooled one opens without the server being asked
    protected virtual async Task QueryAsync(CancellationToken ct)
    {
        await using var connection = new SqlConnection(config.GetConnectionString("DefaultConnection"));
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("SELECT 1", connection) { CommandTimeout = (int)Timeout.TotalSeconds };
        await command.ExecuteScalarAsync(ct);
    }
}
