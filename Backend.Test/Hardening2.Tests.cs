using Backend.Models;
using Backend.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SkiaSharp;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Backend.Test
{
    // Lets a test say which address a request comes from (TestServer has none): header X-Test-Ip
    public sealed class TestClientIpFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, proceed) =>
            {
                if (IPAddress.TryParse(context.Request.Headers["X-Test-Ip"].FirstOrDefault(), out var ip))
                    context.Connection.RemoteIpAddress = ip;
                return proceed();
            });
            next(app);
        };
    }

    public abstract class HardeningTestBase : IntegrationTestBase
    {
        protected HardeningTestBase(WebApplicationFactory<Program> factory, params (string key, string value)[] settings)
            : base(factory, [("RateLimiting:email:PermitLimit", "1000"), ("RateLimiting:two-factor:PermitLimit", "1000"),
                ("RateLimiting:share-download:PermitLimit", "1000"), .. settings])
        {
        }

        protected async Task<HttpResponseMessage> ZipAsync(HttpClient client, params string[] ids) =>
            await client.PostAsJsonAsync("/download/zip", new { ids });

        protected static async Task<ZipArchive> OpenZipAsync(HttpResponseMessage response) =>
            new(new MemoryStream(await response.Content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);

        protected static string ReadEntry(ZipArchive zip, string name)
        {
            using var reader = new StreamReader(zip.GetEntry(name)!.Open());
            return reader.ReadToEnd();
        }

        protected static async Task<string> ShareTokenAsync(HttpClient client, string itemId)
        {
            var share = await client.PostAsJsonAsync("/shares", new { itemId });
            share.StatusCode.Should().Be(HttpStatusCode.OK, await share.Content.ReadAsStringAsync());
            return (await ReadJsonAsync(share)).GetProperty("token").GetString()!;
        }

        protected static Task<HttpResponseMessage> FromAsync(HttpClient client, HttpMethod method, string url, string ip, object? body = null)
        {
            var request = new HttpRequestMessage(method, url) { Content = body == null ? null : JsonContent.Create(body) };
            request.Headers.Add("X-Test-Ip", ip);
            return client.SendAsync(request);
        }
    }

    public class ZipStreamingTests(WebApplicationFactory<Program> factory) : HardeningTestBase(factory)
    {
        [Fact]
        public async Task Zip_IsStreamed_AndOpens_WithFolders()
        {
            var client = await NewUserAsync();
            var folder = await CreateFolderAsync(client, "album");
            var sub = await CreateFolderAsync(client, "sub", folder);
            await CreateFolderAsync(client, "empty", folder);
            await UploadFileAsync(client, "a.txt", new string('a', 200_000), folder);
            await UploadFileAsync(client, "b.txt", "bee", sub);

            // Headers only, so the client doesn't work out a length itself
            var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/download/zip")
                { Content = JsonContent.Create(new { ids = new[] { folder } }) }, HttpCompletionOption.ResponseHeadersRead);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
            response.Content.Headers.ContentDisposition!.FileName.Should().Contain("album.zip");
            response.Headers.GetValues("X-Content-Type-Options").Should().Contain("nosniff");
            // Sent as it is made, so its size isn't known up front
            response.Content.Headers.ContentLength.Should().BeNull();
            using var zip = await OpenZipAsync(response);
            zip.Entries.Select(e => e.FullName).Should().BeEquivalentTo(
                ["album/", "album/sub/", "album/empty/", "album/a.txt", "album/sub/b.txt"]);
            ReadEntry(zip, "album/a.txt").Should().Be(new string('a', 200_000));
            ReadEntry(zip, "album/sub/b.txt").Should().Be("bee");
        }

        [Fact]
        public async Task Zip_NamesThatCouldEscape_AreMadeSafe_AndStayUnique()
        {
            var client = await NewUserAsync();
            var folder = await CreateFolderAsync(client, "docs");
            var names = new[] { @"..\..\evil.txt", "..", "a?b.txt", "a*b.txt", "c:d\u0001.txt" };
            foreach (var (name, i) in names.Select((n, i) => (n, i)))
            {
                var id = await UploadFileAsync(client, $"f{i}.txt", name, folder);
                await ExecuteSqlAsync("UPDATE Files SET FileName = @Name WHERE GUID = @Id", ("@Name", name), ("@Id", id));
            }

            using var zip = await OpenZipAsync(await ZipAsync(client, folder));

            var entries = zip.Entries.Select(e => e.FullName).Where(n => n != "docs/").ToList();
            entries.Should().BeEquivalentTo(
                ["docs/.._.._evil.txt", "docs/_", "docs/a_b.txt", "docs/a_b (1).txt", "docs/c_d_.txt"]);
        }

        [Fact]
        public async Task Zip_DamagedStoredFile_AbortsTheDownload_OnARealServer()
        {
            var client = await NewUserAsync();
            var id = await UploadFileAsync(client, "big.bin", new string('x', 500_000));
            // Damage the last encrypted chunk: found only after most of the zip has gone out
            var path = StoredFilePath(id);
            var bytes = await File.ReadAllBytesAsync(path);
            bytes[^1] ^= 0xFF;
            await File.WriteAllBytesAsync(path, bytes);

            var kestrel = WithHost(_ => { }, Factory);
            // UseKestrel(0) binds the default port 5000 here, so two such tests at once collide
            kestrel.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0));
            using var real = kestrel.CreateClient();
            real.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;

            var download = async () =>
            {
                var response = await real.PostAsJsonAsync("/download/zip", new { ids = new[] { id } });
                response.StatusCode.Should().Be(HttpStatusCode.OK, "the failure comes after the status");
                await response.Content.ReadAsByteArrayAsync();
            };

            await download.Should().ThrowAsync<HttpRequestException>();
        }

        [Fact]
        public async Task Zip_MissingStoredFile_IsAnErrorBeforeAnythingIsSent()
        {
            var client = await NewUserAsync();
            var id = await UploadFileAsync(client, "gone.txt", "x");
            File.Delete(StoredFilePath(id));

            var response = await ZipAsync(client, id);

            response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            (await response.Content.ReadAsStringAsync()).Should().Contain("Error creating zip");
        }

        [Fact]
        public async Task SignedInZips_AreLimitedPerAccount()
        {
            var logs = new CapturingLoggerProvider();
            var one = WithHost(builder =>
            {
                builder.UseSetting("RateLimiting:user-zip:PermitLimit", "1");
                builder.UseSetting("RateLimiting:auth:PermitLimit", "1000");
                builder.ConfigureTestServices(s => s.AddSingleton<ILoggerProvider>(logs));
            }, Factory);
            var client = await NewUserAsync(one);
            var other = await NewUserAsync(one);
            var id = await UploadFileAsync(client, "a.txt", "hello");
            var otherId = await UploadFileAsync(other, "a.txt", "hello");
            var userId = (await TestDatabase.ScalarAsync(Factory, "SELECT UserId FROM Files WHERE GUID = @Id", ("@Id", id)))!
                .ToString()!.ToLowerInvariant();

            using (one.Services.GetRequiredService<UserZipLimiter>().TryEnter(userId))
            {
                var refused = await ZipAsync(client, id);
                refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
                (await ReadJsonAsync(refused)).GetProperty("error").GetString().Should().Contain("zip downloads running");
                (await ZipAsync(other, otherId)).StatusCode.Should().Be(HttpStatusCode.OK);
                logs.Messages.Should().ContainSingle(m => m.Message.StartsWith("FV_SECURITY event=rate_limited user=core_"));
            }
            (await ZipAsync(client, id)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await ZipAsync(client, id)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnAbortedZipDownload_GivesItsSlotBack(bool shared)
        {
            var client = await NewUserAsync();
            var folder = await CreateFolderAsync(client, "big");
            // Random, so it stays far bigger than what the sockets can buffer once zipped
            await UploadFileAsync(client, "big.txt", Convert.ToBase64String(RandomNumberGenerator.GetBytes(15_000_000)), folder);
            var token = shared ? await ShareTokenAsync(client, folder) : null;

            var kestrel = WithHost(builder =>
            {
                builder.UseSetting("RateLimiting:share-zip:PermitLimit", "1");
                builder.UseSetting("RateLimiting:user-zip:PermitLimit", "1");
                builder.UseSetting("RateLimiting:auth:PermitLimit", "1000");
                builder.UseSetting("RateLimiting:share-download:PermitLimit", "1000");
            }, Factory);
            // UseKestrel(0) binds the default port 5000 here, so two such tests at once collide
            kestrel.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0));
            using var real = kestrel.CreateClient();
            if (!shared)
                real.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;

            Task<HttpResponseMessage> StartAsync() => real.SendAsync(shared
                ? new HttpRequestMessage(HttpMethod.Post, $"/s/{token}/download")
                : new HttpRequestMessage(HttpMethod.Post, "/download/zip") { Content = JsonContent.Create(new { ids = new[] { folder } }) },
                HttpCompletionOption.ResponseHeadersRead);

            var first = await StartAsync();
            first.StatusCode.Should().Be(HttpStatusCode.OK);
            using (var second = await StartAsync())
                second.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

            first.Dispose(); // the client gives up part way

            var status = HttpStatusCode.TooManyRequests;
            for (var i = 0; i < 100 && status != HttpStatusCode.OK; i++)
            {
                await Task.Delay(100);
                using var next = await StartAsync();
                status = next.StatusCode;
            }
            status.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task Zip_OfAFolderAndSomethingInsideIt_HoldsEachItemOnce()
        {
            var client = await NewUserAsync();
            var folder = await CreateFolderAsync(client, "outer");
            var inner = await CreateFolderAsync(client, "inner", folder);
            var file = await UploadFileAsync(client, "a.txt", "hello", inner);

            using var zip = await OpenZipAsync(await ZipAsync(client, file, folder, inner));

            zip.Entries.Select(e => e.FullName).Should().BeEquivalentTo(["outer/", "outer/inner/", "outer/inner/a.txt"]);
        }

        // The same id written differently
        private static string[] Spellings(string id) =>
            [id, id.ToUpperInvariant(), $"{{{id}}}", $" {id} ", Guid.Parse(id).ToString("N"), $"({id.ToUpperInvariant()})"];

        [Fact]
        public async Task ManySpellingsOfOneId_AreOneItem_InZipAndCopy()
        {
            var client = await NewUserAsync();
            var folder = await CreateFolderAsync(client, "once");
            await UploadFileAsync(client, "a.txt", "hello", folder);
            var target = await CreateFolderAsync(client, "target");

            using var zip = await OpenZipAsync(await ZipAsync(client, Spellings(folder)));
            zip.Entries.Select(e => e.FullName).Should().BeEquivalentTo(["once/", "once/a.txt"]);

            var copy = await client.PostAsJsonAsync("/copy", new { sourceIds = Spellings(folder), destinationId = target });

            copy.StatusCode.Should().Be(HttpStatusCode.OK);
            (await copy.Content.ReadAsStringAsync()).Should().Contain("Copied 1 item(s)");
            (await ListFilesAsync(client)).Select(f => f.GetProperty("path").GetString()!).Where(p => p.StartsWith("/target/"))
                .Should().BeEquivalentTo(["/target/once", "/target/once/a.txt"]);
        }

        [Fact]
        public async Task Copy_OfAFolderAndSomethingInsideIt_CopiesBoth()
        {
            var client = await NewUserAsync();
            var folder = await CreateFolderAsync(client, "outer");
            var file = await UploadFileAsync(client, "a.txt", "hello", folder);
            var target = await CreateFolderAsync(client, "target");

            var copy = await client.PostAsJsonAsync("/copy", new { sourceIds = new[] { folder, file }, destinationId = target });

            copy.StatusCode.Should().Be(HttpStatusCode.OK);
            (await ListFilesAsync(client)).Select(f => f.GetProperty("path").GetString()).Should()
                .Contain(["/target/outer/a.txt", "/target/a.txt"]);
        }

        [Fact]
        public async Task BulkRequests_NamingTooManyItems_AreRefused()
        {
            var app = WithSettings(("Limits:MaxIdsPerRequest", "2"));
            var client = await NewUserAsync(app);
            var id = await UploadFileAsync(client, "a.txt", "hello");
            var ids = new[] { id, id, id };

            var responses = new[]
            {
                await ZipAsync(client, ids),
                await client.PostAsJsonAsync("/copy", new { sourceIds = ids }),
                await client.PutAsJsonAsync("/move", new { sourceIds = ids }),
                await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/delete") { Content = JsonContent.Create(new { ids }) }),
                await client.PostAsJsonAsync("/trash/restore", new { ids }),
            };

            foreach (var response in responses)
            {
                response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await response.Content.ReadAsStringAsync()).Should().Contain("Too many items selected (the most is 2 at once)");
            }
            (await ZipAsync(client, id, id)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task ZipAndCopy_OfTooManyFilesAndFolders_AreRefused()
        {
            var app = WithSettings(("Limits:MaxItemsPerRequest", "3"));
            var client = await NewUserAsync(app);
            var folder = await CreateFolderAsync(client, "outer"); // 4 items
            var inner = await CreateFolderAsync(client, "inner", folder); // 3 items
            var file = await UploadFileAsync(client, "a.txt", "hello", inner);
            await UploadFileAsync(client, "b.txt", "bee", inner);
            var loose = await UploadFileAsync(client, "c.txt", "sea");
            var target = await CreateFolderAsync(client, "target");
            Task<HttpResponseMessage> CopyAsync(params string[] ids) =>
                client.PostAsJsonAsync("/copy", new { sourceIds = ids, destinationId = target });

            foreach (var response in new[] { await ZipAsync(client, folder), await ZipAsync(client, inner, loose),
                         await CopyAsync(folder), await CopyAsync(inner, file) })
            {
                response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await response.Content.ReadAsStringAsync()).Should().Contain("the most is 3 files and folders");
            }
            // At the limit; a nested selection counts once in a zip, whichever is named first
            (await ZipAsync(client, inner)).StatusCode.Should().Be(HttpStatusCode.OK);
            using (var zip = await OpenZipAsync(await ZipAsync(client, file, inner)))
                zip.Entries.Select(e => e.FullName).Should().BeEquivalentTo(["inner/", "inner/a.txt", "inner/b.txt"]);
            (await CopyAsync(inner)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Theory]
        [InlineData("Limits:MaxIdsPerRequest")]
        [InlineData("Limits:MaxItemsPerRequest")]
        public void ARequestLimitOfZero_StopsTheApiStarting(string key)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = "0" }).Build();

            var check = () => RequestLimits.Validate(config);

            check.Should().Throw<InvalidOperationException>().WithMessage($"*{key}*");
        }

        [Fact]
        public async Task SharedFolderZip_IsLimitedPerAddress_AndSlotsAreGivenBack()
        {
            var client = await NewUserAsync();
            var folder = await CreateFolderAsync(client, "shared");
            await UploadFileAsync(client, "a.txt", "hello", folder);
            var token = await ShareTokenAsync(client, folder);
            var one = WithSettings(("RateLimiting:auth:PermitLimit", "1000"), ("RateLimiting:share-zip:PermitLimit", "1"));
            var visitor = Anonymous(one);

            for (var i = 0; i < 3; i++) // each finished download frees its slot
            {
                var response = await visitor.PostAsync($"/s/{token}/download", null);
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                using var zip = await OpenZipAsync(response);
                ReadEntry(zip, "shared/a.txt").Should().Be("hello");
            }

            var limiter = one.Services.GetRequiredService<ShareZipLimiter>();
            using (limiter.TryEnter(ClientIpKey.Unknown))
                (await visitor.PostAsync($"/s/{token}/download", null)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            (await visitor.PostAsync($"/s/{token}/download", null)).StatusCode.Should().Be(HttpStatusCode.OK);

            Convert.ToInt32(await TestDatabase.ScalarAsync(Factory,
                "SELECT DownloadCount FROM Shares WHERE ItemId = @Id", ("@Id", folder))).Should().Be(4);
        }
    }

    public class ItemLimitTests(WebApplicationFactory<Program> factory) : HardeningTestBase(factory)
    {
        private const string Full = "Item limit reached: you can keep at most";

        // A new account has the four starter folders
        private WebApplicationFactory<Program> Limited(int max) => WithSettings(("Limits:MaxItemsPerAccount", $"{max}"));

        private static async Task ShouldBeFullAsync(HttpResponseMessage response)
        {
            response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge, await response.Content.ReadAsStringAsync());
            (await response.Content.ReadAsStringAsync()).Should().Contain(Full);
        }

        private static Task<HttpResponseMessage> FolderAsync(HttpClient client, string name) =>
            client.PostAsJsonAsync("/folder", new { name });

        private static Task<HttpResponseMessage> StartAsync(HttpClient client, string name) =>
            client.PostAsJsonAsync("/uploads", new { name, size = 3 });

        [Fact]
        public async Task StarterFolders_AreCreated_EvenPastTheLimit()
        {
            var client = await NewUserAsync(Limited(2));

            (await ListFilesAsync(client)).Should().HaveCount(4);
            await ShouldBeFullAsync(await FolderAsync(client, "more"));
        }

        [Fact]
        public async Task FoldersUploadsAndCopies_StopAtTheLimit_CountingTheRecycleBin()
        {
            var client = await NewUserAsync(Limited(6));
            var file = await UploadFileAsync(client, "a.txt", "abc"); // 5
            var folder = await CreateFolderAsync(client, "f"); // 6

            await ShouldBeFullAsync(await FolderAsync(client, "g"));
            await ShouldBeFullAsync(await UploadAsync(client, "b.txt", "abc"));
            await ShouldBeFullAsync(await StartAsync(client, "c.txt"));
            await ShouldBeFullAsync(await client.PostAsJsonAsync("/copy", new { sourceIds = new[] { file }, destinationId = folder }));

            // In the bin it still counts
            (await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/delete") { Content = JsonContent.Create(new { ids = new[] { file } }) }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            await ShouldBeFullAsync(await FolderAsync(client, "g"));
            (await client.DeleteAsync("/trash")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await FolderAsync(client, "g")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task Copy_CountsEveryCopy_BeforeMakingAny()
        {
            var client = await NewUserAsync(Limited(8));
            var folder = await CreateFolderAsync(client, "pair"); // 5
            await UploadFileAsync(client, "a.txt", "abc", folder); // 6
            var file = await UploadFileAsync(client, "b.txt", "abc"); // 7

            await ShouldBeFullAsync(await client.PostAsJsonAsync("/copy", new { sourceIds = new[] { folder } }));
            (await ListFilesAsync(client)).Should().HaveCount(7);
            (await client.PostAsJsonAsync("/copy", new { sourceIds = new[] { file } })).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task ChunkedUploads_CountPendingOnes_AndAreCheckedAgainAtCompletion()
        {
            var client = await NewUserAsync(Limited(6));
            var started = await StartAsync(client, "a.bin");
            started.StatusCode.Should().Be(HttpStatusCode.OK);
            var uploadId = (await ReadJsonAsync(started)).GetProperty("uploadId").GetString()!;
            (await StartAsync(client, "b.bin")).StatusCode.Should().Be(HttpStatusCode.OK);
            await ShouldBeFullAsync(await StartAsync(client, "c.bin")); // two are already on the way

            (await client.PutAsync($"/uploads/{uploadId}/chunks/0", new ByteArrayContent("abc"u8.ToArray())))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            await CreateFolderAsync(client, "x");
            var last = await CreateFolderAsync(client, "y");
            await ShouldBeFullAsync(await client.PostAsync($"/uploads/{uploadId}/complete", null));

            (await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/delete") { Content = JsonContent.Create(new { ids = new[] { last } }) }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.DeleteAsync("/trash")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.PostAsync($"/uploads/{uploadId}/complete", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task Move_IntoItselfOrBelow_IsRefused_HoweverDeep()
        {
            var client = await NewUserAsync();
            var top = await CreateFolderAsync(client, "top");
            var deepest = top;
            for (var i = 0; i < 20; i++)
                deepest = await CreateFolderAsync(client, $"d{i}", deepest);
            var other = await CreateFolderAsync(client, "other");

            foreach (var destination in new[] { top, deepest })
            {
                var refused = await client.PutAsJsonAsync("/move", new { sourceIds = new[] { top }, destinationId = destination });
                refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await refused.Content.ReadAsStringAsync()).Should().Contain("into itself");
            }
            (await client.PutAsJsonAsync("/move", new { sourceIds = new[] { other }, destinationId = deepest }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task SharedFolderPage_ListsTheFirstEntriesInOrder_AndTotalsEverything()
        {
            var client = await NewUserAsync();
            var folder = await CreateFolderAsync(client, "shared");
            var sub = await CreateFolderAsync(client, "b", folder);
            foreach (var name in new[] { "_under", "Zed", "alpha", "a.b", "\u00e9clair", "a b" })
                await UploadFileAsync(client, "x.txt", "12345", await CreateFolderAsync(client, name, sub));
            await UploadFileAsync(client, "B.txt", "123", folder);
            var token = await ShareTokenAsync(client, folder);

            async Task<(long size, List<string> paths)> PageAsync()
            {
                var page = await ReadJsonAsync(await Anonymous().GetAsync($"/s/{token}"));
                return (page.GetProperty("size").GetInt64(),
                    page.GetProperty("files").EnumerateArray().Select(e => e.GetProperty("path").GetString()!).ToList());
            }

            var (size, paths) = await PageAsync();
            size.Should().Be(33);
            paths.Should().HaveCount(14).And.Equal(paths.Order(StringComparer.OrdinalIgnoreCase));

            // Far more than the page lists, added straight to the database
            await ExecuteSqlAsync(@"
                INSERT INTO Files (FileName, IsDirectory, FilePath, GUID, UserId, Size, ParentId)
                SELECT CONCAT('n', 1000 + n.value), 0, CONCAT(f.FilePath, '/n', 1000 + n.value), CONVERT(NVARCHAR(100), NEWID()), f.UserId, 2, f.GUID
                FROM Files f CROSS JOIN GENERATE_SERIES(1, 1005) n WHERE f.GUID = @Id", ("@Id", folder));

            var (bigSize, first) = await PageAsync();
            bigSize.Should().Be(33 + 2 * 1005);
            first.Should().HaveCount(ShareService.MaxListedEntries).And.Equal(first.Order(StringComparer.OrdinalIgnoreCase));
            first.Should().Contain(paths.Where(p => string.Compare(p, "n", StringComparison.OrdinalIgnoreCase) < 0));
        }

        [Theory]
        [InlineData("Limits:MaxItemsPerAccount")]
        public void AnItemLimitOfZero_StopsTheApiStarting(string key)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = "0" }).Build();

            var check = () => RequestLimits.Validate(config);

            check.Should().Throw<InvalidOperationException>().WithMessage($"*{key}*");
        }
    }

    public class PathAndCopyLimitTests(WebApplicationFactory<Program> factory) : HardeningTestBase(factory)
    {
        // With the 19 characters and its slash, a path of exactly FileServices.MaxPathLength
        private const string Fits = "fits-exactly-19.txt";

        private static async Task ShouldBeTooLongAsync(HttpResponseMessage response)
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
            (await response.Content.ReadAsStringAsync()).Should().Contain("longer than 1,024 characters");
        }

        // Four folders inside each other: the last one's path is 1004 characters
        private async Task<(string top, string deepest)> ChainAsync(HttpClient client)
        {
            var top = await CreateFolderAsync(client, new string('a', 250));
            var deepest = top;
            foreach (var letter in "bcd")
                deepest = await CreateFolderAsync(client, new string(letter, 250), deepest);
            return (top, deepest);
        }

        private static Task<HttpResponseMessage> FolderAsync(HttpClient client, string name, string? parentId) =>
            client.PostAsJsonAsync("/folder", new { name, parentId });

        private static Task<HttpResponseMessage> RenameAsync(HttpClient client, string id, string newName) =>
            client.PatchAsJsonAsync("/rename", new { id, newName });

        private static Task<HttpResponseMessage> MoveAsync(HttpClient client, string id, string? destinationId) =>
            client.PutAsJsonAsync("/move", new { sourceIds = new[] { id }, destinationId });

        private static Task<HttpResponseMessage> CopyAsync(HttpClient client, string id, string? destinationId) =>
            client.PostAsJsonAsync("/copy", new { sourceIds = new[] { id }, destinationId });

        private static async Task BinAndRestoreAsync(HttpClient client, string id, HttpStatusCode expected)
        {
            (await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/delete") { Content = JsonContent.Create(new { ids = new[] { id } }) }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            var restored = await client.PostAsJsonAsync("/trash/restore", new { ids = new[] { id } });
            restored.StatusCode.Should().Be(expected, await restored.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task FoldersAndUploads_StopAtTheLongestPath()
        {
            var client = await NewUserAsync();
            var (_, deepest) = await ChainAsync(client);

            await ShouldBeTooLongAsync(await FolderAsync(client, Fits + "x", deepest));
            await ShouldBeTooLongAsync(await UploadAsync(client, Fits + "x", "abc", deepest));
            await ShouldBeTooLongAsync(await client.PostAsJsonAsync("/uploads", new { name = Fits + "x", size = 3, parentId = deepest }));
            (await FolderAsync(client, Fits, deepest)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task ChunkedCompletion_ChecksTheNumberedName_AndReleasesItsClaim()
        {
            var client = await NewUserAsync();
            var (_, deepest) = await ChainAsync(client);
            var started = await client.PostAsJsonAsync("/uploads", new { name = Fits, size = 3, parentId = deepest });
            started.StatusCode.Should().Be(HttpStatusCode.OK);
            var uploadId = (await ReadJsonAsync(started)).GetProperty("uploadId").GetString()!;
            (await client.PutAsync($"/uploads/{uploadId}/chunks/0", new ByteArrayContent("abc"u8.ToArray())))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            var other = await UploadFileAsync(client, Fits, "abc", deepest); // takes the name

            await ShouldBeTooLongAsync(await client.PostAsync($"/uploads/{uploadId}/complete", null));

            (await client.DeleteAsync($"/delete/{other}")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.PostAsync($"/uploads/{uploadId}/complete", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task RenameMoveCopyAndRestore_CantMakeAPathTooLong()
        {
            var client = await NewUserAsync();
            var (top, deepest) = await ChainAsync(client);
            var file = await UploadFileAsync(client, Fits, "abc", deepest);
            var shortFolder = await CreateFolderAsync(client, "s");
            var inShort = await CreateFolderAsync(client, new string('e', 30), shortFolder);

            // The longest path below counts, also when the item itself is short
            await ShouldBeTooLongAsync(await RenameAsync(client, file, "x" + Fits));
            await ShouldBeTooLongAsync(await RenameAsync(client, top, new string('a', 251)));
            await ShouldBeTooLongAsync(await MoveAsync(client, top, shortFolder));
            await ShouldBeTooLongAsync(await MoveAsync(client, inShort, deepest));
            await ShouldBeTooLongAsync(await CopyAsync(client, top, shortFolder));
            await ShouldBeTooLongAsync(await CopyAsync(client, inShort, deepest));
            await ShouldBeTooLongAsync(await CopyAsync(client, file, deepest)); // "... (1).txt"

            // Restoring where the name has been taken would number it past the limit
            (await client.DeleteAsync($"/delete/{file}")).StatusCode.Should().Be(HttpStatusCode.OK);
            await UploadFileAsync(client, Fits, "new", deepest);
            await ShouldBeTooLongAsync(await client.PostAsJsonAsync("/trash/restore", new { ids = new[] { file } }));

        }

        [Fact]
        public async Task PathsAlreadyTooLong_CanStillBeShortenedOrKept()
        {
            var client = await NewUserAsync();
            var top = await CreateFolderAsync(client, "old-folder");
            var sub = await CreateFolderAsync(client, "sub", top);
            var file = await UploadFileAsync(client, "a.txt", "abc", sub);
            var target = await CreateFolderAsync(client, "a-folder-with-a-longer-name");
            // As stored before there was a limit
            await ExecuteSqlAsync("UPDATE Files SET FilePath = CONCAT(FilePath, REPLICATE(CAST('x' AS NVARCHAR(MAX)), 2000)) WHERE GUID = @Id",
                ("@Id", file));

            await ShouldBeTooLongAsync(await RenameAsync(client, top, "old-folder-longer"));
            await ShouldBeTooLongAsync(await MoveAsync(client, top, target));
            await ShouldBeTooLongAsync(await CopyAsync(client, top, null)); // a copy is new: no exception

            (await RenameAsync(client, top, "new-folder")).StatusCode.Should().Be(HttpStatusCode.OK); // same length
            (await RenameAsync(client, top, "old")).StatusCode.Should().Be(HttpStatusCode.OK);
            await BinAndRestoreAsync(client, top, HttpStatusCode.OK); // in place
            (await MoveAsync(client, sub, null)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task Copies_RunOneAtATimePerAccount()
        {
            var logs = new CapturingLoggerProvider();
            var app = WithHost(builder =>
            {
                builder.UseSetting("RateLimiting:auth:PermitLimit", "1000");
                builder.ConfigureTestServices(s => s.AddSingleton<ILoggerProvider>(logs));
            }, Factory);
            var client = await NewUserAsync(app);
            var other = await NewUserAsync(app);
            var id = await UploadFileAsync(client, "a.txt", "abc");
            var otherId = await UploadFileAsync(other, "a.txt", "abc");
            var userId = (await TestDatabase.ScalarAsync(Factory, "SELECT UserId FROM Files WHERE GUID = @Id", ("@Id", id)))!
                .ToString()!.ToLowerInvariant();

            using (app.Services.GetRequiredService<UserCopyLimiter>().TryEnter(userId))
            {
                var refused = await CopyAsync(client, id, null);
                refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
                (await ReadJsonAsync(refused)).GetProperty("error").GetString().Should().Contain("A copy is already running");
                (await CopyAsync(other, otherId, null)).StatusCode.Should().Be(HttpStatusCode.OK);
                logs.Messages.Should().ContainSingle(m => m.Message.StartsWith("FV_SECURITY event=rate_limited user=core_"));
            }
            (await CopyAsync(client, id, null)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await CopyAsync(client, id, null)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    // Restoring or moving a folder together with something inside it: every path below must follow
    public class NestedRelocationTests(WebApplicationFactory<Program> factory) : HardeningTestBase(factory)
    {
        private static async Task<string> BinAsync(HttpClient client, string id)
        {
            (await client.DeleteAsync($"/delete/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
            return id;
        }

        private static async Task RestoreAsync(HttpClient client, params string[] ids)
        {
            var response = await client.PostAsJsonAsync("/trash/restore", new { ids });
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        }

        // Every path apart from the starter folders
        private static async Task<List<string>> PathsAsync(HttpClient client) =>
            (await ListFilesAsync(client)).Select(f => f.GetProperty("path").GetString()!)
                .Where(p => !FileServices.DefaultFolderNames.Contains(p.TrimStart('/'))).Order(StringComparer.Ordinal).ToList();

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Restore_AFolderAndOneBinnedFromInsideIt_KeepsEveryPath(bool outerFirst)
        {
            var client = await NewUserAsync();
            var y = await CreateFolderAsync(client, "Y");
            var x = await CreateFolderAsync(client, "X", y);
            var sub = await CreateFolderAsync(client, "sub", x);
            await UploadFileAsync(client, "child.txt", "abc", sub);
            await BinAsync(client, x);
            await BinAsync(client, y);
            await CreateFolderAsync(client, "Y"); // the name is taken

            await RestoreAsync(client, outerFirst ? [y, x] : [x, y]);

            // Inner first: its folder is still in the bin, so it goes to the root
            var inner = outerFirst ? "/Y (1)/X" : "/X";
            (await PathsAsync(client)).Should().BeEquivalentTo(
                ["/Y", "/Y (1)", inner, $"{inner}/sub", $"{inner}/sub/child.txt"]);
        }

        [Fact]
        public async Task Restore_GoesToTheRoot_WhenTheReturnedFolderWouldMakeThePathTooLong()
        {
            var client = await NewUserAsync();
            var y = await CreateFolderAsync(client, "Y");
            var x = await CreateFolderAsync(client, "X", y);
            var deepest = x;
            foreach (var letter in "abc")
                deepest = await CreateFolderAsync(client, new string(letter, 250), deepest);
            await CreateFolderAsync(client, new string('d', 250), deepest);
            await UploadFileAsync(client, "fifteen-chars.t", "abc", // the whole path is 1024 characters
                (await ListFilesAsync(client)).Where(f => f.GetProperty("name").GetString() == new string('d', 250)).Select(Id).Single());
            await BinAsync(client, x);
            await CreateFolderAsync(client, "X", y); // takes the name inside Y
            await BinAsync(client, y);

            // Y comes back first, so X could only return to it as "X (1)": four characters too long
            await RestoreAsync(client, y, x);

            var paths = await PathsAsync(client);
            var chain = $"{new string('a', 250)}/{new string('b', 250)}/{new string('c', 250)}/{new string('d', 250)}";
            // /Y with the new X in it, and the restored X with everything below it at the root
            paths.Should().Contain(["/X", "/Y", "/Y/X", $"/X/{chain}/fifteen-chars.t"]).And.HaveCount(8);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Move_AFolderTogetherWithOneInsideIt_KeepsEveryPath(bool outerFirst)
        {
            var client = await NewUserAsync();
            var f = await CreateFolderAsync(client, "F");
            var n = await CreateFolderAsync(client, "nested", f);
            var sub = await CreateFolderAsync(client, "sub", n);
            await UploadFileAsync(client, "child.txt", "abc", sub);
            await UploadFileAsync(client, "own.txt", "abc", f);
            var target = await CreateFolderAsync(client, "a-longer-target");

            var response = await client.PutAsJsonAsync("/move",
                new { sourceIds = outerFirst ? new[] { f, n } : [n, f], destinationId = target });

            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            (await PathsAsync(client)).Should().BeEquivalentTo(
                ["/a-longer-target", "/a-longer-target/F", "/a-longer-target/F/own.txt", "/a-longer-target/nested",
                    "/a-longer-target/nested/sub", "/a-longer-target/nested/sub/child.txt"]);
        }
    }

    public class UploadAndFolderLimitTests(WebApplicationFactory<Program> factory) : HardeningTestBase(factory)
    {
        [Theory]
        [InlineData("a:b.txt")]
        [InlineData("what?.txt")]
        [InlineData("..")]
        public async Task SingleUpload_WithABadName_IsRefused(string name)
        {
            var client = await NewUserAsync();

            var response = await UploadAsync(client, name, "x");

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await ListFilesAsync(client)).Should().NotContain(f => f.GetProperty("name").GetString() == name);
        }

        [Fact]
        public async Task CompletingAnUpload_WhenTidyingUpFails_StillSucceeds_AndKeepsTheFile()
        {
            await using var database = await FreshDatabase.CreateAsync();
            var app = database.CreateFactory(Factory);
            await using var _ = app;
            var account = await TestAccounts.CreateAsync(app, "cleanup");
            await database.ExecuteAsync("CREATE TRIGGER TR_Test_NoDelete ON Uploads AFTER DELETE AS THROW 50000, 'no', 1;");

            var started = await ReadJsonAsync(await account.Client.PostAsJsonAsync("/uploads", new { name = "kept.txt", size = 3 }));
            var uploadId = started.GetProperty("uploadId").GetString();
            (await account.Client.PutAsync($"/uploads/{uploadId}/chunks/0", new ByteArrayContent([1, 2, 3]))).EnsureSuccessStatusCode();

            var complete = await account.Client.PostAsync($"/uploads/{uploadId}/complete", null);

            complete.StatusCode.Should().Be(HttpStatusCode.OK, await complete.Content.ReadAsStringAsync());
            var id = (await ReadJsonAsync(complete)).GetProperty("id").GetString()!;
            (await account.Client.GetByteArrayAsync($"/download/{id}")).Should().Equal(1, 2, 3);
            (await database.ScalarAsync<int>("SELECT COUNT(*) FROM Uploads WHERE CompletingAt IS NOT NULL")).Should().Be(1);
        }

        private async Task<List<string>> NestAsync(HttpClient client, int levels)
        {
            var ids = new List<string>();
            for (var i = 0; i < levels; i++)
                ids.Add(await CreateFolderAsync(client, "d", ids.LastOrDefault()));
            return ids;
        }

        [Fact]
        public async Task Folders_CanBe90Deep_AndNoDeeper_HoweverTheyGetThere()
        {
            var client = await NewUserAsync();
            var chain = await NestAsync(client, FileServices.MaxDepth);
            var bottom = chain[^1];          // level 90
            var above = chain[^2];           // level 89

            async Task TooDeep(HttpResponseMessage response)
            {
                response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await response.Content.ReadAsStringAsync()).Should().Contain("nested more than 90");
            }

            await TooDeep(await client.PostAsJsonAsync("/folder", new { name = "x", parentId = bottom }));
            await TooDeep(await UploadAsync(client, "x.txt", "x", bottom));
            await TooDeep(await client.PostAsJsonAsync("/uploads", new { name = "x.bin", size = 1, parentId = bottom }));
            (await UploadAsync(client, "ok.txt", "x", above)).StatusCode.Should().Be(HttpStatusCode.OK);

            // A folder with something in it is two levels tall: it doesn't fit below level 89
            var tall = await CreateFolderAsync(client, "tall");
            await UploadFileAsync(client, "in.txt", "x", tall);
            await TooDeep(await client.PutAsJsonAsync("/move", new { sourceIds = new[] { tall }, destinationId = above }));
            await TooDeep(await client.PostAsJsonAsync("/copy", new { sourceIds = new[] { tall }, destinationId = above }));
            (await client.PutAsJsonAsync("/move", new { sourceIds = new[] { tall }, destinationId = chain[^3] }))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            // Restoring into a folder that is now too deep (as data from before the limit could be)
            var loose = await CreateFolderAsync(client, "loose");
            (await client.DeleteAsync($"/delete/{loose}")).EnsureSuccessStatusCode();
            await ExecuteSqlAsync("UPDATE Files SET ParentId = @Parent WHERE GUID = @Id", ("@Parent", bottom), ("@Id", loose));
            await TooDeep(await client.PostAsJsonAsync("/trash/restore", new { ids = new[] { loose } }));

            // And the deepest tree the limit allows can still be downloaded, renamed and deleted
            (await ZipAsync(client, chain[0])).StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.PatchAsJsonAsync("/rename", new { id = chain[0], newName = "top" })).StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.DeleteAsync($"/delete/{chain[0]}")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.DeleteAsync($"/trash/{chain[0]}")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task Copy_IsRefusedWhenTheDriveIsTooFull()
        {
            var disk = new FakeDiskSpace(80, total: 10_000, used: 0);
            var app = WithHost(builder => builder.ConfigureTestServices(s => s.AddSingleton<DiskSpace>(disk)), Factory);
            var client = await NewUserAsync(app);
            var id = await UploadFileAsync(client, "a.txt", "hello");
            disk.SetUsed(9_000);

            var response = await client.PostAsJsonAsync("/copy", new { sourceIds = new[] { id } });

            response.StatusCode.Should().Be((HttpStatusCode)507);
            (await ListFilesAsync(client)).Count(f => !f.GetProperty("isDirectory").GetBoolean()).Should().Be(1);
        }

        private static MemoryStream Image(int size, SKEncodedImageFormat format)
        {
            using var bitmap = new SKBitmap(size, size);
            bitmap.Erase(SKColors.CornflowerBlue);
            using var data = bitmap.Encode(format, 80);
            return new MemoryStream(data.ToArray());
        }

        [Theory]
        [InlineData(6500, SKEncodedImageFormat.Png, false)]  // 42 million pixels to decode in full
        [InlineData(7000, SKEncodedImageFormat.Jpeg, true)]  // a JPEG is shrunk while decoding
        [InlineData(8100, SKEncodedImageFormat.Jpeg, false)] // over the 64 million source limit
        public void Thumbnails_RefuseImagesThatWouldTakeTooMuchMemory(int size, SKEncodedImageFormat format, bool made)
        {
            using var image = Image(size, format);

            (ThumbnailService.Render(image, ThumbnailService.MaxDimension) != null).Should().Be(made);
        }

        [Theory]
        [InlineData(1, 1)]
        [InlineData(2, 1)]
        [InlineData(4, 2)]
        [InlineData(32, 2)]
        public void Thumbnails_AreMadeAtMostTwoAtOnce(int processors, int atOnce) =>
            ThumbnailService.Concurrency(processors).Should().Be(atOnce);
    }

    public class PasswordGuessingTests : HardeningTestBase
    {
        private const string Wrong = "Wr0ngPassword";
        private const string Home = "198.51.100.7";
        private const string Stranger = "203.0.113.9";

        private readonly WebApplicationFactory<Program> _app;
        private readonly CapturingEmailSender _emails = new();
        private readonly CapturingLoggerProvider _logs = new();

        public PasswordGuessingTests(WebApplicationFactory<Program> factory)
            : base(factory, ("RateLimiting:signin-failures:PermitLimit", "3"), ("RateLimiting:2fa-failures:PermitLimit", "3"),
                ("RateLimiting:confirm-failures:PermitLimit", "3"), ("RateLimiting:signin-known-failures:PermitLimit", "4"),
                ("RateLimiting:2fa-known-failures:PermitLimit", "4"), ("EmailChange:ResendCooldownSeconds", "0"))
        {
            _app = WithHost(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.AddSingleton<IStartupFilter, TestClientIpFilter>();
                    services.AddSingleton<IEmailSender>(_emails);
                    services.AddSingleton<ILoggerProvider>(_logs);
                });
            }, Factory);
        }

        private Task<HttpResponseMessage> SignInAsync(string email, string password, string ip = Stranger) =>
            FromAsync(Anonymous(_app), HttpMethod.Post, "/user/login", ip, new { email, password });

        private async Task<(string email, HttpClient client)> UserAsync()
        {
            var email = NewEmail();
            return (email, await NewUserAsync(_app, email));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SignIn_LocksAfterTooManyFailures_WhetherOrNotTheAccountExists(bool exists)
        {
            var email = exists ? (await UserAsync()).email : NewEmail();
            for (var i = 0; i < 3; i++)
                (await SignInAsync(email, Wrong)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            var locked = await SignInAsync($" {email.ToUpperInvariant()} ", Password);

            locked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            locked.Headers.RetryAfter!.Delta.Should().BeGreaterThan(TimeSpan.FromMinutes(50));
        }

        [Fact]
        public async Task SignIn_OwnersLastAddress_IsNotLockedOut()
        {
            var (email, _) = await UserAsync();
            (await SignInAsync(email, Password, Home)).StatusCode.Should().Be(HttpStatusCode.OK);
            for (var i = 0; i < 3; i++)
                await SignInAsync(email, Wrong);

            (await SignInAsync(email, Password)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            (await SignInAsync(email, Password, Home)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task SignIn_FromTheOwnersLastAddress_HasItsOwnHigherLimit()
        {
            var (email, _) = await UserAsync();
            (await SignInAsync(email, Password, Home)).StatusCode.Should().Be(HttpStatusCode.OK);

            for (var i = 0; i < 4; i++)
                (await SignInAsync(email, Wrong, Home)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            (await SignInAsync(email, Password, Home)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            // Counted apart: others have their own count
            (await SignInAsync(email, Password)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task SignIn_TheOwnersLastAddress_IsMatchedOnItsIpv6Subnet()
        {
            var (email, _) = await UserAsync();
            (await SignInAsync(email, Password, "2001:db8:1:2::1")).StatusCode.Should().Be(HttpStatusCode.OK);
            for (var i = 0; i < 3; i++)
                await SignInAsync(email, Wrong);

            (await SignInAsync(email, Password, "2001:db8:1:3::1")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            (await SignInAsync(email, Password, "2001:db8:1:2:aaaa::9")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("not an address")]
        public async Task SignIn_WithNoUsableLastAddress_UsesTheOrdinaryLimit(string? stored)
        {
            var (email, _) = await UserAsync();
            await ExecuteSqlAsync("UPDATE Users SET LastLoginIp = @Ip WHERE Email = @Email",
                ("@Ip", (object?)stored ?? DBNull.Value), ("@Email", email));
            for (var i = 0; i < 3; i++)
                await SignInAsync(email, Wrong);

            (await SignInAsync(email, Password)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }

        private static async Task<string> WithoutDateAsync(HttpResponseMessage response) =>
            $"{(int)response.StatusCode}\n" +
            string.Join('\n', response.Headers.Concat(response.Content.Headers).Where(h => h.Key != "Date")
                .Select(h => $"{h.Key}: {string.Join(',', h.Value)}").Order()) +
            "\n" + await response.Content.ReadAsStringAsync();

        [Fact]
        public async Task SignIn_ToAnUnconfirmedAccount_AnswersLikeAWrongPassword_AndIsCounted()
        {
            var email = NewEmail();
            await RegisterOnlyAsync(_app, email);

            var right = await SignInAsync(email, Password);
            var wrong = await SignInAsync(email, Wrong);

            right.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await WithoutDateAsync(right)).Should().Be(await WithoutDateAsync(wrong));
            _logs.Messages.Count(m => m.Message.StartsWith($"FV_SECURITY event=login_failed user={email} ")).Should().Be(2);

            // The right password doesn't clear the count: the third failure is the last one allowed
            (await SignInAsync(email, Password)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await SignInAsync(email, Password)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }

        [Fact]
        public async Task SignIn_SuccessAndPasswordChange_ClearTheCount()
        {
            var (email, client) = await UserAsync();
            for (var round = 0; round < 2; round++)
            {
                await SignInAsync(email, Wrong);
                await SignInAsync(email, Wrong);
                (await SignInAsync(email, Password)).StatusCode.Should().Be(HttpStatusCode.OK);
            }

            for (var i = 0; i < 3; i++)
                await SignInAsync(email, Wrong);
            (await client.PostAsJsonAsync("/user/password", new { currentPassword = Password, newPassword = "Changed1Pass" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            (await SignInAsync(email, "Changed1Pass")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task SignIn_OnlyTheExactAddressCounts_NotSpellingsTheDatabaseTreatsAsEqual()
        {
            var (email, _) = await UserAsync();
            var fullWidth = "\uFF43" + email[1..]; // full-width "c"

            (await SignInAsync(fullWidth, Password)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        private static byte[] FromBase32(string text)
        {
            var bytes = new List<byte>();
            int buffer = 0, bits = 0;
            foreach (var c in text)
            {
                buffer = (buffer << 5) | "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(c);
                bits += 5;
                if (bits >= 8)
                    bytes.Add((byte)(buffer >> (bits -= 8)));
            }
            return bytes.ToArray();
        }

        private static async Task EnableTwoFactorAsync(HttpClient client)
        {
            var setup = await ReadJsonAsync(await client.PostAsJsonAsync("/user/2fa/setup", new { password = Password }));
            var secret = FromBase32(setup.GetProperty("secret").GetString()!);
            (await client.PostAsJsonAsync("/user/2fa/enable", new { code = Totp.Code(secret, Totp.CurrentStep(DateTimeOffset.UtcNow)) }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // Signs in and then gives a wrong recovery code
        private async Task<HttpResponseMessage> WrongCodeAsync(string email, string ip = Stranger, string password = Password)
        {
            var challenge = await ReadJsonAsync(await SignInAsync(email, password, ip));
            return await FromAsync(Anonymous(_app), HttpMethod.Post, "/user/login/2fa", ip,
                new { challengeToken = challenge.GetProperty("challengeToken").GetString(), recoveryCode = "aaaa-bbbb-cccc" });
        }

        [Fact]
        public async Task TwoFactorSignIn_LocksAfterTooManyWrongCodes_WithAHigherLimitFromTheOwnersAddress()
        {
            var (email, client) = await UserAsync();
            await EnableTwoFactorAsync(client);
            await ExecuteSqlAsync("UPDATE Users SET LastLoginIp = @Ip WHERE Email = @Email", ("@Ip", Home), ("@Email", email));

            for (var i = 0; i < 3; i++)
                (await WrongCodeAsync(email)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            var locked = await WrongCodeAsync(email);
            locked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            locked.Headers.RetryAfter.Should().NotBeNull();

            for (var i = 0; i < 4; i++)
                (await WrongCodeAsync(email, Home)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await WrongCodeAsync(email, Home)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }

        [Theory]
        [InlineData("reset")]
        [InlineData("admin")]
        public async Task ANewPasswordByEmailOrFromAnAdmin_ClearsTheWrongCodeCount(string how)
        {
            const string changed = "Changed1Pass";
            var (email, client) = await UserAsync();
            await EnableTwoFactorAsync(client);
            var userId = (await TestDatabase.ScalarAsync(Factory, "SELECT Id FROM Users WHERE Email = @Email", ("@Email", email)))!.ToString()!;
            for (var i = 0; i < 3; i++)
                await WrongCodeAsync(email);
            (await WrongCodeAsync(email)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

            HttpResponseMessage response;
            if (how == "reset")
            {
                (await Anonymous(_app).PostAsJsonAsync("/user/forgot-password", new { email })).StatusCode.Should().Be(HttpStatusCode.OK);
                await SettleAsync();
                var body = _emails.Sent.Last(m => m.To == email && m.Body.Contains("reset-password")).Body;
                var token = Regex.Match(body, @"token=([A-Za-z0-9_-]{43})").Groups[1].Value;
                response = await Anonymous(_app).PostAsJsonAsync("/user/reset-password", new { token, newPassword = changed });
            }
            else
            {
                var (adminEmail, admin) = await UserAsync();
                var adminId = (await TestDatabase.ScalarAsync(Factory, "SELECT Id FROM Users WHERE Email = @Email", ("@Email", adminEmail)))!.ToString()!;
                await TestDatabase.SetAdminAsync(Factory, adminId, true);
                try
                {
                    response = await admin.PutAsJsonAsync($"/admin/users/{userId}/password", new { password = changed });
                }
                finally
                {
                    await TestDatabase.SetAdminAsync(Factory, adminId, false);
                }
            }
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

            (await WrongCodeAsync(email, password: changed)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // Otherwise: guess codes, change the password, guess again, with no end
        [Fact]
        public async Task ChangingThePasswordWhileSignedIn_DoesNotGiveMoreCodeGuesses()
        {
            const string changed = "Changed1Pass";
            var (email, client) = await UserAsync();
            await EnableTwoFactorAsync(client);
            Task<HttpResponseMessage> DisableAsync(HttpClient with, string password) =>
                with.PostAsJsonAsync("/user/2fa/disable", new { password, code = "000000" });
            for (var i = 0; i < 3; i++)
            {
                await WrongCodeAsync(email);
                await DisableAsync(client, Password);
            }
            (await WrongCodeAsync(email)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            (await DisableAsync(client, Password)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            // The owner's own address has its own count
            await ExecuteSqlAsync("UPDATE Users SET LastLoginIp = @Ip WHERE Email = @Email", ("@Ip", Home), ("@Email", email));
            for (var i = 0; i < 4; i++)
                (await WrongCodeAsync(email, Home)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await WrongCodeAsync(email, Home)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

            var change = await client.PostAsJsonAsync("/user/password", new { currentPassword = Password, newPassword = changed });
            change.StatusCode.Should().Be(HttpStatusCode.OK, await change.Content.ReadAsStringAsync());

            (await WrongCodeAsync(email, password: changed)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            (await WrongCodeAsync(email, Home, changed)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            var fresh = await LogInFreshAsync(change);
            (await DisableAsync(fresh, changed)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }

        // The client a password change answers with a new access token
        private async Task<HttpClient> LogInFreshAsync(HttpResponseMessage change)
        {
            var client = Anonymous(_app);
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", (await ReadJsonAsync(change)).GetProperty("token").GetString());
            return client;
        }

        [Fact]
        public async Task UsedUpConfirmations_PointToForgotPassword_AndAResetGivesThemBack()
        {
            const string changed = "Changed1Pass";
            var (email, client) = await UserAsync();
            Task<HttpResponseMessage> ChangeAsync(HttpClient with, string current) =>
                with.PostAsJsonAsync("/user/password", new { currentPassword = current, newPassword = "Another1Pass" });

            for (var i = 0; i < 3; i++)
                await ChangeAsync(client, Wrong);
            var refused = await ChangeAsync(client, Password);
            refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            (await ReadJsonAsync(refused)).GetProperty("error").GetString().Should().Contain("Forgot password");

            (await Anonymous(_app).PostAsJsonAsync("/user/forgot-password", new { email })).StatusCode.Should().Be(HttpStatusCode.OK);
            await SettleAsync();
            var body = _emails.Sent.Last(m => m.To == email && m.Body.Contains("reset-password")).Body;
            var token = Regex.Match(body, @"token=([A-Za-z0-9_-]{43})").Groups[1].Value;
            (await Anonymous(_app).PostAsJsonAsync("/user/reset-password", new { token, newPassword = changed }))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            var owner = await LogInAsync(_app, email, changed);
            (await ChangeAsync(owner, changed)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task ChangingToATakenAddress_LooksLikeAFreeOne_AndOnlyTellsItsOwner()
        {
            var taken = NewEmail();
            await RegisterOnlyAsync(_app, taken);
            var free = NewEmail();
            var (_, asksForTaken) = await UserAsync();
            var (_, asksForFree) = await UserAsync();
            await SettleAsync();

            async Task<(string status, string info)> AskAsync(HttpClient client, string email)
            {
                var response = await client.PostAsJsonAsync("/user/email/change", new { email, currentPassword = Password });
                var body = await ReadJsonAsync(response);
                var info = await ReadJsonAsync(await client.GetAsync("/user/info"));
                info.GetProperty("pendingEmail").GetString().Should().Be(email);
                info.TryGetProperty("pendingEmailExpiresAt", out _).Should().BeTrue();
                var shape = string.Join(',', body.EnumerateObject().Select(p => p.Name));
                return ($"{(int)response.StatusCode} {shape} {body.GetProperty("success").GetString()!.Replace(email, "X")}",
                    string.Join(',', info.EnumerateObject().Select(p => p.Name)));
            }

            (await AskAsync(asksForTaken, taken)).Should().Be(await AskAsync(asksForFree, free));
            (await asksForTaken.PostAsync("/user/email/resend", null)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await asksForFree.PostAsync("/user/email/resend", null)).StatusCode.Should().Be(HttpStatusCode.OK);

            await SettleAsync();
            Sent(taken, "tried to use your email").Should().Be(2);
            _emails.Sent.Should().NotContain(m => m.To == taken && m.Body.Contains("confirm-email?token="));
            Sent(free, "Confirm your new").Should().Be(2);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnEmailThatIsHeldBack_LeavesTheWaitingLinkWorking(bool taken)
        {
            var target = NewEmail();
            if (taken)
                await RegisterOnlyAsync(_app, target);
            var (_, client) = await UserAsync();
            Task<HttpResponseMessage> AskAsync() =>
                client.PostAsJsonAsync("/user/email/change", new { email = target, currentPassword = Password });
            async Task<string?> ExpiresAsync() =>
                (await ReadJsonAsync(await client.GetAsync("/user/info"))).GetProperty("pendingEmailExpiresAt").GetString();
            var first = await ReadJsonAsync(await AskAsync());
            var expires = await ExpiresAsync();
            await SettleAsync();

            // The address has had its share of mail for the hour
            var throttle = _app.Services.GetRequiredService<FailureThrottle>();
            while (throttle.TryAcquire(ThrottleBucket.AddressEmail, $"change:{target}", out _)) { }
            var mails = _emails.Sent.Count(m => m.To == target);

            var again = await AskAsync();
            again.StatusCode.Should().Be(HttpStatusCode.OK);
            (await ReadJsonAsync(again)).GetProperty("success").GetString().Should().Be(first.GetProperty("success").GetString());
            (await client.PostAsync("/user/email/resend", null)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await ExpiresAsync()).Should().Be(expires);
            await SettleAsync();
            _emails.Sent.Count(m => m.To == target).Should().Be(mails);

            if (!taken)
            {
                var link = Regex.Match(_emails.Sent.Last(m => m.To == target).Body, @"confirm-email\?token=([A-Za-z0-9_-]{43})").Groups[1].Value;
                (await client.PostAsJsonAsync("/user/email/confirm", new { token = link })).StatusCode.Should().Be(HttpStatusCode.OK);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task EmailChangeMailsToOneAddress_AreLimited(bool taken)
        {
            var target = NewEmail();
            if (taken)
                await RegisterOnlyAsync(_app, target);
            await SettleAsync();
            var before = _emails.Sent.Count(m => m.To == target);

            // Each account is within its own daily limit; together they pass the address's
            for (var account = 0; account < 2; account++)
            {
                var (_, client) = await UserAsync();
                for (var i = 0; i < 4; i++)
                    (await client.PostAsJsonAsync("/user/email/change", new { email = target, currentPassword = Password }))
                        .StatusCode.Should().Be(HttpStatusCode.OK);
            }

            await SettleAsync();
            (_emails.Sent.Count(m => m.To == target) - before).Should().Be(5);
        }

        [Fact]
        public async Task SignedInConfirmations_ShareOneLimit_ResetBySuccess_AndAreLogged()
        {
            var (email, client) = await UserAsync();
            Task<HttpResponseMessage> Setup(string password) => client.PostAsJsonAsync("/user/2fa/setup", new { password });

            (await Setup(Wrong)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await Setup(Wrong)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await Setup(Password)).StatusCode.Should().Be(HttpStatusCode.OK);

            (await client.PostAsJsonAsync("/user/password", new { currentPassword = Wrong, newPassword = "Changed1Pass" }))
                .StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await client.PostAsJsonAsync("/user/email/change", new { email = NewEmail(), currentPassword = Wrong }))
                .StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await client.PostAsJsonAsync("/user/2fa/disable", new { password = Wrong, code = "000000" }))
                .StatusCode.Should().Be(HttpStatusCode.BadRequest);

            (await client.DeleteAccountAsync(Password)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            // Signing in has its own count
            (await SignInAsync(email, Password)).StatusCode.Should().Be(HttpStatusCode.OK);
            _logs.Messages.Should().Contain(m => m.Message.StartsWith($"FV_SECURITY event=password_check_failed user={email} "));
        }

        [Fact]
        public async Task WrongCodesWhileSignedIn_AreLimited()
        {
            var (_, client) = await UserAsync();
            for (var i = 0; i < 3; i++)
                (await client.PostAsJsonAsync("/user/2fa/recovery-codes", new { code = "000000" }))
                    .StatusCode.Should().Be(HttpStatusCode.BadRequest);

            (await client.PostAsJsonAsync("/user/2fa/recovery-codes", new { code = "000000" }))
                .StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(Wrong)]
        public async Task DeletingTheAccount_NeedsThePassword(string? password)
        {
            var (email, client) = await UserAsync();

            var refused = password == null
                ? await client.DeleteAsync("/user")
                : await client.DeleteAccountAsync(password);

            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await refused.Content.ReadAsStringAsync()).Should().Contain("Password is incorrect");
            (await SignInAsync(email, Password)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.DeleteAccountAsync(Password)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        private int Sent(string to, string subject) => _emails.Sent.Count(m => m.To == to && m.Subject.Contains(subject));

        // The queue is sent in the background: wait until it has been quiet for a moment
        private async Task SettleAsync()
        {
            var seen = -1;
            while (_emails.Sent.Count != seen)
            {
                seen = _emails.Sent.Count;
                await Task.Delay(500);
            }
        }

        private Task<HttpResponseMessage> RegisterAsync(string email) =>
            Anonymous(_app).PostAsJsonAsync("/user/register",
                new { firstName = "Zebedee", lastName = "Quill", email, password = "An0therPass" });

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SignUpWithATakenAddress_AnswersLikeANewOne_AndTellsTheOwner(bool confirmed)
        {
            var email = NewEmail();
            await RegisterOnlyAsync(_app, email);
            if (confirmed)
                await TestDatabase.MarkEmailVerifiedAsync(Factory, email);
            await SettleAsync();
            var confirmations = Sent(email, "Confirm your");
            var fresh = NewEmail();
            TrackRegistered(fresh);

            var taken = await RegisterAsync($" {email.ToUpperInvariant()}");
            var created = await RegisterAsync(fresh);

            taken.StatusCode.Should().Be(HttpStatusCode.OK);
            (await taken.Content.ReadAsStringAsync()).Should().Be(await created.Content.ReadAsStringAsync());
            await SettleAsync();
            var notice = _emails.Sent.Single(m => m.To == email && m.Subject.Contains("sign up"));
            notice.Body.Should().Contain("already have an account").And.Contain("Forgot password")
                .And.NotContain("Zebedee").And.NotContain("token=");
            Sent(email, "Confirm your").Should().Be(confirmations);
        }

        [Fact]
        public async Task SignUpWithASuspendedAddress_SendsNothing()
        {
            var email = NewEmail();
            await RegisterOnlyAsync(_app, email);
            await ExecuteSqlAsync("UPDATE Users SET SuspendedAt = SYSUTCDATETIME() WHERE Email = @Email", ("@Email", email));
            await SettleAsync();
            var before = _emails.Sent.Count(m => m.To == email);

            (await RegisterAsync(email)).StatusCode.Should().Be(HttpStatusCode.OK);

            await SettleAsync();
            _emails.Sent.Count(m => m.To == email).Should().Be(before);
        }

        [Fact]
        public async Task SimultaneousSignUps_ForOneAddress_AllAnswerOk()
        {
            var email = NewEmail();
            TrackRegistered(email);

            var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RegisterAsync(email)));

            responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK);
        }

        [Theory]
        [InlineData("/user/forgot-password", "Reset your")]
        [InlineData("/user/resend-verification-email", "Confirm your")]
        [InlineData("/user/register", "sign up")]
        public async Task EmailsToOneAddress_AreLimited_AndTheAnswerStaysTheSame(string url, string subject)
        {
            var email = NewEmail();
            await RegisterOnlyAsync(_app, email);
            await SettleAsync();
            var before = Sent(email, subject);

            var bodies = new List<string>();
            for (var i = 0; i < 7; i++)
            {
                var response = url == "/user/register"
                    ? await RegisterAsync(email)
                    : await Anonymous(_app).PostAsJsonAsync(url, new { email });
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                bodies.Add(await response.Content.ReadAsStringAsync());
            }

            await SettleAsync();
            (Sent(email, subject) - before).Should().Be(5);
            bodies.Distinct().Should().ContainSingle();
        }
    }

    public class ThrottleAndSettingsTests(WebApplicationFactory<Program> factory) : HardeningTestBase(factory)
    {
        private static FailureThrottle Throttle(TestClock clock, int maxEntries = 100) =>
            new(new ConfigurationBuilder().Build(), clock) { MaxEntries = maxEntries };

        [Fact]
        public void Throttle_CountsInAWindow_ThatExpires()
        {
            var clock = new TestClock();
            var throttle = Throttle(clock);
            for (var i = 0; i < 10; i++)
                throttle.TryAcquire(ThrottleBucket.ConfirmPassword, "u", out _).Should().BeTrue();

            throttle.TryAcquire(ThrottleBucket.ConfirmPassword, "u", out var wait).Should().BeFalse();
            wait.Should().Be(TimeSpan.FromMinutes(15));
            clock.Advance(TimeSpan.FromMinutes(15));
            throttle.TryAcquire(ThrottleBucket.ConfirmPassword, "u", out _).Should().BeTrue();
        }

        [Fact]
        public void Throttle_HoldsABoundedNumberOfKeys_KeepingTheBusiest()
        {
            var throttle = Throttle(new TestClock(), maxEntries: 50);
            for (var i = 0; i < 10; i++)
                throttle.TryAcquire(ThrottleBucket.ConfirmPassword, "attacked", out _);

            for (var i = 0; i < 1000; i++)
                throttle.TryAcquire(ThrottleBucket.ConfirmPassword, $"noise{i}", out _);

            throttle.Count.Should().BeLessThanOrEqualTo(50);
            throttle.TryAcquire(ThrottleBucket.ConfirmPassword, "attacked", out _).Should().BeFalse();
        }

        [Theory]
        [InlineData("share")]
        [InlineData("share-download")]
        [InlineData("share-zip")]
        [InlineData("site")]
        [InlineData("email")]
        [InlineData("signin-failures")]
        [InlineData("2fa-failures")]
        [InlineData("confirm-failures")]
        [InlineData("address-email")]
        [InlineData("signin-known-failures")]
        [InlineData("2fa-known-failures")]
        [InlineData("user-zip")]
        [InlineData("user-copy")]
        [InlineData("user-restore")]
        [InlineData("listing")]
        [InlineData("share-listing")]
        public void ALimitOfZero_StopsTheApiStarting(string policy)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { [$"RateLimiting:{policy}:PermitLimit"] = "0" }).Build();

            var check = () => SignupRateLimit.Validate(config, hosted: false);

            check.Should().Throw<InvalidOperationException>().WithMessage($"*RateLimiting:{policy}:PermitLimit*");
        }

        [Theory]
        [InlineData("RateLimiting:listing:QueueLimit", "-1")]
        [InlineData("RateLimiting:listing:WaitSeconds", "0")]
        [InlineData("RateLimiting:share-listing:QueueLimit", "-1")]
        [InlineData("RateLimiting:share-listing:WaitSeconds", "0")]
        public void AnImpossibleQueueSetting_StopsTheApiStarting(string key, string value)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();

            var check = () => SignupRateLimit.Validate(config, hosted: false);

            check.Should().Throw<InvalidOperationException>().WithMessage($"*{key}*");
        }

        [Fact]
        public async Task PerAddressLimits_TreatOneIpv6SubnetAsOneClient()
        {
            var app = WithHost(builder =>
            {
                builder.UseSetting("RateLimiting:site:PermitLimit", "1");
                builder.ConfigureTestServices(s => s.AddSingleton<IStartupFilter, TestClientIpFilter>());
            }, Factory);
            var client = Anonymous(app);

            (await FromAsync(client, HttpMethod.Get, "/site", "2001:db8:1:2::1")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await FromAsync(client, HttpMethod.Get, "/site", "2001:db8:1:2::2")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }

        [Fact]
        public void HostedForwardedHeadersWarning_SaysAnySenderIsTrusted()
        {
            var logs = new CapturingLoggerProvider();
            var app = WithHost(builder =>
            {
                builder.UseSetting("App:Mode", "hosted");
                builder.UseSetting("ForwardedHeaders:Enabled", "true");
                TestAccounts.WithNoopEmailServices(builder);
                builder.ConfigureTestServices(s => s.AddSingleton<ILoggerProvider>(logs));
            }, Factory);

            app.CreateClient().Dispose();

            logs.Messages.Should().Contain(m => m.Message.Contains("X-Forwarded-For is accepted from any sender"));
        }
    }

    // Hosted mode: an account is never removed unless its warning email went out
    public class InactivityWarningDeliveryTests(WebApplicationFactory<Program> factory) : HardeningTestBase(factory)
    {
        private sealed class FailingSender : IEmailSender
        {
            public string? Broken;
            public string? Stuck;
            public List<string> Delivered { get; } = new();
            public Func<EmailMessage, Task>? Sending;

            public async Task SendAsync(EmailMessage message, CancellationToken ct = default)
            {
                if (Sending != null)
                    await Sending(message);
                if (message.To == Broken)
                    throw new InvalidOperationException($"mailbox {message.To} refused");
                if (message.To == Stuck)
                    await new TaskCompletionSource().Task; // ignores the token, like a hung server
                lock (Delivered)
                    Delivered.Add(message.To);
            }
        }

        [Fact]
        public async Task AWarningThatCantBeSent_IsRetried_AndTheAccountKept_WithoutHoldingUpOthers()
        {
            var sender = new FailingSender();
            var logs = new CapturingLoggerProvider();
            var app = WithHost(builder =>
            {
                builder.UseSetting("App:Mode", "hosted");
                builder.UseSetting("Hosted:WarningSendTimeoutSeconds", "1");
                builder.UseSetting("RateLimiting:auth:PermitLimit", "1000");
                builder.UseSetting("RateLimiting:signup:PermitLimit", "1000");
                builder.ConfigureTestServices(s =>
                {
                    s.AddSingleton<IEmailSender>(sender);
                    s.AddSingleton<ILoggerProvider>(logs);
                });
            }, Factory);

            var accounts = new List<TestAccounts.Account>();
            for (var i = 0; i < 3; i++)
                accounts.Add(await TestAccounts.CreateAsync(app, "warn"));
            (sender.Broken, sender.Stuck) = (accounts[0].Email, accounts[1].Email);
            foreach (var account in accounts)
                await ExecuteSqlAsync("UPDATE Users SET LastActiveAt = DATEADD(day, -60, SYSUTCDATETIME()), InactivityWarnedAt = NULL WHERE Id = @Id",
                    ("@Id", account.UserId));

            async Task<InactiveAccountService.RunResult> RunAsync()
            {
                using var scope = app.Services.CreateScope();
                return await scope.ServiceProvider.GetRequiredService<InactiveAccountService>()
                    .RunAsync(accounts.Select(a => Guid.Parse(a.UserId)).ToList());
            }
            async Task<object?> WarnedAt(TestAccounts.Account a) =>
                await TestDatabase.ScalarAsync(Factory, "SELECT InactivityWarnedAt FROM Users WHERE Id = @Id", ("@Id", a.UserId));

            try
            {
                var result = await RunAsync();

                result.Warned.Should().Be(1);
                result.Removed.Should().Be(0);
                sender.Delivered.Should().Contain(accounts[2].Email);
                (await WarnedAt(accounts[0])).Should().BeNull();
                (await WarnedAt(accounts[1])).Should().BeNull();
                (await WarnedAt(accounts[2])).Should().NotBeNull();
                logs.Messages.Where(m => m.Message.Contains("inactivity warning")).Should().HaveCount(2)
                    .And.NotContain(m => m.Message.Contains("@example.test"));
            }
            finally
            {
                foreach (var account in accounts)
                    await account.Client.CleanUpAccountAsync();
            }
        }

        [Fact]
        public async Task AnAccount_IsMarkedWarnedOnlyOnceTheEmailIsSent_AndRefusedAddressesDontStarveOthers()
        {
            var sender = new FailingSender();
            var app = WithHost(builder =>
            {
                builder.UseSetting("App:Mode", "hosted");
                builder.UseSetting("Hosted:MaxRemovalsPerRun", "1");
                builder.UseSetting("RateLimiting:auth:PermitLimit", "1000");
                builder.UseSetting("RateLimiting:signup:PermitLimit", "1000");
                builder.ConfigureTestServices(s => s.AddSingleton<IEmailSender>(sender));
            }, Factory);

            var accounts = new List<TestAccounts.Account>();
            for (var i = 0; i < 2; i++)
                accounts.Add(await TestAccounts.CreateAsync(app, "order"));
            sender.Broken = accounts[0].Email;
            foreach (var account in accounts)
                await ExecuteSqlAsync("UPDATE Users SET LastActiveAt = DATEADD(day, -60, SYSUTCDATETIME()), InactivityWarnedAt = NULL WHERE Id = @Id",
                    ("@Id", account.UserId));
            // The one that is refused is the longer unused
            await ExecuteSqlAsync("UPDATE Users SET LastActiveAt = DATEADD(day, -90, SYSUTCDATETIME()) WHERE Id = @Id", ("@Id", accounts[0].UserId));

            async Task<object?> WarnedAt(TestAccounts.Account a) =>
                await TestDatabase.ScalarAsync(Factory, "SELECT InactivityWarnedAt FROM Users WHERE Id = @Id", ("@Id", a.UserId));
            var markedWhileSending = new List<object?>();
            sender.Sending = async message =>
            {
                if (message.Subject.Contains("removed soon")) // not the sign-up emails still being sent
                    markedWhileSending.Add(await WarnedAt(accounts.Single(a => a.Email == message.To)));
            };

            try
            {
                // One candidate a run, picked at random: the other is reached long before 40 runs
                for (var i = 0; i < 40 && await WarnedAt(accounts[1]) is null or DBNull; i++)
                {
                    using var scope = app.Services.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<InactiveAccountService>()
                        .RunAsync(accounts.Select(a => Guid.Parse(a.UserId)).ToList());
                }

                (await WarnedAt(accounts[1])).Should().NotBeNull().And.NotBe(DBNull.Value);
                (await WarnedAt(accounts[0])).Should().BeNull();
                markedWhileSending.Should().NotBeEmpty().And.OnlyContain(v => v == null || v is DBNull);
            }
            finally
            {
                foreach (var account in accounts)
                    await account.Client.CleanUpAccountAsync();
            }
        }
    }
}
