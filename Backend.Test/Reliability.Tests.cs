using Backend.Models;
using Backend.Routes;
using Backend.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Backend.Test
{
    // What happens when the database fails part way through a request
    public class DatabaseFailureTests : IClassFixture<WebApplicationFactory<Program>>, IAsyncLifetime
    {
        private readonly WebApplicationFactory<Program> _baseFactory;
        private FreshDatabase _db = null!;
        private WebApplicationFactory<Program> _api = null!;

        public DatabaseFailureTests(WebApplicationFactory<Program> factory) => _baseFactory = factory;

        public async Task InitializeAsync()
        {
            _db = await FreshDatabase.CreateAsync();
            _api = _db.CreateFactory(_baseFactory);
        }

        public async Task DisposeAsync()
        {
            await _api.DisposeAsync();
            await _db.DisposeAsync();
        }

        [Fact]
        public async Task ADatabaseError_WhileCheckingTheAccessToken_Is503_Not401()
        {
            var user = await TestAccounts.CreateAsync(_api, "gate");
            await _db.ExecuteAsync("EXEC sp_rename 'Users.TokensValidAfter', 'Renamed', 'COLUMN'");

            var response = await user.Client.GetAsync("/files");

            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter.Should().NotBeNull();
        }

        // The rotation has committed by then: losing the new cookie would sign every session out later
        [Fact]
        public async Task Refresh_StillHandsOverTheNewCookie_WhenAFollowingWriteFails()
        {
            var user = await TestAccounts.CreateAsync(_api, "refresh");
            var client = _api.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var login = await client.PostAsJsonAsync("/user/login", new LoginModel { Email = user.Email, Password = TestAccounts.Password });
            var cookie = CookieOf(login);
            await _db.ExecuteAsync("CREATE TRIGGER TR_Test_Activity ON Users AFTER UPDATE AS IF UPDATE(LastActiveAt) THROW 50001, 'test', 1;");

            var refreshed = await RefreshAsync(client, cookie);

            refreshed.StatusCode.Should().Be(HttpStatusCode.OK, await refreshed.Content.ReadAsStringAsync());
            CookieOf(refreshed).Should().NotBe(cookie);
            (await RefreshAsync(client, CookieOf(refreshed))).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // A share link's path holds its token, so error lines name the route instead
        [Fact]
        public async Task ErrorLines_NameTheRoute_NeverThePathOrQuery()
        {
            var user = await TestAccounts.CreateAsync(_api, "lines");
            var logs = new CapturingLoggerProvider();
            var configured = _api.Services.GetRequiredService<IConfiguration>();
            // As deployed (Production, with its log levels), keeping the keys the test host signed in with
            await using var app = _api.WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Production").ConfigureLogging(logging => logging.AddProvider(logs));
                foreach (var key in new[] { "Jwt:Key", "Encryption:MasterKey" })
                    builder.UseSetting(key, configured[key]);
            });
            var anonymous = app.CreateClient();
            var signedIn = app.CreateClient();
            signedIn.DefaultRequestHeaders.Authorization = user.Client.DefaultRequestHeaders.Authorization;
            // Shaped like a real token, so that it is looked up
            var token = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var fileId = Guid.NewGuid().ToString();
            const string query = "?secret=InTheQuery";
            var password = new { password = "Typed-password-1" };

            // 503: the access token can't be checked
            await _db.ExecuteAsync("EXEC sp_rename 'Users.TokensValidAfter', 'Renamed', 'COLUMN'");
            (await signedIn.GetAsync($"/s/{token}{query}")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await signedIn.GetAsync($"/download/{fileId}{query}")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            await _db.ExecuteAsync("EXEC sp_rename 'Users.Renamed', 'TokensValidAfter', 'COLUMN'");

            // 500: any other failure
            await _db.ExecuteAsync("EXEC sp_rename 'Shares', 'SharesGone'");
            await _db.ExecuteAsync("EXEC sp_rename 'Files', 'FilesGone'");
            (await anonymous.GetAsync($"/s/{token}{query}")).StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            (await anonymous.PostAsJsonAsync($"/s/{token}/download{query}", password)).StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            (await signedIn.GetAsync($"/download/{fileId}{query}")).StatusCode.Should().Be(HttpStatusCode.InternalServerError);

            var all = string.Join("\n", logs.Messages.Select(m => m.Message));
            all.Should().Contain("Database unavailable on GET /s/{token}")
                .And.Contain("Database unavailable on GET /download/{fileId}")
                .And.Contain("Unhandled error on GET /s/{token}")
                .And.Contain("Unhandled error on POST /s/{token}/download")
                .And.Contain("Unhandled error on GET /download/{fileId}");
            foreach (var secret in new[] { token, fileId, "InTheQuery", password.password })
                all.Should().NotContain(secret);
        }

        private static string CookieOf(HttpResponseMessage response) =>
            response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("fv_refresh=")).Split(';')[0];

        private static Task<HttpResponseMessage> RefreshAsync(HttpClient client, string cookie)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/user/refresh");
            request.Headers.Add("Cookie", cookie);
            return client.SendAsync(request);
        }
    }

    public class AccessTokenGateEvictionTests
    {
        // A cache that lets a test evict at the moment an entry is being stored
        private sealed class HookedCache : IMemoryCache
        {
            private readonly MemoryCache _inner = new(new MemoryCacheOptions());
            public Action? BeforeStore;

            public ICacheEntry CreateEntry(object key)
            {
                BeforeStore?.Invoke();
                return _inner.CreateEntry(key);
            }

            public void Remove(object key) => _inner.Remove(key);
            public bool TryGetValue(object key, out object? value) => _inner.TryGetValue(key, out value);
            public void Dispose() => _inner.Dispose();
        }

        [Fact]
        public async Task AnEviction_JustBeforeAnAnswerIsCached_LeavesNothingStale()
        {
            var cache = new HookedCache();
            var gate = new AccessTokenGate(cache, new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Auth:UserStateCacheSeconds"] = "60" }).Build());
            var user = Guid.NewGuid().ToString();
            var stale = new DatabaseServices.UserAuthState(true, null);
            var fresh = new DatabaseServices.UserAuthState(false, null);
            cache.BeforeStore = () =>
            {
                cache.BeforeStore = null;
                gate.Evict(user);
            };

            await gate.GetStateAsync(user, () => Task.FromResult(stale));

            (await gate.GetStateAsync(user, () => Task.FromResult(fresh))).Should().Be(fresh);
        }
    }

    public class SmallFixTests(WebApplicationFactory<Program> factory) : IntegrationTestBase(factory)
    {
        [Fact]
        public async Task AWrongCodeWhenTurningTwoFactorOn_IsLogged()
        {
            var logs = new CapturingLoggerProvider();
            var app = WithHost(builder => builder.ConfigureTestServices(s => s.AddSingleton<ILoggerProvider>(logs)), Factory);
            var email = NewEmail();
            var client = await NewUserAsync(app, email);
            string[] Failures() => logs.Messages.Select(m => m.Message).Where(m => m.Contains("event=2fa_failed")).ToArray();

            // Nothing waiting to be turned on: nothing was guessed at
            (await client.PostAsJsonAsync("/user/2fa/enable", new { code = "000000" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            Failures().Should().BeEmpty();

            (await client.PostAsJsonAsync("/user/2fa/setup", new { password = Password })).StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.PostAsJsonAsync("/user/2fa/enable", new { code = "not-a-code" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

            Failures().Should().Equal($"FV_SECURITY event=2fa_failed user={email} ip=-");
        }

        [Fact]
        public async Task AnEmailChange_ForAnAccountDeletedMidRequest_Is404()
        {
            var email = NewEmail();
            var deleted = false;
            // The setting is read after the account has been loaded and before the link is stored
            var app = WithHost(builder => builder.ConfigureAppConfiguration((_, config) =>
                config.Add(new HookSource("EmailChange:MaxPerDay", () =>
                {
                    if (deleted)
                        return;
                    deleted = true;
                    // A configuration source can only be synchronous
#pragma warning disable xUnit1031
                    ExecuteSqlAsync("DELETE FROM Files WHERE UserId IN (SELECT Id FROM Users WHERE Email = @Email); " +
                        "DELETE FROM Users WHERE Email = @Email;", ("@Email", email)).GetAwaiter().GetResult();
#pragma warning restore xUnit1031
                }))), Factory);
            var client = await NewUserAsync(app, email);

            var response = await client.PostAsJsonAsync("/user/email/change", new { email = NewEmail(), currentPassword = Password });

            deleted.Should().BeTrue();
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        // A configuration source with no values that runs an action when one key is looked up
        private sealed class HookSource(string key, Action hook) : IConfigurationSource, IConfigurationProvider
        {
            public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

            public bool TryGet(string requested, out string? value)
            {
                if (requested == key)
                    hook();
                value = null;
                return false;
            }

            public void Set(string k, string? value) { }
            public void Load() { }
            public IChangeToken GetReloadToken() => new CancellationChangeToken(CancellationToken.None);
            public IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath) => earlierKeys;
        }

        [Fact]
        public async Task AnEmptyTrustedProxy_IsIgnored_AndOneThatIsNotAnAddressStopsTheStart()
        {
            var empty = WithSettings(("ForwardedHeaders:Enabled", "true"), ("ForwardedHeaders:KnownProxies:0", ""));
            (await Anonymous(empty).GetAsync("/ping")).StatusCode.Should().Be(HttpStatusCode.OK);

            var bad = WithSettings(("ForwardedHeaders:Enabled", "true"), ("ForwardedHeaders:KnownProxies:0", "my-proxy"));
            var start = () => bad.CreateClient();
            start.Should().Throw<InvalidOperationException>().WithMessage("*TRUSTED_PROXY*");
        }

        [Fact]
        public async Task TheVerifyEmailAnswer_IsDescribedInSwagger()
        {
            var app = WithSettings(("Swagger:Enabled", "true"));

            var document = await Anonymous(app).GetStringAsync("/swagger/v1/swagger.json");

            document.Should().Contain("VerifyEmailResponse").And.Contain("passwordReset");
        }

        [Fact]
        public void StorageOnDisk_CountsHiddenFiles_AndSaysWhenSomethingCouldNotBeRead()
        {
            if (OperatingSystem.IsWindows())
                return;
            var root = Directory.CreateTempSubdirectory("fv-stats-");
            var locked = root.CreateSubdirectory("locked");
            try
            {
                File.WriteAllBytes(Path.Combine(root.FullName, ".hidden"), new byte[100]);
                File.WriteAllBytes(Path.Combine(locked.FullName, "inside"), new byte[10]);
                AdminRoutes.StorageBytesOnDisk(root.FullName).Should().Be((110L, false));

                File.SetUnixFileMode(locked.FullName, UnixFileMode.None);
                if (!Environment.IsPrivilegedProcess)
                    AdminRoutes.StorageBytesOnDisk(root.FullName).Should().Be((100L, true));
            }
            finally
            {
                File.SetUnixFileMode(locked.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                root.Delete(recursive: true);
            }
        }

        [Fact]
        public void AWrongKindOfGeoIpDatabase_IsReportedOnce()
        {
            var logs = new CapturingLoggerProvider();
            using var loggers = LoggerFactory.Create(b => b.AddProvider(logs));
            var geo = new GeoIpService(Path.Combine(AppContext.BaseDirectory, "TestData", "GeoIP2-City-Test.mmdb"),
                loggers.CreateLogger<GeoIpService>());

            for (var i = 0; i < 3; i++)
                geo.TryLookup("81.2.69.142").Should().BeNull();

            logs.Messages.Count(m => m.Message.Contains("lookup failed")).Should().Be(1);
        }

        // xunit falls back to its own framework without a word when the name doesn't match
        [Fact]
        public void TheTestFrameworkName_NamesTheClass() =>
            LimitedTestFramework.TypeName.Should().Be(typeof(LimitedTestFramework).FullName);
    }

    // The app run as its own program, as in the container
    public class StartUpRefusalTests
    {
        private static async Task<(int ExitCode, string Output, string Errors)> RunApiAsync(params (string key, string value)[] settings)
        {
            var directory = Path.GetDirectoryName(typeof(Program).Assembly.Location)!;
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
            start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
            start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
            foreach (var (key, value) in settings)
                start.Environment[key] = value;
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill();
            }
            return (process.ExitCode, await output, await errors);
        }

        [Fact]
        public async Task ABadSetting_IsExplainedInOneLine()
        {
            var (exitCode, _, errors) = await RunApiAsync(
                ("Jwt__Key", "too-short"), ("ConnectionStrings__DefaultConnection", "Server=127.0.0.1,1;Database=FvTest_unused"));

            exitCode.Should().Be(1);
            errors.Trim().Should().StartWith("FileVault did not start: Jwt:Key").And.NotContain("\n");
        }

        [Fact]
        public async Task ADifferentMasterKey_IsExplained_WithoutAnUnhandledException()
        {
            await using var db = await FreshDatabase.CreateAsync();
            await db.ExecuteAsync("INSERT INTO MasterKeyState (Id, KeyFingerprint) VALUES (1, REPLICATE('0', 64))");

            var (exitCode, _, errors) = await RunApiAsync(
                ("Jwt__Key", Convert.ToBase64String(new byte[48])),
                ("Encryption__MasterKey", Convert.ToBase64String(new byte[32])),
                ("ConnectionStrings__DefaultConnection", db.AppConnectionString),
                ("StorageRoot", Directory.CreateTempSubdirectory("fv-start-").FullName));

            exitCode.Should().Be(1);
            errors.Should().Contain("FileVault did not start: ENCRYPTION_MASTER_KEY does not match").And.NotContain("Unhandled exception");
        }

        // db-init.sh as written, with a stand-in for sqlcmd: the schema step works, the login step is refused
        [Fact]
        public async Task DbInit_DoesNotRetry_APasswordSqlServerRefuses()
        {
            var folder = Directory.CreateTempSubdirectory("fv-dbinit-").FullName;
            var stub = Path.Combine(folder, "sqlcmd");
            var script = Path.Combine(folder, "db-init.sh");
            await File.WriteAllTextAsync(stub, "#!/bin/sh\ncase \"$*\" in *app-login*) echo 'Msg 33064: Password validation failed.'; exit 1;; esac\nexit 0\n");
            var original = await File.ReadAllTextAsync(Path.Combine(TestEnvironment.RepositoryRoot, "Backend/Docker/db/db-init.sh"));
            await File.WriteAllTextAsync(script, original.ReplaceLineEndings("\n").Replace("/opt/mssql-tools18/bin/sqlcmd", "sh " + stub));
            var start = new ProcessStartInfo("sh") { RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(script);
            start.Environment["FV_APP_PASSWORD"] = "refused-by-the-stub";

            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));

            process.ExitCode.Should().Be(1);
            (await errors).Should().Contain("password policy");
            (await output).Should().NotContain("retrying");
            Directory.Delete(folder, recursive: true);
        }
    }
}
