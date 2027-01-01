using Microsoft.Data.SqlClient;

namespace Backend.Services;

// Email verification and password reset (Users.EmailVerified, the AccountTokens table)
public partial class DatabaseServices
{
    public async Task<bool> IsEmailVerifiedAsync(string userId)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        const string query = "SELECT EmailVerified FROM Users WHERE Id = @UserId";
        await using var command = new SqlCommand(query, connection);
        command.Parameters.AddWithValue("@UserId", userId);
        return await command.ExecuteScalarAsync() is bool verified && verified;
    }

    public async Task SetEmailVerifiedAsync(string userId, bool verified)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        const string query = "UPDATE Users SET EmailVerified = @Verified WHERE Id = @UserId";
        await using var command = new SqlCommand(query, connection);
        command.Parameters.AddWithValue("@Verified", verified);
        command.Parameters.AddWithValue("@UserId", userId);
        await command.ExecuteNonQueryAsync();
    }



    // Store a new single-use token (hash only). Earlier unused tokens for the same purpose stop
    // working, so only the most recent email's link can be used; expired ones are cleared out.
    public Task StoreAccountTokenAsync(string userId, string purpose, string tokenHash, string? email, DateTime expiresAtUtc) =>
        RetryOnDeadlockAsync(() => StoreAccountTokenOnceAsync(userId, purpose, tokenHash, email, expiresAtUtc));

    private async Task StoreAccountTokenOnceAsync(string userId, string purpose, string tokenHash, string? email, DateTime expiresAtUtc)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        const string query = @"
            DELETE AccountTokens FROM AccountTokens WITH (INDEX (IX_AccountTokens_UserId)) WHERE UserId = @UserId AND ExpiresAt < SYSUTCDATETIME();
            UPDATE AccountTokens SET UsedAt = SYSUTCDATETIME()
            FROM AccountTokens WITH (INDEX (IX_AccountTokens_UserId))
            WHERE UserId = @UserId AND Purpose = @Purpose AND UsedAt IS NULL;
            INSERT INTO AccountTokens (UserId, Purpose, TokenHash, Email, ExpiresAt)
            VALUES (@UserId, @Purpose, @TokenHash, @Email, @ExpiresAt);";

        await using var command = new SqlCommand(query, connection);
        command.Parameters.AddWithValue("@UserId", userId);
        command.Parameters.AddWithValue("@Purpose", purpose);
        AddTokenHash(command, tokenHash);
        command.Parameters.AddWithValue("@Email", (object?)email ?? DBNull.Value);
        command.Parameters.AddWithValue("@ExpiresAt", expiresAtUtc);
        await command.ExecuteNonQueryAsync();
    }

    // Delete expired tokens of every user and purpose, so the addresses on them aren't kept longer
    // than their links. A change-of-address row also stays until it is 24 hours old: the daily limit
    // and the cooldown count those (TryStoreEmailChangeTokenAsync). Rows are found first and then
    // deleted one at a time by primary key, so no statement holds locks on more than one row and
    // can't deadlock with the writers that lock a user's rows. Returns how many went.
    public Task<int> DeleteExpiredAccountTokensAsync() => RetryOnDeadlockAsync(async () =>
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        var ids = new List<int>();
        await using (var find = new SqlCommand(@"
            SELECT Id FROM AccountTokens
            WHERE ExpiresAt < SYSUTCDATETIME()
              AND (Purpose <> @ChangePurpose OR CreatedAt < DATEADD(hour, -24, SYSUTCDATETIME()))", connection))
        {
            find.Parameters.AddWithValue("@ChangePurpose", AccountEmailService.ChangePurpose);
            await using var reader = await find.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                ids.Add(reader.GetInt32(0));
        }

        var deleted = 0;
        await using var delete = new SqlCommand("DELETE AccountTokens FROM AccountTokens WITH (FORCESEEK) WHERE Id = @Id", connection);
        var id = delete.Parameters.Add("@Id", System.Data.SqlDbType.Int);
        foreach (var expired in ids)
        {
            id.Value = expired;
            deleted += await delete.ExecuteNonQueryAsync();
        }
        return deleted;
    });

    public record AccountTokenUse(string UserId, string? Email);

    // The account of a token that can still be used, without using it; null otherwise
    public async Task<string?> FindAccountTokenUserAsync(string purpose, string tokenHash)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        await using var command = new SqlCommand(@"
            SELECT UserId FROM AccountTokens
            WHERE TokenHash = @TokenHash AND Purpose = @Purpose AND UsedAt IS NULL AND ExpiresAt > SYSUTCDATETIME()", connection);
        AddTokenHash(command, tokenHash);
        command.Parameters.AddWithValue("@Purpose", purpose);
        return await command.ExecuteScalarAsync() is Guid id ? id.ToString() : null;
    }

    // Atomically use a token: returns its user (and email) if it was unused and unexpired, else null
    public async Task<AccountTokenUse?> ConsumeAccountTokenAsync(string purpose, string tokenHash)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        const string query = @"
            UPDATE AccountTokens SET UsedAt = SYSUTCDATETIME()
            OUTPUT inserted.UserId, inserted.Email
            WHERE TokenHash = @TokenHash AND Purpose = @Purpose
              AND UsedAt IS NULL AND ExpiresAt > SYSUTCDATETIME();";

        await using var command = new SqlCommand(query, connection);
        AddTokenHash(command, tokenHash);
        command.Parameters.AddWithValue("@Purpose", purpose);

        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;

        return new AccountTokenUse(reader.GetGuid(0).ToString(), reader.IsDBNull(1) ? null : reader.GetString(1));
    }
}
