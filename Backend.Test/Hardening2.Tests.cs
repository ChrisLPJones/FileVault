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
            kestrel.UseKestrel(0);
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
                ("RateLimiting:confirm-failures:PermitLimit", "3"))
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

        [Fact]
        public async Task TwoFactorSignIn_LocksAfterTooManyWrongCodes_ExceptFromTheOwnersAddress()
        {
            var (email, client) = await UserAsync();
            var setup = await ReadJsonAsync(await client.PostAsJsonAsync("/user/2fa/setup", new { password = Password }));
            var secret = FromBase32(setup.GetProperty("secret").GetString()!);
            (await client.PostAsJsonAsync("/user/2fa/enable", new { code = Totp.Code(secret, Totp.CurrentStep(DateTimeOffset.UtcNow)) }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            await ExecuteSqlAsync("UPDATE Users SET LastLoginIp = @Ip WHERE Email = @Email", ("@Ip", Home), ("@Email", email));

            async Task<HttpResponseMessage> CodeAsync(string ip)
            {
                var challenge = await ReadJsonAsync(await SignInAsync(email, Password, ip));
                return await FromAsync(Anonymous(_app), HttpMethod.Post, "/user/login/2fa", ip,
                    new { challengeToken = challenge.GetProperty("challengeToken").GetString(), recoveryCode = "aaaa-bbbb-cccc" });
            }

            for (var i = 0; i < 3; i++)
                (await CodeAsync(Stranger)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            var locked = await CodeAsync(Stranger);
            locked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            locked.Headers.RetryAfter.Should().NotBeNull();
            (await CodeAsync(Home)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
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
        public void ALimitOfZero_StopsTheApiStarting(string policy)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { [$"RateLimiting:{policy}:PermitLimit"] = "0" }).Build();

            var check = () => SignupRateLimit.Validate(config, hosted: false);

            check.Should().Throw<InvalidOperationException>().WithMessage($"*RateLimiting:{policy}:PermitLimit*");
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

            public async Task SendAsync(EmailMessage message, CancellationToken ct = default)
            {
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
    }
}
