using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Backend.Services;

public enum OwnedKind { Item, Upload, Share, Session }

// Whose the IDs in a request are. The IDs go as one JSON parameter, so there is no limit on how many.
public partial class DatabaseServices
{
    // True if at least one of the IDs exists and belongs to a different account
    public async Task<bool> AnyBelongsToAnotherAsync(OwnedKind kind, IReadOnlyCollection<Guid> ids, string userId)
    {
        var (table, column, type) = kind switch
        {
            OwnedKind.Item => ("Files", "GUID", "NVARCHAR(100)"),
            OwnedKind.Upload => ("Uploads", "Id", "UNIQUEIDENTIFIER"),
            OwnedKind.Share => ("Shares", "Id", "UNIQUEIDENTIFIER"),
            OwnedKind.Session => ("Sessions", "Id", "UNIQUEIDENTIFIER"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        // Seeks by ID: on a small Files table a scan is picked otherwise, which waits for other users'
        // locked rows. The index is part of the Files table's definition.
        var hints = kind == OwnedKind.Item ? "FORCESEEK, INDEX (UQ_Files_GUID)" : "FORCESEEK";

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        await using var command = new SqlCommand($@"
            SELECT TOP (1) 1 FROM OPENJSON(@Ids) WITH (Id {type} '$') i
            INNER JOIN {table} t WITH ({hints}) ON t.{column} = i.Id
            WHERE t.UserId <> @UserId", connection);
        command.CommandTimeout = 5;
        command.Parameters.AddWithValue("@Ids", JsonSerializer.Serialize(ids));
        command.Parameters.AddWithValue("@UserId", userId);
        return await command.ExecuteScalarAsync() != null;
    }

    // True if every ID is a file or folder of this account, whether or not it is in the recycle bin
    public Task<bool> OwnsAllItemsAsync(IReadOnlyCollection<Guid> ids, string userId) =>
        RetryOnDeadlockAsync(() => OwnsAllItemsOnceAsync(ids, userId));

    private async Task<bool> OwnsAllItemsOnceAsync(IReadOnlyCollection<Guid> ids, string userId)
    {
        if (ids.Count == 0)
            return true;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        // The IDs serialise in the lowercase 36-character form, which is how they are stored
        await using var command = new SqlCommand(@"
            SELECT COUNT(*) FROM OPENJSON(@Ids) WITH (Id NVARCHAR(100) '$') i
            WHERE NOT EXISTS (SELECT 1 FROM Files f WITH (FORCESEEK, INDEX (UQ_Files_GUID))
                              WHERE f.GUID = i.Id AND f.UserId = @UserId)", connection);
        command.Parameters.AddWithValue("@Ids", JsonSerializer.Serialize(ids));
        command.Parameters.AddWithValue("@UserId", userId);
        return Convert.ToInt32(await command.ExecuteScalarAsync()) == 0;
    }
}
