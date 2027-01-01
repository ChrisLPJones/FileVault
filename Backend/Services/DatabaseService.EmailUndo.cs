using Microsoft.Data.SqlClient;

namespace Backend.Services;

// Undoing a confirmed email change, with the link sent to the old address. The link is an
// 'undo-email-change' row in AccountTokens whose Email is that old address. Only using an undo
// link (which also ends the ones made after it), its expiry or deleting the account ends it:
// password changes, resets and further email changes must not.
public partial class DatabaseServices
{
    public enum EmailUndoOutcome { Invalid, Taken, Restored }

    public record EmailUndoResult(EmailUndoOutcome Outcome, string? UserId = null,
        string? RestoredEmail = null, string? ReplacedEmail = null, bool ReplacedWasVerified = false);

    // While an undo link can still put an address back, that address counts as taken for every
    // account but the link's own, so that nobody else can register it and make the undo fail.
    // Everything that gives an account an address checks this while holding that address's lock
    // (TakeEmailAddressLockAsync), which the change that stores the link holds for the old address.
    private static async Task<bool> IsAddressReservedAsync(SqlConnection connection, SqlTransaction? transaction,
        string email, string? exceptUserId)
    {
        await using var command = new SqlCommand(@"
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM AccountTokens WITH (INDEX (IX_AccountTokens_Email))
                WHERE Email = @Email AND Purpose = @Purpose AND UsedAt IS NULL AND ExpiresAt > SYSUTCDATETIME()
                  AND (@UserId IS NULL OR UserId <> @UserId)) THEN 1 ELSE 0 END", connection, transaction);
        command.Parameters.AddWithValue("@Email", email);
        command.Parameters.AddWithValue("@Purpose", AccountEmailService.UndoChangePurpose);
        command.Parameters.Add("@UserId", System.Data.SqlDbType.UniqueIdentifier).Value =
            exceptUserId == null ? DBNull.Value : Guid.Parse(exceptUserId);
        return Convert.ToInt32(await command.ExecuteScalarAsync()) == 1;
    }

    public async Task<bool> IsAddressReservedAsync(string email, string exceptUserId)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        return await IsAddressReservedAsync(connection, null, email, exceptUserId);
    }

    // Use an undo link: put its address back (confirmed), make the password unusable, end every
    // session, and drop the pending change, reset links and later undo links, in one transaction.
    // Taken (another account has the address now) changes nothing, so the link stays unused.
    public Task<EmailUndoResult> UndoEmailChangeAsync(string tokenHash) =>
        RetryOnDeadlockAsync(() => UndoEmailChangeOnceAsync(tokenHash));

    private async Task<EmailUndoResult> UndoEmailChangeOnceAsync(string tokenHash)
    {
        var invalid = new EmailUndoResult(EmailUndoOutcome.Invalid);

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        int tokenId;
        string userId, restored;
        await using (var find = new SqlCommand(@"
            SELECT Id, UserId, Email FROM AccountTokens
            WHERE TokenHash = @TokenHash AND Purpose = @Purpose AND UsedAt IS NULL AND ExpiresAt > SYSUTCDATETIME()
              AND Email IS NOT NULL", connection))
        {
            AddTokenHash(find, tokenHash);
            find.Parameters.AddWithValue("@Purpose", AccountEmailService.UndoChangePurpose);
            await using var reader = await find.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                return invalid;
            tokenId = reader.GetInt32(0);
            userId = reader.GetGuid(1).ToString();
            restored = reader.GetString(2);
        }

        // BCrypt is slow: hashed before any lock is taken
        var unusableHash = UnusablePasswordHash();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await TakeEmailAddressLockAsync(connection, transaction, restored);

        // Users first, then the tokens, like the other writers
        string? replaced = null;
        var replacedVerified = false;
        await using (var read = new SqlCommand("SELECT Email, EmailVerified FROM Users WITH (UPDLOCK) WHERE Id = @UserId", connection, transaction))
        {
            read.Parameters.AddWithValue("@UserId", userId);
            await using var reader = await read.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                replaced = reader.GetString(0);
                replacedVerified = reader.GetBoolean(1);
            }
        }
        if (replaced == null)
            return invalid;

        // Checked again now that the account is locked: another undo may have used or ended it
        await using (var use = new SqlCommand(@"
            UPDATE AccountTokens SET UsedAt = SYSUTCDATETIME()
            WHERE Id = @Id AND UsedAt IS NULL AND ExpiresAt > SYSUTCDATETIME()", connection, transaction))
        {
            use.Parameters.AddWithValue("@Id", tokenId);
            if (await use.ExecuteNonQueryAsync() == 0)
                return invalid;
        }

        int changed;
        try
        {
            await using var update = new SqlCommand(@"
                UPDATE Users SET Email = @Email, EmailVerified = 1, PasswordHash = @PasswordHash, TokensValidAfter = @Now
                WHERE Id = @UserId
                  AND NOT EXISTS (SELECT 1 FROM Users WITH (UPDLOCK, HOLDLOCK) WHERE Email = @Email AND Id <> @UserId)", connection, transaction);
            update.Parameters.AddWithValue("@Email", restored);
            update.Parameters.AddWithValue("@PasswordHash", unusableHash);
            update.Parameters.Add("@Now", System.Data.SqlDbType.DateTime2).Value = DateTime.UtcNow;
            update.Parameters.AddWithValue("@UserId", userId);
            changed = await update.ExecuteNonQueryAsync();
        }
        catch (SqlException ex) when (ex.Number is 2627 or 2601)
        {
            changed = 0;
        }
        // Rolled back when disposed, so the link is still unused
        if (changed == 0)
            return new EmailUndoResult(EmailUndoOutcome.Taken);

        await using (var clear = new SqlCommand(@"
            UPDATE RefreshTokens SET RevokedAt = SYSUTCDATETIME() FROM RefreshTokens WITH (INDEX (IX_RefreshTokens_UserId)) WHERE UserId = @UserId AND RevokedAt IS NULL;
            DELETE LoginChallenges FROM LoginChallenges WITH (INDEX (IX_LoginChallenges_UserId)) WHERE UserId = @UserId;
            UPDATE AccountTokens SET UsedAt = SYSUTCDATETIME()
            FROM AccountTokens WITH (INDEX (IX_AccountTokens_UserId))
            WHERE UserId = @UserId AND UsedAt IS NULL
              AND (Purpose IN (@Change, @Cancel, @Reset, @Verify) OR (Purpose = @Undo AND Id > @Id));", connection, transaction))
        {
            clear.Parameters.AddWithValue("@UserId", userId);
            clear.Parameters.AddWithValue("@Change", AccountEmailService.ChangePurpose);
            clear.Parameters.AddWithValue("@Cancel", AccountEmailService.CancelChangePurpose);
            clear.Parameters.AddWithValue("@Reset", AccountEmailService.ResetPurpose);
            clear.Parameters.AddWithValue("@Verify", AccountEmailService.VerifyPurpose);
            clear.Parameters.AddWithValue("@Undo", AccountEmailService.UndoChangePurpose);
            clear.Parameters.AddWithValue("@Id", tokenId);
            await clear.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        return new EmailUndoResult(EmailUndoOutcome.Restored, userId, restored, replaced, replacedVerified);
    }
}
