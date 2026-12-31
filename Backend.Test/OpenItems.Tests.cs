using Backend.Routes;
using Backend.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http.Json;

namespace Backend.Test
{
    public class NameSetTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Take_GivesTheNamesGetUniqueNameWould(bool ignoreCase)
        {
            var comparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            string[] existing = ["a.txt", "a (2).txt", "A (3).txt", "dir.v2", "b (1)", ".env"];
            string[] pool = ["a.txt", "A.txt", "a (1).txt", "a (2).txt", "dir.v2", "b", ".env"];
            var reference = new HashSet<string>(existing, comparer);
            var names = new NameSet(new HashSet<string>(existing, comparer));
            var random = new Random(7);
            var given = new List<string>();

            for (var i = 0; i < 600; i++)
            {
                if (given.Count > 0 && random.Next(10) == 0)
                {
                    var released = given[random.Next(given.Count)];
                    given.Remove(released);
                    reference.Remove(released);
                    names.Release(released);
                    continue;
                }
                var name = pool[random.Next(pool.Length)];
                var isDirectory = random.Next(2) == 0;
                var expected = FileServices.GetUniqueName(name, isDirectory, reference);
                reference.Add(expected);

                var actual = names.Take(name, isDirectory);

                actual.Should().Be(expected);
                given.Add(actual);
            }
        }

        // With the numbering restarting at (1) each time this is some 1.25 billion lookups
        [Fact]
        public void Take_DoesNotRecountFromOneForEveryItem()
        {
            var names = new NameSet(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            var started = System.Diagnostics.Stopwatch.StartNew();

            var last = "";
            for (var i = 0; i < 50_000; i++)
                last = names.Take("photo.jpg", false);

            last.Should().Be("photo (49999).jpg");
            started.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(60));
        }
    }

    public class ListingAndRestoreLimitTests(WebApplicationFactory<Program> factory) : HardeningTestBase(factory)
    {
        private async Task<string> UserIdOfAsync(string itemId) =>
            (await TestDatabase.ScalarAsync(Factory, "SELECT UserId FROM Files WHERE GUID = @Id", ("@Id", itemId)))!
                .ToString()!.ToLowerInvariant();

        private WebApplicationFactory<Program> Listing(int permits, int queue, int waitSeconds) => WithSettings(
            ("RateLimiting:listing:PermitLimit", $"{permits}"), ("RateLimiting:listing:QueueLimit", $"{queue}"),
            ("RateLimiting:listing:WaitSeconds", $"{waitSeconds}"));

        [Theory]
        [InlineData("/files")]
        [InlineData("/trash")]
        public async Task Listings_ShareOneLimitPerAccount(string url)
        {
            var app = Listing(permits: 2, queue: 0, waitSeconds: 10);
            var client = await NewUserAsync(app);
            var other = await NewUserAsync(app);
            var userId = await UserIdOfAsync(await CreateFolderAsync(client, "f"));
            var slots = app.Services.GetRequiredService<ListingSlots>();

            using (await slots.EnterAsync(userId))
            {
                (await client.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK);
                using (await slots.EnterAsync(userId))
                {
                    var refused = await client.GetAsync(url);
                    refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
                    (await ReadJsonAsync(refused)).GetProperty("error").GetString().Should().Be("Your files are already being loaded several times. Please try again in a moment.");
                    (await other.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK);
                }
            }
            (await client.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task AListing_WaitsForASlot_UpToTheWaitAndTheQueuesSize()
        {
            var app = Listing(permits: 1, queue: 1, waitSeconds: 60);
            var client = await NewUserAsync(app);
            var userId = await UserIdOfAsync(await CreateFolderAsync(client, "f"));
            var slots = app.Services.GetRequiredService<ListingSlots>();

            var held = await slots.EnterAsync(userId);
            var queued = client.GetAsync("/files");
            await Task.Delay(1500);
            queued.IsCompleted.Should().BeFalse("it waits for the slot");
            (await client.GetAsync("/files")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "the queue is full");
            held!.Dispose();
            (await queued).StatusCode.Should().Be(HttpStatusCode.OK);

            var brief = Listing(permits: 1, queue: 1, waitSeconds: 1);
            var again = Anonymous(brief);
            again.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;
            using (await brief.Services.GetRequiredService<ListingSlots>().EnterAsync(userId))
                (await again.GetAsync("/files")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "the wait ran out");
        }

        // Over a real socket: the response is far bigger than the buffers, so it is still being written
        // while the client doesn't read it
        [Fact]
        public async Task AListingSlot_IsHeldWhileTheResponseIsSent_AndFreedWhenTheClientGoesAway()
        {
            var client = await NewUserAsync();
            var folder = await CreateFolderAsync(client, "f");
            await ExecuteSqlAsync(@"
                INSERT INTO Files (FileName, IsDirectory, FilePath, GUID, UserId, Size, ParentId)
                SELECT n.Name, 0, N'/f/' + n.Name, CONVERT(NVARCHAR(36), NEWID()), f.UserId, 1, f.GUID
                FROM Files f
                CROSS APPLY (SELECT CONCAT(value, N'-', REPLICATE(N'x', 240)) AS Name FROM GENERATE_SERIES(1, 30000)) n
                WHERE f.GUID = @Id;", ("@Id", folder));
            var kestrel = WithHost(builder =>
            {
                builder.UseSetting("RateLimiting:listing:PermitLimit", "1");
                builder.UseSetting("RateLimiting:listing:QueueLimit", "0");
            }, Factory);
            // UseKestrel(0) binds the default port 5000 here, so two such tests at once collide
            kestrel.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0));
            using var real = kestrel.CreateClient();
            real.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;

            using (var unread = await real.GetAsync("/files", HttpCompletionOption.ResponseHeadersRead))
            {
                unread.StatusCode.Should().Be(HttpStatusCode.OK);
                (await real.GetAsync("/files")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            } // closed without reading: the client has gone

            var status = HttpStatusCode.TooManyRequests;
            for (var i = 0; i < 300 && status != HttpStatusCode.OK; i++)
            {
                await Task.Delay(100);
                using var next = await real.GetAsync("/files", HttpCompletionOption.ResponseHeadersRead);
                status = next.StatusCode;
            }
            status.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task Restores_RunOneAtATimePerAccount()
        {
            var client = await NewUserAsync();
            var id = await UploadFileAsync(client, "a.txt", "abc");
            var userId = await UserIdOfAsync(id);
            (await client.DeleteAsync($"/delete/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);

            using (Factory.Services.GetRequiredService<UserRestoreLimiter>().TryEnter(userId))
            {
                var refused = await client.PostAsJsonAsync("/trash/restore", new { ids = new[] { id } });
                refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
                (await ReadJsonAsync(refused)).GetProperty("error").GetString().Should().Contain("A restore is already running");
            }
            (await client.PostAsJsonAsync("/trash/restore", new { ids = new[] { id } })).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task RestoringSeveralItemsWithOneName_NumbersThem()
        {
            var client = await NewUserAsync();
            var binned = new List<string>();
            for (var i = 0; i < 4; i++)
            {
                var id = await UploadFileAsync(client, "a.txt", $"{i}");
                (await client.DeleteAsync($"/delete/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
                binned.Add(id);
            }

            (await client.PostAsJsonAsync("/trash/restore", new { ids = binned })).StatusCode.Should().Be(HttpStatusCode.OK);

            Paths(await ListFilesAsync(client)).Where(p => p.EndsWith(".txt"))
                .Should().BeEquivalentTo("/a.txt", "/a (1).txt", "/a (2).txt", "/a (3).txt");
        }

        [Fact]
        public async Task ASharedFoldersPage_IsListedAFewAtATime_AfterTheLinkIsChecked()
        {
            var app = WithSettings(("RateLimiting:share-listing:PermitLimit", "1"), ("RateLimiting:share-listing:QueueLimit", "0"),
                ("RateLimiting:share:PermitLimit", "1000"));
            var client = await NewUserAsync(app);
            var folder = await CreateFolderAsync(client, "shared");
            var file = await UploadFileAsync(client, "a.txt", "abc", folder);
            var token = await ShareTokenAsync(client, folder);
            var fileToken = await ShareTokenAsync(client, file);
            var locked = await client.PostAsJsonAsync("/shares", new { itemId = folder, password = "Secret1Pass" });
            var lockedToken = (await ReadJsonAsync(locked)).GetProperty("token").GetString()!;
            var slots = app.Services.GetRequiredService<ShareListingSlots>();
            var visitor = Anonymous(app);

            async Task<List<IDisposable>> FillAsync()
            {
                var held = new List<IDisposable>();
                var reader = await TestDatabase.ScalarAsync(Factory,
                    "SELECT STRING_AGG(CONVERT(NVARCHAR(36), Id), ',') FROM Shares WHERE ItemId = @Id", ("@Id", folder));
                foreach (var shareId in reader!.ToString()!.ToLowerInvariant().Split(','))
                    held.Add((await slots.EnterAsync(shareId))!);
                return held;
            }

            var taken = await FillAsync();
            (await visitor.GetAsync($"/s/{token}")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            (await visitor.PostAsJsonAsync($"/s/{lockedToken}", new { password = "Secret1Pass" }))
                .StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            // What isn't a listing doesn't wait, and the checks come first
            (await visitor.GetAsync($"/s/{lockedToken}")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await visitor.PostAsJsonAsync($"/s/{lockedToken}", new { password = "Wr0ngPassword" }))
                .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await visitor.GetAsync($"/s/{fileToken}")).StatusCode.Should().Be(HttpStatusCode.OK);
            await ExecuteSqlAsync("UPDATE Shares SET ExpiresAt = DATEADD(HOUR, -1, SYSUTCDATETIME()) WHERE ItemId = @Id", ("@Id", folder));
            (await visitor.GetAsync($"/s/{token}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            await ExecuteSqlAsync("UPDATE Shares SET ExpiresAt = NULL WHERE ItemId = @Id", ("@Id", folder));

            taken.ForEach(slot => slot.Dispose());
            (await visitor.GetAsync($"/s/{token}")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    public class ShareVisitorTests(WebApplicationFactory<Program> factory) : HardeningTestBase(factory)
    {
        [Fact]
        public async Task OneVisitorsSecondListing_Waits_WithoutTakingTheLinksSlots()
        {
            const string first = "198.51.100.7", second = "203.0.113.9";
            var app = WithHost(builder =>
            {
                builder.UseSetting("RateLimiting:share-listing:PermitLimit", "1");
                builder.UseSetting("RateLimiting:share-listing:QueueLimit", "0");
                builder.UseSetting("RateLimiting:share:PermitLimit", "1000");
                builder.UseSetting("RateLimiting:auth:PermitLimit", "1000");
                builder.ConfigureTestServices(s => s.AddSingleton<IStartupFilter, TestClientIpFilter>());
            }, Factory);
            var client = await NewUserAsync(app);
            var folder = await CreateFolderAsync(client, "shared");
            var token = await ShareTokenAsync(client, folder);
            var link = (await TestDatabase.ScalarAsync(Factory, "SELECT Id FROM Shares WHERE ItemId = @Id", ("@Id", folder)))!
                .ToString()!.ToLowerInvariant();
            var visitor = Anonymous(app);
            var turns = app.Services.GetRequiredService<ShareVisitorSlots>();

            var held = await turns.EnterAsync($"{link}|{first}");
            var waiting = FromAsync(visitor, HttpMethod.Get, $"/s/{token}", first);
            await Task.Delay(1000);
            waiting.IsCompleted.Should().BeFalse();
            // The link's only slot is still free for someone else, and given back once the folder is listed
            (await FromAsync(visitor, HttpMethod.Get, $"/s/{token}", second)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await FromAsync(visitor, HttpMethod.Get, $"/s/{token}", second)).StatusCode.Should().Be(HttpStatusCode.OK);
            held!.Dispose();
            (await waiting).StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    public class OwnOriginTests(WebApplicationFactory<Program> factory) : HardeningTestBase(factory)
    {
        private static DefaultHttpContext Request(string? origin, string host, params (string name, string value)[] headers)
        {
            var context = new DefaultHttpContext();
            context.Request.Scheme = "http";
            context.Request.Host = new HostString(host);
            if (origin != null)
                context.Request.Headers.Origin = origin;
            foreach (var (name, value) in headers)
                context.Request.Headers[name] = value;
            return context;
        }

        [Theory]
        // Not a browser; a listed origin, however its entry is written
        [InlineData(null, "api.example.com", true)]
        [InlineData("https://files.example.com", "api.example.com", true)]
        [InlineData("https://FILES.example.com:443", "api.example.com", true)]
        [InlineData("http://files.example.com", "api.example.com", false)]
        [InlineData("https://files.example.com.evil.test", "api.example.com", false)]
        [InlineData("https://evil.test", "api.example.com", false)]
        [InlineData("null", "api.example.com", false)]
        // The API's own address, behind a TLS proxy too
        [InlineData("http://192.168.1.5:3000", "192.168.1.5:3000", true)]
        [InlineData("https://api.example.com", "api.example.com", true)]
        [InlineData("http://192.168.1.5:9999", "192.168.1.5:3000", false)]
        // A proxy that drops the port from Host (nginx $host)
        [InlineData("http://192.168.1.5:8080", "192.168.1.5", true)]
        [InlineData("http://192.168.1.6:8080", "192.168.1.5", false)]
        public void AnOrigin_IsAllowed_WhenListedOrTheRequestsOwn(string? origin, string host, bool allowed) =>
            OwnOriginOnly.IsAllowed(Request(origin, host).Request, ["https://files.example.com/"]).Should().Be(allowed);

        [Theory]
        [InlineData("https://xn--bcher-kva.example", "api:8080", true)]
        [InlineData("https://bücher.example", "api:8080", true)]
        [InlineData("http://xn--mnchen-3ya.example:3000", "xn--mnchen-3ya.example:3000", true)]
        [InlineData("https://xn--bcher-kva.evil.test", "api:8080", false)]
        public void ANonAsciiName_MatchesItsPunycodeForm(string origin, string host, bool allowed) =>
            OwnOriginOnly.IsAllowed(Request(origin, host).Request, ["https://bücher.example"]).Should().Be(allowed);

        // .NET throws on these names when asked for their punycode form
        [Theory]
        [InlineData("https://\u200d.test", "api:8080", null)]
        [InlineData("https://evil.test", "xn--a", null)]
        [InlineData("https://evil.test", "api:8080", "\u200d.test")]
        public void AnInvalidName_IsRefused(string origin, string host, string? forwarded)
        {
            var request = Request(origin, "api").Request;
            request.Headers.Host = host;
            if (forwarded != null)
                request.Headers["X-Forwarded-Host"] = forwarded;
            OwnOriginOnly.IsAllowed(request, ["https://files.example.com"]).Should().BeFalse();
        }

        [Fact]
        public async Task ARefusal_IsLogged_SafelyAndNotEveryTime()
        {
            var logs = new CapturingLoggerProvider();
            var app = WithHost(builder => builder.ConfigureTestServices(s => s.AddSingleton<ILoggerProvider>(logs)), Factory);
            var client = Anonymous(app);
            for (var i = 0; i < 3; i++)
            {
                var request = new HttpRequestMessage(HttpMethod.Post, "/user/logout");
                request.Headers.TryAddWithoutValidation("Origin", $"https://evil.test/ user=admin\t{new string('a', 500)}");
                (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            }

            var line = logs.Messages.Should().ContainSingle(m => m.Message.StartsWith("Refused /user/logout")).Which;
            line.Message.Should().Contain("https://evil.test/?user?admin?").And.NotContain("user=admin")
                .And.NotContain(new string('a', 120));
        }

        [Fact]
        public void AProxyOrTheBrowser_CanVouchForTheOrigin_AndNoListRefusesNothing()
        {
            string[] listed = ["http://localhost:5173"];
            OwnOriginOnly.IsAllowed(Request("http://nas:8080", "api:8080", ("X-Forwarded-Host", "nas:8080")).Request, listed).Should().BeTrue();
            OwnOriginOnly.IsAllowed(Request("https://nas", "api:8080", ("Sec-Fetch-Site", "same-origin")).Request, listed).Should().BeTrue();
            OwnOriginOnly.IsAllowed(Request("https://evil.test", "api:8080", ("Sec-Fetch-Site", "same-site")).Request, listed).Should().BeFalse();
            OwnOriginOnly.IsAllowed(Request("https://evil.test", "api:8080").Request, []).Should().BeTrue();
            OwnOriginOnly.IsAllowed(Request("https://evil.test", "api:8080").Request, null).Should().BeTrue();
        }

        [Theory]
        [InlineData("/user/refresh")]
        [InlineData("/user/logout")]
        public async Task RefreshAndLogout_RefuseAnotherSite_AndChangeNothing(string url)
        {
            var email = NewEmail();
            await NewUserAsync(email: email);
            var browser = Factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var login = await browser.PostAsJsonAsync("/user/login", new { email, password = Password });
            var cookie = login.Headers.GetValues("Set-Cookie").First().Split(';')[0];
            Task<HttpResponseMessage> PostAsync(string to, string? origin)
            {
                var request = new HttpRequestMessage(HttpMethod.Post, to);
                request.Headers.Add("Cookie", cookie);
                if (origin != null)
                    request.Headers.Add("Origin", origin);
                return browser.SendAsync(request);
            }

            var refused = await PostAsync(url, "https://evil.test");

            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            refused.Headers.Contains("Set-Cookie").Should().BeFalse();
            (await PostAsync("/user/refresh", "http://localhost:5173")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Theory]
        [InlineData(false, "ask an administrator")]
        [InlineData(true, "Forgot password")]
        public async Task UsedUpConfirmations_SayHowToGetBackIn_ByWhatIsSetUp(bool mail, string advice)
        {
            var app = WithHost(builder =>
            {
                builder.UseSetting("RateLimiting:confirm-failures:PermitLimit", "1");
                builder.UseSetting("RateLimiting:auth:PermitLimit", "1000");
                builder.ConfigureTestServices(s => s.AddSingleton<IEmailSender>(sp => mail
                    ? new CapturingEmailSender()
                    : new LogEmailSender(sp.GetRequiredService<ILogger<LogEmailSender>>())));
            }, Factory);
            var client = await NewUserAsync(app);
            var body = new { currentPassword = "Wr0ngPassword", newPassword = "Another1Pass" };

            await client.PostAsJsonAsync("/user/password", body);
            var refused = await client.PostAsJsonAsync("/user/password", body);

            refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            (await ReadJsonAsync(refused)).GetProperty("error").GetString().Should().Contain(advice);
        }

        [Theory]
        [InlineData("0")]
        [InlineData("-1")]
        [InlineData("abc")]
        [InlineData("1.5")]
        [InlineData("99999999")]
        public void ABadTrashRetention_StopsTheApiStarting(string value)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Storage:TrashRetentionDays"] = value }).Build();

            var check = () => TrashService.RetentionDays(config);

            check.Should().Throw<InvalidOperationException>().WithMessage("*Storage:TrashRetentionDays*");
        }

        [Theory]
        [InlineData(null, 30)]
        [InlineData("", 30)]
        [InlineData("7", 7)]
        public void TrashRetention_DefaultsWhenUnset(string? value, int days) =>
            TrashService.RetentionDays(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Storage:TrashRetentionDays"] = value }).Build()).Should().Be(days);
    }

    public class PathCheckTests
    {
        private static async Task<(int exit, string output)> RunAsync(string connectionString, params string[] args)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = connectionString }).Build();
            var output = new StringWriter();
            var exit = await PathCheckCommand.RunAsync(args, config, output);
            return (exit, output.ToString());
        }

        private static async Task<object?> SqlAsync(FreshDatabase db, string sql)
        {
            await using var connection = new SqlConnection(db.ConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand(sql, connection);
            return await command.ExecuteScalarAsync();
        }

        // GUID is used as the label of each row; "secret" names must never be printed
        private const string Seed = @"
            DECLARE @User UNIQUEIDENTIFIER = NEWID();
            INSERT INTO Users (Id, FirstName, LastName, Email, PasswordHash) VALUES (@User, 'a', 'b', 'paths@example.test', 'x');
            INSERT INTO Files (GUID, ParentId, FileName, FilePath, IsDirectory, Size, UserId, DeletedAt, TrashRootId)
            SELECT v.G, v.P, v.N, v.Path, 1, 0, @User, CASE WHEN v.Bin IS NULL THEN NULL ELSE SYSUTCDATETIME() END, v.Bin
            FROM (VALUES
                ('top',      NULL,      N'secret-top',   N'/secret-top',                   NULL),
                ('stale',    'top',     N'secret-stale', N'/old/secret-stale',             NULL),
                ('under',    'stale',   N'file',         N'/old/secret-stale/file',        NULL),
                ('case',     'top',     N'Case',         N'/secret-top/case',              NULL),
                ('null',     'top',     N'none',         NULL,                             NULL),
                ('fine',     'top',     N'fine',         N'/secret-top/fine',              NULL),
                ('root',     NULL,      N'wrongroot',    N'/somewhere/else',               NULL),
                ('binned',   'top',     N'binned',       N'/secret-top/binned',            'binned'),
                ('binwrong', 'binned',  N'inside',       N'/gone/inside',                  'binned'),
                ('detached', NULL,      N'kept',         N'/deleted-folder/kept',          'detached'),
                ('deeper',   'detached',N'child',        N'/deleted-folder/kept/child',    'detached'),
                ('emptybin', NULL,      N'nopath',       NULL,                             'emptybin'),
                ('orphan',   'missing', N'orphan',       N'/x/orphan',                     NULL),
                ('lost',     'missing', N'lost',         NULL,                             NULL),
                ('loopa',    'loopb',   N'a',            N'/a',                            NULL),
                ('loopb',    'loopa',   N'b',            N'/b',                            NULL)
            ) v(G, P, N, Path, Bin);";

        private static Task<object?> PathsAsync(FreshDatabase db) =>
            SqlAsync(db, "SELECT STRING_AGG(CONCAT(GUID, '=', ISNULL(FilePath, 'NULL')), ';') WITHIN GROUP (ORDER BY GUID) FROM Files");

        [Fact]
        public async Task CheckPaths_Counts_ThenRepairsOnlyTheWrongRows()
        {
            await using var db = await FreshDatabase.CreateAsync();
            await SqlAsync(db, Seed);
            var before = await PathsAsync(db);
            var stamps = await SqlAsync(db, "SELECT CHECKSUM_AGG(CHECKSUM(GUID, FileName, ParentId, UpdatedAt, DeletedAt, TrashRootId)) FROM Files");

            var (checkExit, check) = await RunAsync(db.AppConnectionString);

            checkExit.Should().Be(0, check);
            check.Should().Contain("Items checked: 16").And.Contain("Wrong or missing paths: 7 (5 in folders, 2 in the recycle bin)")
                .And.Contain("never changed): 4").And.Contain("Nothing was changed").And.NotContain("secret");
            (await PathsAsync(db)).Should().Be(before);

            var (repairExit, repair) = await RunAsync(db.AppConnectionString, "--repair");

            repairExit.Should().Be(0, repair);
            repair.Should().Contain("Repaired: 7").And.NotContain("secret");
            (await PathsAsync(db)).Should().Be(string.Join(';',
                "binned=/secret-top/binned", "binwrong=/secret-top/binned/inside", "case=/secret-top/Case",
                "deeper=/deleted-folder/kept/child", "detached=/deleted-folder/kept", "emptybin=/nopath",
                "fine=/secret-top/fine", "loopa=/a", "loopb=/b", "lost=NULL", "null=/secret-top/none", "orphan=/x/orphan",
                "root=/wrongroot", "stale=/secret-top/secret-stale", "top=/secret-top",
                "under=/secret-top/secret-stale/file"));
            (await SqlAsync(db, "SELECT CHECKSUM_AGG(CHECKSUM(GUID, FileName, ParentId, UpdatedAt, DeletedAt, TrashRootId)) FROM Files"))
                .Should().Be(stamps);
            (await RunAsync(db.AppConnectionString)).output.Should().Contain("Wrong or missing paths: 0").And.Contain("Nothing to repair.");
        }

        [Fact]
        public async Task CheckPaths_RefusesAnUnknownArgument_WithoutRepeatingIt()
        {
            var (exit, output) = await RunAsync("unused", "--secret-value");

            exit.Should().Be(2);
            output.Should().Contain(PathCheckCommand.Usage).And.NotContain("secret-value");
        }
    }
}
