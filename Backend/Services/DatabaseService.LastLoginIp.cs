using Microsoft.Data.SqlClient;

namespace Backend.Services;

// The address of an account's last successful sign-in, which the failure limits don't apply to
public partial class DatabaseServices
{
    public Task<string?> GetLastLoginIpByEmailAsync(string email) =>
        ReadLastLoginIpAsync("SELECT LastLoginIp FROM Users WHERE Email = @Value", email);

    public Task<string?> GetLastLoginIpByIdAsync(string userId) =>
        ReadLastLoginIpAsync("SELECT LastLoginIp FROM Users WHERE Id = @Value", userId);

    private async Task<string?> ReadLastLoginIpAsync(string query, string value)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        await using var command = new SqlCommand(query, connection);
        command.Parameters.AddWithValue("@Value", value);
        return await command.ExecuteScalarAsync() as string;
    }
}
