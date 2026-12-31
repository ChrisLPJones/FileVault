using Backend.Models;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Backend.Services;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Backend.Test
{
    // DELETE /user needs the account's password
    public static class AccountCleanup
    {
        // The request itself, for tests that look at the answer
        public static Task<HttpResponseMessage> DeleteAccountAsync(this HttpClient client,
            string password = TestAccounts.Password, string? token = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Delete, "/user") { Content = JsonContent.Create(new { password }) };
            if (token != null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client.SendAsync(request);
        }

        // Remove a test account afterwards. If the API won't (the test changed its password, say), it
        // is deleted straight from the shared test database, so accounts don't pile up there.
        public static async Task CleanUpAccountAsync(this HttpClient client,
            string password = TestAccounts.Password, string? token = null)
        {
            using var response = await client.DeleteAccountAsync(password, token);
            token ??= client.DefaultRequestHeaders.Authorization?.Parameter;
            if (response.IsSuccessStatusCode || token == null)
                return;

            var userId = new JwtSecurityTokenHandler().ReadJwtToken(token).Subject;
            TestDatabaseGuard.AssertTestDatabase(TestEnvironment.ConnectionString);
            await using var connection = new SqlConnection(TestEnvironment.ConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand(
                "DELETE FROM Files WHERE UserId = @Id; DELETE FROM Users WHERE Id = @Id;", connection);
            command.Parameters.AddWithValue("@Id", userId);
            await command.ExecuteNonQueryAsync();
        }
    }

    // Helpers for tests that need a throwaway account with some files. Delete the account
    // (CleanUpAccountAsync) when the test is done.
    public static class TestAccounts
    {
        public const string Password = "TestPassw0rd";

        public record Account(HttpClient Client, string UserId, string Email);

        // Hosted mode refuses to start without a real email sender; tests that run hosted mode and don't
        // read emails use this one, which sends nothing
        public static WebApplicationFactory<Program> WithNoopEmail(WebApplicationFactory<Program> factory) =>
            factory.WithWebHostBuilder(WithNoopEmailServices);

        public static void WithNoopEmailServices(IWebHostBuilder builder) =>
            builder.ConfigureTestServices(services => services.AddSingleton<IEmailSender, NoopEmailSender>());

        private sealed class NoopEmailSender : IEmailSender
        {
            public Task SendAsync(EmailMessage message, CancellationToken ct = default) => Task.CompletedTask;
        }

        // The app with a login rate limit high enough for tests that create many accounts
        public static WebApplicationFactory<Program> WithoutLoginLimit(WebApplicationFactory<Program> factory) =>
            factory.WithWebHostBuilder(builder =>
            {
                builder.UseSetting("RateLimiting:auth:PermitLimit", "1000");
                builder.UseSetting("RateLimiting:signup:PermitLimit", "1000"); // hosted mode
            });

        // Register a new user, confirm their email address and log them in; the client sends their access token
        public static async Task<Account> CreateAsync(WebApplicationFactory<Program> factory, string prefix, string? email = null)
        {
            var client = factory.CreateClient();
            email ??= $"{prefix}_{Guid.NewGuid():N}@example.test";
            (await client.PostAsJsonAsync("/user/register",
                new UserModel { FirstName = prefix, LastName = "User", Email = email, Password = Password }))
                .EnsureSuccessStatusCode();
            await TestDatabase.MarkEmailVerifiedAsync(factory, email);

            await LoginAsync(client, email);
            var token = client.DefaultRequestHeaders.Authorization!.Parameter!;
            return new Account(client, new JwtSecurityTokenHandler().ReadJwtToken(token).Subject, email);
        }

        // Log an existing test account in; the client then sends its access token
        public static async Task<HttpClient> LoginAsync(HttpClient client, string email, string password = Password)
        {
            var login = await client.PostAsJsonAsync("/user/login", new LoginModel { Email = email, Password = password });
            login.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
            var token = json.RootElement.GetProperty("success").GetString()!;

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }

        // Upload a file and return its ID
        public static async Task<string> UploadAsync(HttpClient client, string fileName, byte[] bytes,
            string contentType = "application/octet-stream", string? parentId = null)
        {
            var content = new MultipartFormDataContent();
            if (parentId != null)
                content.Add(new StringContent(parentId), "parentId");
            content.Add(new ByteArrayContent(bytes) { Headers = { ContentType = MediaTypeHeaderValue.Parse(contentType) } }, "file", fileName);

            var response = await client.PostAsync("/upload", content);
            response.StatusCode.Should().Be(HttpStatusCode.OK);

            var files = await ListAsync(client);
            var path = parentId == null ? $"/{fileName}" : null;
            return files.Last(f => f.GetProperty("name").GetString() == fileName &&
                (path == null || f.GetProperty("path").GetString() == path)).GetProperty("_id").GetString()!;
        }

        public static async Task<string> CreateFolderAsync(HttpClient client, string name, string? parentId = null)
        {
            var response = await client.PostAsJsonAsync("/folder", new { name, parentId });
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.GetProperty("_id").GetString()!;
        }

        public static async Task<JsonElement[]> ListAsync(HttpClient client)
        {
            using var json = JsonDocument.Parse(await client.GetStringAsync("/files"));
            return json.RootElement.EnumerateArray().Select(e => e.Clone()).ToArray();
        }

        public static async Task<JsonElement> GetItemAsync(HttpClient client, string id) =>
            (await ListAsync(client)).Single(f => f.GetProperty("_id").GetString() == id);
    }
}
