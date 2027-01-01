using Backend.Services;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Backend.Test
{
    public class ShareDownloadFramingTests(WebApplicationFactory<Program> factory)
        : IntegrationTestBase(factory, ("RateLimiting:share-download:PermitLimit", "1000"))
    {
        private const string Strict = "default-src 'none'; frame-ancestors 'none'";

        private static async Task<string> ShareAsync(HttpClient client, string itemId, string? password = null)
        {
            var response = await client.PostAsJsonAsync("/shares", new { itemId, password });
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            return (await ReadJsonAsync(response)).GetProperty("token").GetString()!;
        }

        // The share page's form post, from another origin
        private async Task<HttpResponseMessage> DownloadAsync(WebApplicationFactory<Program> app, string token, string password = "")
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/s/{token}/download")
            {
                Content = new FormUrlEncodedContent([new("password", password)])
            };
            request.Headers.Add("Origin", "https://evil.example");
            return await Anonymous(app).SendAsync(request);
        }

        private static string Csp(HttpResponseMessage response) => response.Headers.GetValues("Content-Security-Policy").Single();

        private static void ShouldBeStrict(HttpResponseMessage response)
        {
            Csp(response).Should().Be(Strict);
            response.Headers.GetValues("X-Frame-Options").Should().Equal("DENY");
        }

        [Fact]
        public async Task OnlyASuccessfulDownload_MayBeFramedByTheConfiguredFrontends()
        {
            var app = WithSettings(("RateLimiting:share-download:PermitLimit", "1000"),
                ("Cors:AllowedOrigins:0", "https://files.example.test/"), ("Cors:AllowedOrigins:1", "http://localhost:5173"),
                ("Cors:AllowedOrigins:2", ""));
            var client = await NewUserAsync();
            var file = await UploadFileAsync(client, "a.txt", "hello");
            var folder = await CreateFolderAsync(client, "Docs");
            var fileLink = await ShareAsync(client, file, "open sesame");
            var folderLink = await ShareAsync(client, folder);

            foreach (var response in new[] { await DownloadAsync(app, fileLink, "open sesame"), await DownloadAsync(app, folderLink) })
            {
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
                Csp(response).Should().Be("default-src 'none'; frame-ancestors https://files.example.test http://localhost:5173");
                response.Headers.Contains("X-Frame-Options").Should().BeFalse();
            }

            var wrong = await DownloadAsync(app, fileLink, "wrong");
            wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            ShouldBeStrict(wrong);
            ShouldBeStrict(await DownloadAsync(app, new string('a', 43)));
            ShouldBeStrict(await Anonymous(app).GetAsync($"/s/{folderLink}"));
            ShouldBeStrict(await client.GetAsync($"/download/{file}"));
        }

        [Fact]
        public async Task WithNoAllowedOrigin_TheDownloadKeepsTheStrictHeaders()
        {
            var app = WithSettings(("RateLimiting:share-download:PermitLimit", "1000"),
                ("Cors:AllowedOrigins:0", ""), ("Cors:AllowedOrigins:1", ""), ("Cors:AllowedOrigins:2", ""));
            var client = await NewUserAsync();
            var link = await ShareAsync(client, await UploadFileAsync(client, "a.txt", "hello"));

            var response = await DownloadAsync(app, link);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            ShouldBeStrict(response);
        }
    }

    public class FrameAncestorOriginTests(WebApplicationFactory<Program> factory)
        : IntegrationTestBase(factory, ("RateLimiting:share-download:PermitLimit", "1000"))
    {
        [Fact]
        public async Task TheHeader_IsBuiltFromSchemeAsciiHostAndPortOnly()
        {
            var app = WithSettings(("RateLimiting:share-download:PermitLimit", "1000"),
                ("Cors:AllowedOrigins:0", "https://user:pass@b\u00fccher.example:8443/path"),
                ("Cors:AllowedOrigins:1", "http://[::1]:5173"),
                ("Cors:AllowedOrigins:2", "HTTPS://Files.Example.Test:443"),
                ("Cors:AllowedOrigins:3", "*"));
            var client = await NewUserAsync();
            var file = await UploadFileAsync(client, "a.txt", "hello");
            var share = await ReadJsonAsync(await client.PostAsJsonAsync("/shares", new { itemId = file }));

            var response = await Anonymous(app).PostAsync($"/s/{share.GetProperty("token").GetString()}/download",
                new FormUrlEncodedContent([new("password", "")]));

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.GetValues("Content-Security-Policy").Single().Should().Be(
                "default-src 'none'; frame-ancestors https://xn--bcher-kva.example:8443 http://[::1]:5173 https://files.example.test");
        }
    }

    // A password change or sign-in that was under way when the account's sessions were ended
    public class StaleSignInTests(WebApplicationFactory<Program> factory) : IntegrationTestBase(factory)
    {
        [Fact]
        public async Task NothingIsWritten_OnceTheSessionsHaveBeenEndedSinceTheyWereRead()
        {
            var email = NewEmail();
            await NewUserAsync(email: email);
            var db = Factory.Services.GetRequiredService<IServiceScopeFactory>().CreateScope()
                .ServiceProvider.GetRequiredService<DatabaseServices>();
            var userId = (await TestDatabase.ScalarAsync(Factory, "SELECT Id FROM Users WHERE Email = @Email", ("@Email", email)))!.ToString()!;
            var seen = await db.GetUserAuthStateAsync(userId);
            async Task<string> HashAsync() =>
                (string)(await TestDatabase.ScalarAsync(Factory, "SELECT PasswordHash FROM Users WHERE Id = @Id", ("@Id", userId)))!;
            async Task<int> CountAsync(string table) =>
                Convert.ToInt32(await TestDatabase.ScalarAsync(Factory, $"SELECT COUNT(*) FROM {table} WHERE UserId = @Id", ("@Id", userId)));

            // A reset (or an undo) in between
            await ExecuteSqlAsync("UPDATE Users SET TokensValidAfter = SYSUTCDATETIME() WHERE Id = @Id", ("@Id", userId));
            var hash = await HashAsync();
            var tokens = await CountAsync("RefreshTokens");
            var challenges = await CountAsync("LoginChallenges");

            var change = await db.SetPasswordAndSignOutAsync(userId, "stale", seen: seen);
            change.StatusCode.Should().Be(401);
            (await HashAsync()).Should().Be(hash);
            var session = await db.CreateSessionAsync(userId, "test", null);
            (await db.StoreRefreshTokenAsync(userId, session, new string('A', 64), DateTime.UtcNow.AddDays(1), seen)).Should().BeFalse();
            (await CountAsync("RefreshTokens")).Should().Be(tokens);
            await db.StoreLoginChallengeAsync(userId, new string('B', 64), TimeSpan.FromMinutes(5), seen);
            (await CountAsync("LoginChallenges")).Should().Be(challenges);

            var now = await db.GetUserAuthStateAsync(userId);
            (await db.StoreRefreshTokenAsync(userId, await db.CreateSessionAsync(userId, "test", null), new string('C', 64),
                DateTime.UtcNow.AddDays(1), now)).Should().BeTrue();
            await db.StoreLoginChallengeAsync(userId, new string('D', 64), TimeSpan.FromMinutes(5), now);
            (await CountAsync("LoginChallenges")).Should().Be(challenges + 1);
            (await db.SetPasswordAndSignOutAsync(userId, "fresh", seen: now)).Success.Should().BeTrue();
            // Without `seen` (reset, administrator) the change is unconditional
            (await db.SetPasswordAndSignOutAsync(userId, "again")).Success.Should().BeTrue();
        }

        [Fact]
        public async Task APasswordChange_OvertakenByAReset_Is401_AndWritesNothing()
        {
            var email = NewEmail();
            var reset = false;
            var armed = false;
            // The limit is read after the account's state and before the new password is written
            var app = WithHost(builder => builder.ConfigureAppConfiguration((_, config) =>
                config.Add(new Hook("RateLimiting:confirm-failures:PermitLimit", () =>
                {
                    if (!armed || reset)
                        return;
                    reset = true;
                    // A configuration source can only be synchronous
#pragma warning disable xUnit1031
                    ExecuteSqlAsync("UPDATE Users SET TokensValidAfter = SYSUTCDATETIME() WHERE Email = @Email", ("@Email", email))
                        .GetAwaiter().GetResult();
#pragma warning restore xUnit1031
                }))), Factory);
            var client = await NewUserAsync(app, email);
            async Task<object?> HashAsync() =>
                await TestDatabase.ScalarAsync(Factory, "SELECT PasswordHash FROM Users WHERE Email = @Email", ("@Email", email));
            var before = await HashAsync();
            armed = true;

            var response = await client.PostAsJsonAsync("/user/password",
                new { currentPassword = Password, newPassword = "N3wPassword!" });

            reset.Should().BeTrue();
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await ReadJsonAsync(response)).GetProperty("error").GetString().Should().Be("Invalid token");
            response.Headers.Contains("Set-Cookie").Should().BeFalse();
            (await HashAsync()).Should().Be(before);
        }

        // A configuration source with no values that runs an action when one key is looked up
        private sealed class Hook(string key, Action action) : IConfigurationSource, IConfigurationProvider
        {
            public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

            public bool TryGet(string requested, out string? value)
            {
                if (requested == key)
                    action();
                value = null;
                return false;
            }

            public void Set(string k, string? value) { }
            public void Load() { }
            public IChangeToken GetReloadToken() => new CancellationChangeToken(CancellationToken.None);
            public IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath) => earlierKeys;
        }
    }

    public class TokenLifetimeTests(WebApplicationFactory<Program> factory)
        : IntegrationTestBase(factory, ("RateLimiting:email:PermitLimit", "1000"))
    {
        private static (long IssuedAt, long Expires) Times(string token)
        {
            var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
            return (long.Parse(jwt.Claims.Single(c => c.Type == "fv_iat_ms").Value),
                long.Parse(jwt.Claims.Single(c => c.Type == "exp").Value));
        }

        [Fact]
        public async Task ARenamedToken_ExpiresWithTheOldOne_AndIsRefusedWhenItWouldBe()
        {
            var email = NewEmail();
            var client = await NewUserAsync(email: email);
            var old = client.DefaultRequestHeaders.Authorization!.Parameter!;
            await Task.Delay(1100);

            var response = await client.PatchAsJsonAsync("/user/profile", new { firstName = "New", lastName = "Name" });

            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            var renamed = (await ReadJsonAsync(response)).GetProperty("token").GetString()!;
            Times(renamed).Should().Be(Times(old));
            var other = Anonymous();
            other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", renamed);
            (await other.GetAsync("/user/info")).StatusCode.Should().Be(HttpStatusCode.OK);

            await ExecuteSqlAsync("UPDATE Users SET TokensValidAfter = @After WHERE Email = @Email",
                ("@After", DateTimeOffset.FromUnixTimeMilliseconds(Times(old).IssuedAt + 5).UtcDateTime), ("@Email", email));
            (await other.GetAsync("/user/info")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            // Put the sessions back for the clean-up
            await ExecuteSqlAsync("UPDATE Users SET TokensValidAfter = NULL WHERE Email = @Email", ("@Email", email));
        }

        [Fact]
        public async Task TheTokenAfterAPasswordChange_IsAccepted()
        {
            var client = await NewUserAsync();

            var response = await client.PostAsJsonAsync("/user/password", new { currentPassword = Password, newPassword = "N3wPassword!" });

            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", (await ReadJsonAsync(response)).GetProperty("token").GetString());
            (await client.GetAsync("/user/info")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    // A reset, or a request for an email change, under way while something ends the account's sessions
    public class OvertakenRequestTests(WebApplicationFactory<Program> factory)
        : IntegrationTestBase(factory, ("RateLimiting:email:PermitLimit", "1000"))
    {
        // Hold the account's row so the request stops at its write, end the sessions, let it go on
        private async Task<HttpResponseMessage> OvertakeAsync(string userId, Func<Task<HttpResponseMessage>> request)
        {
            await using var blocker = new SqlConnection(
                new SqlConnectionStringBuilder(TestEnvironment.ConnectionString) { Pooling = false }.ConnectionString);
            await blocker.OpenAsync();
            await using var transaction = (SqlTransaction)await blocker.BeginTransactionAsync();
            async Task<object?> RunAsync(string sql)
            {
                await using var command = new SqlCommand(sql, blocker, transaction);
                command.Parameters.AddWithValue("@Id", userId);
                return await command.ExecuteScalarAsync();
            }

            await RunAsync("SELECT 1 FROM Users WITH (UPDLOCK, ROWLOCK) WHERE Id = @Id;");
            var spid = Convert.ToInt32(await RunAsync("SELECT @@SPID"));
            var pending = request();
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (Convert.ToInt32(await TestDatabase.ScalarAsync(Factory,
                       "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @Session", ("@Session", spid))) == 0)
            {
                pending.IsCompleted.Should().BeFalse("the request should be waiting on the account's row");
                DateTime.UtcNow.Should().BeBefore(deadline);
                await Task.Delay(20);
            }
            await RunAsync("UPDATE Users SET TokensValidAfter = SYSUTCDATETIME() WHERE Id = @Id");
            await transaction.CommitAsync();
            return await pending;
        }

        private async Task<string> ScalarAsync(string sql, string name, object value) =>
            (await TestDatabase.ScalarAsync(Factory, sql, (name, value)))!.ToString()!;

        [Fact]
        public async Task AResetPasswordInProgress_IsNotWritten()
        {
            var email = NewEmail();
            await NewUserAsync(email: email);
            var userId = await ScalarAsync("SELECT Id FROM Users WHERE Email = @Email", "@Email", email);
            var token = new string('d', 43);
            await ExecuteSqlAsync(@"INSERT INTO AccountTokens (UserId, Purpose, TokenHash, Email, ExpiresAt)
                VALUES (@Id, 'reset-password', @Hash, @Email, DATEADD(hour, 1, SYSUTCDATETIME()))",
                ("@Id", userId), ("@Hash", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))), ("@Email", email));
            var before = await ScalarAsync("SELECT PasswordHash FROM Users WHERE Id = @Id", "@Id", userId);

            var response = await OvertakeAsync(userId,
                () => Anonymous().PostAsJsonAsync("/user/reset-password", new { token, newPassword = "N3wPassword!" }));

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
            (await ScalarAsync("SELECT PasswordHash FROM Users WHERE Id = @Id", "@Id", userId)).Should().Be(before);
        }

        [Fact]
        public async Task AnEmailChangeInProgress_IsNotStored()
        {
            var email = NewEmail();
            var client = await NewUserAsync(email: email);
            var userId = await ScalarAsync("SELECT Id FROM Users WHERE Email = @Email", "@Email", email);

            var response = await OvertakeAsync(userId,
                () => client.PostAsJsonAsync("/user/email/change", new { email = NewEmail(), currentPassword = Password }));

            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, await response.Content.ReadAsStringAsync());
            (await ScalarAsync("SELECT COUNT(*) FROM AccountTokens WHERE UserId = @Id AND Purpose = 'change-email'", "@Id", userId)).Should().Be("0");
            await ExecuteSqlAsync("UPDATE Users SET TokensValidAfter = NULL WHERE Id = @Id", ("@Id", userId));
        }
    }

    public class PasswordChangeLimitTests(WebApplicationFactory<Program> factory) : IntegrationTestBase(factory)
    {
        [Fact]
        public async Task ChangesPastTheLimit_Are429_UntilAPasswordFromOutsideClearsTheCount()
        {
            var logs = new CapturingLoggerProvider();
            var app = WithHost(builder => builder.ConfigureTestServices(s => s.AddSingleton<ILoggerProvider>(logs)), Factory);
            var email = NewEmail();
            var adminEmail = NewEmail();
            var client = await NewUserAsync(app, email);
            var admin = await NewUserAsync(app, adminEmail);
            await ExecuteSqlAsync("UPDATE Users SET IsAdmin = 1 WHERE Email = @Email", ("@Email", adminEmail));
            var userId = (await TestDatabase.ScalarAsync(Factory, "SELECT Id FROM Users WHERE Email = @Email", ("@Email", email)))!.ToString()!;
            var password = Password;

            async Task<HttpResponseMessage> ChangeAsync(string current)
            {
                var next = password == Password ? "N3wPassword!" : Password;
                var response = await client.PostAsJsonAsync("/user/password", new { currentPassword = current, newPassword = next });
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    password = next;
                    client.DefaultRequestHeaders.Authorization =
                        new AuthenticationHeaderValue("Bearer", (await ReadJsonAsync(response)).GetProperty("token").GetString());
                    // The new token carries exactly the moment stored, so it is accepted
                    (await client.GetAsync("/user/info")).StatusCode.Should().Be(HttpStatusCode.OK);
                }
                return response;
            }

            // Wrong current passwords don't count against it
            for (var i = 0; i < 6; i++)
                (await ChangeAsync("wrong-Passw0rd")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            for (var i = 0; i < 5; i++)
                (await ChangeAsync(password)).StatusCode.Should().Be(HttpStatusCode.OK);

            var limited = await ChangeAsync(password);
            limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter!.Delta!.Value.Should().BeGreaterThan(TimeSpan.Zero);
            (await ReadJsonAsync(limited)).GetProperty("error").GetString().Should()
                .StartWith("Too many attempts. Please try again later, or "); // how to get back in
            logs.Messages.Select(m => m.Message).Should().Contain($"FV_SECURITY event=rate_limited user={email} ip=-");

            (await admin.PutAsJsonAsync($"/admin/users/{userId}/password", new { password = "Adm1nSetPassword" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            client = await LogInAsync(app, email, "Adm1nSetPassword");
            (await ChangeAsync("Adm1nSetPassword")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    public class AdminPendingEmailTests(WebApplicationFactory<Program> factory)
        : IntegrationTestBase(factory, ("RateLimiting:email:PermitLimit", "1000"))
    {
        [Fact]
        public async Task TheUserList_ShowsAnUnexpiredPendingEmail()
        {
            var adminEmail = NewEmail();
            var email = NewEmail();
            var pending = NewEmail();
            var admin = await NewUserAsync(email: adminEmail);
            var user = await NewUserAsync(email: email);
            await ExecuteSqlAsync("UPDATE Users SET IsAdmin = 1 WHERE Email = @Email", ("@Email", adminEmail));
            async Task<JsonElement> RowAsync()
            {
                var response = await admin.GetAsync("/admin/users");
                response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
                return (await ReadArrayAsync(response)).Single(u => u.GetProperty("email").GetString() == email);
            }

            var row = await RowAsync();
            row.GetProperty("pendingEmail").ValueKind.Should().Be(JsonValueKind.Null);
            row.GetProperty("pendingEmailExpiresAt").ValueKind.Should().Be(JsonValueKind.Null);

            (await user.PostAsJsonAsync("/user/email/change", new { email = pending, currentPassword = Password }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            row = await RowAsync();
            row.GetProperty("pendingEmail").GetString().Should().Be(pending);
            row.GetProperty("pendingEmailExpiresAt").GetDateTime().Should().BeCloseTo(DateTime.UtcNow.AddHours(24), TimeSpan.FromMinutes(5));

            await ExecuteSqlAsync("UPDATE AccountTokens SET ExpiresAt = DATEADD(minute, -1, SYSUTCDATETIME()) WHERE Email = @Email",
                ("@Email", pending));
            (await RowAsync()).GetProperty("pendingEmail").ValueKind.Should().Be(JsonValueKind.Null);

            var stats = await ReadJsonAsync(await admin.GetAsync("/admin/stats"));
            stats.GetProperty("diskIncomplete").ValueKind.Should().BeOneOf(JsonValueKind.True, JsonValueKind.False);
        }
    }

    public class TwoFactorEnableBookkeepingTests(WebApplicationFactory<Program> factory) : IntegrationTestBase(factory)
    {
        // The API's login may not create triggers; the test database's owner may
        private static async Task AsOwnerAsync(string sql)
        {
            await using var connection = new SqlConnection(TestEnvironment.ConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        [Fact]
        public async Task AFailureSigningOutOtherSessions_StillReturnsTheRecoveryCodes_AndIsLogged()
        {
            var logs = new CapturingLoggerProvider();
            var app = WithHost(builder => builder.ConfigureTestServices(s => s.AddSingleton<ILoggerProvider>(logs)), Factory);
            var email = NewEmail();
            var client = await NewUserAsync(app, email);
            await LogInAsync(app, email); // another session to sign out
            var userId = (await TestDatabase.ScalarAsync(Factory, "SELECT Id FROM Users WHERE Email = @Email", ("@Email", email)))!.ToString()!;
            var setup = await client.PostAsJsonAsync("/user/2fa/setup", new { password = Password });
            var secret = SecurityLogTests.FromBase32((await ReadJsonAsync(setup)).GetProperty("secret").GetString()!);
            var trigger = $"trg_fail_{Guid.NewGuid():N}";
            await AsOwnerAsync($@"CREATE TRIGGER {trigger} ON RefreshTokens AFTER UPDATE AS
                IF EXISTS (SELECT 1 FROM inserted WHERE UserId = '{Guid.Parse(userId)}') THROW 50000, 'revoking fails', 1;");
            try
            {
                var response = await client.PostAsJsonAsync("/user/2fa/enable",
                    new { code = Totp.Code(secret, Totp.CurrentStep(DateTimeOffset.UtcNow)) });

                response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
                var body = await ReadJsonAsync(response);
                body.GetProperty("recoveryCodes").GetArrayLength().Should().Be(10);
                body.GetProperty("otherSessionsSignedOut").GetInt32().Should().Be(0);
                body.GetProperty("otherSessionsFailed").GetBoolean().Should().BeTrue();
                var messages = logs.Messages.Select(m => m.Message).ToList();
                messages.Should().Contain($"FV_SECURITY event=2fa_changed user={email} ip=-");
                messages.Should().Contain(m => m.StartsWith("Could not sign out the other sessions"));
            }
            finally
            {
                await AsOwnerAsync($"DROP TRIGGER {trigger}");
            }
        }
    }

    public class ExpiredEmailLinkCleanupTests(WebApplicationFactory<Program> factory) : IntegrationTestBase(factory)
    {
        [Fact]
        public async Task TheCleanupPass_DeletesExpiredLinks_ButNotTheOnesTheDailyLimitStillCounts()
        {
            var email = NewEmail();
            await NewUserAsync(email: email);
            var userId = (await TestDatabase.ScalarAsync(Factory, "SELECT Id FROM Users WHERE Email = @Email", ("@Email", email)))!.ToString()!;

            async Task<string> AddAsync(string purpose, int expiresInMinutes, int ageHours)
            {
                var hash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                await ExecuteSqlAsync(@"INSERT INTO AccountTokens (UserId, Purpose, TokenHash, Email, ExpiresAt, CreatedAt)
                    VALUES (@Id, @Purpose, @Hash, @Email, DATEADD(minute, @Expires, SYSUTCDATETIME()), DATEADD(hour, -@Age, SYSUTCDATETIME()))",
                    ("@Id", userId), ("@Purpose", purpose), ("@Hash", hash), ("@Email", email), ("@Expires", expiresInMinutes), ("@Age", ageHours));
                return hash;
            }

            var expired = new List<string>();
            var kept = new List<string>();
            foreach (var purpose in new[]
                     {
                         AccountEmailService.VerifyPurpose, AccountEmailService.ResetPurpose, AccountEmailService.ChangePurpose,
                         AccountEmailService.CancelChangePurpose, AccountEmailService.UndoChangePurpose
                     })
            {
                expired.Add(await AddAsync(purpose, -1, 25));
                kept.Add(await AddAsync(purpose, 60, 25));
            }
            // Expired but under 24 hours old: still counted against EmailChange:MaxPerDay
            kept.Add(await AddAsync(AccountEmailService.ChangePurpose, -1, 23));

            await Factory.Services.GetServices<IHostedService>().OfType<StorageCleanupService>().Single().RunOnceAsync();

            var left = new List<string>();
            foreach (var hash in expired.Concat(kept))
                if (await TestDatabase.ScalarAsync(Factory, "SELECT 1 FROM AccountTokens WHERE TokenHash = @Hash", ("@Hash", hash)) != null)
                    left.Add(hash);
            left.Should().BeEquivalentTo(kept);
        }
    }
}
