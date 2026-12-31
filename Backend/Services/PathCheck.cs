using Microsoft.Data.SqlClient;

namespace Backend.Services;

// Items whose stored FilePath doesn't match their place in the folder tree, worked out from the
// parent links: an item with no parent is "/name", anything else is its parent's path + "/" + name.
//
// One thing differs by design and is left alone: an item binned on its own whose folder was later
// deleted for good has no parent but keeps its old path, which the bin shows as where it was (see
// DetachTrashedChildrenAsync). Such a path is kept while it still ends in "/name".
//
// Items that can't be reached from a top-level item (their parent is missing, or the links go in a
// circle) are counted and never changed. Only FilePath is written, in one transaction.
public static class PathCheck
{
    public record Result(int Items, int WrongLive, int WrongBinned, int Unreachable, int Repaired)
    {
        public int Wrong => WrongLive + WrongBinned;
    }

    public static async Task<Result> RunAsync(string connectionString, bool repair, CancellationToken ct = default)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);

        async Task<SqlDataReader> QueryAsync(string sql)
        {
            await using var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = 0 };
            return await command.ExecuteReaderAsync(ct);
        }

        // Keeps the API's changes out until the repair is committed
        if (repair)
            await (await QueryAsync("SELECT COUNT_BIG(*) FROM Files WITH (TABLOCKX, HOLDLOCK);")).DisposeAsync();

        // What every path should be, worked out top down
        await (await QueryAsync(@"
            WITH Tree AS (
                SELECT Id, GUID, UserId,
                       CASE WHEN TrashRootId = GUID
                                 AND RIGHT(FilePath COLLATE Latin1_General_100_BIN2, DATALENGTH(FileName) / 2 + 1)
                                     = N'/' + FileName COLLATE Latin1_General_100_BIN2
                            THEN FilePath COLLATE Latin1_General_100_BIN2
                            ELSE CAST(N'/' + FileName AS NVARCHAR(MAX)) COLLATE Latin1_General_100_BIN2
                       END AS Expected
                FROM Files WHERE ParentId IS NULL OR ParentId = N''
                UNION ALL
                SELECT f.Id, f.GUID, f.UserId,
                       CAST(t.Expected + N'/' + f.FileName AS NVARCHAR(MAX)) COLLATE Latin1_General_100_BIN2
                FROM Files f INNER JOIN Tree t ON f.ParentId = t.GUID AND f.UserId = t.UserId
            )
            SELECT Id, Expected INTO #Expected FROM Tree OPTION (MAXRECURSION 0);
            CREATE UNIQUE CLUSTERED INDEX IX_Expected ON #Expected (Id);")).DisposeAsync();

        // Compared byte for byte, so differences in case or trailing spaces count too
        const string wrong = "(f.FilePath IS NULL OR CAST(f.FilePath AS VARBINARY(MAX)) <> CAST(e.Expected AS VARBINARY(MAX)))";

        Result result;
        await using (var counts = await QueryAsync($@"
            SELECT COUNT(*),
                   COUNT(CASE WHEN e.Id IS NOT NULL AND f.DeletedAt IS NULL AND {wrong} THEN 1 END),
                   COUNT(CASE WHEN e.Id IS NOT NULL AND f.DeletedAt IS NOT NULL AND {wrong} THEN 1 END),
                   COUNT(CASE WHEN e.Id IS NULL THEN 1 END)
            FROM Files f LEFT JOIN #Expected e ON e.Id = f.Id;"))
        {
            await counts.ReadAsync(ct);
            // An unreachable row has no expected path: it is not counted as wrong
            var unreachable = counts.GetInt32(3);
            result = new Result(counts.GetInt32(0), counts.GetInt32(1), counts.GetInt32(2), unreachable, 0);
        }

        if (!repair)
            return result; // nothing was written; the transaction is dropped

        await using (var update = new SqlCommand(
            $"UPDATE f SET FilePath = e.Expected FROM Files f INNER JOIN #Expected e ON e.Id = f.Id WHERE {wrong};",
            connection, transaction) { CommandTimeout = 0 })
        {
            var repaired = await update.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
            return result with { Repaired = repaired };
        }
    }
}
