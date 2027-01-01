using Microsoft.Data.SqlClient;

namespace Backend.Services;

// What sign-in needs to know about an address before it checks anything
public partial class DatabaseServices
{
    public record SignInAccount(Guid Id, string Email, DateTime? TokensValidAfter);

    // Null when no account has the address
    public async Task<SignInAccount?> GetSignInAccountAsync(string email)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        await using var command = new SqlCommand("SELECT Id, Email, TokensValidAfter FROM Users WHERE Email = @Email", connection);
        command.Parameters.AddWithValue("@Email", email);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new SignInAccount(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetDateTime(2))
            : null;
    }
}
