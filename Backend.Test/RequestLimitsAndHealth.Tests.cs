using Backend.Models;
using Backend.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Backend.Test
{
    // Request body limits. The in-memory test server doesn't apply them, so these run on Kestrel.
    public class RequestBodyLimitTests(WebApplicationFactory<Program> factory) : IntegrationTestBase(factory)
    {
        private const int Megabyte = 1024 * 1024;

        private async Task<(HttpClient Real, HttpClient InMemory)> ClientsAsync(params (string key, string value)[] settings)
        {
            var inMemory = await NewUserAsync();
            var kestrel = WithHost(builder =>
            {
                foreach (var (key, value) in settings)
                    builder.UseSetting(key, value);
            }, Factory);
            kestrel.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var real = kestrel.CreateClient();
            real.DefaultRequestHeaders.Authorization = inMemory.DefaultRequestHeaders.Authorization;
            // So a refused body isn't still being written when the answer arrives
            real.DefaultRequestHeaders.ExpectContinue = true;
            return (real, inMemory);
        }

        private static StringContent Json(int length) =>
            new($"{{\"email\":\"{new string('a', length)}\"}}", Encoding.UTF8, "application/json");

        private static MultipartFormDataContent Form(string field, string fileName, byte[] bytes)
        {
            var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(bytes), field, fileName);
            return form;
        }

        [Theory]
        [InlineData("POST", "/user/login")]     // body read by the route
        [InlineData("POST", "/user/register")]
        [InlineData("PATCH", "/rename")]        // body bound to a parameter
        [InlineData("POST", "/folder")]
        [InlineData("POST", "/shares")]
        public async Task ABodyOverOneMegabyte_IsRefusedWith413(string method, string url)
        {
            var (real, _) = await ClientsAsync();

            var response = await real.SendAsync(new HttpRequestMessage(new HttpMethod(method), url) { Content = Json(Megabyte + 1) });

            response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
            (await response.Content.ReadAsStringAsync()).Should().NotContain("Exception").And.NotContain(" at ");
        }

        [Theory]
        [InlineData("/user/login")] // body read by the route
        [InlineData("/folder")]     // body bound to a parameter
        public async Task ABodyOverTheLimit_IsNotLoggedAsAFailure(string url)
        {
            var logs = new CapturingLoggerProvider();
            var inMemory = await NewUserAsync();
            var kestrel = WithHost(builder => builder.ConfigureTestServices(s => s.AddSingleton<ILoggerProvider>(logs)), Factory);
            kestrel.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var real = kestrel.CreateClient();
            real.DefaultRequestHeaders.Authorization = inMemory.DefaultRequestHeaders.Authorization;
            real.DefaultRequestHeaders.ExpectContinue = true;

            var response = await real.PostAsync(url, Json(Megabyte + 1));

            response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
            logs.Messages.Should().NotContain(m => m.Category.Contains("ExceptionHandlerMiddleware"));
            logs.Messages.Should().NotContain(m => m.Message.StartsWith("Unhandled error"));
        }

        [Fact]
        public async Task AnUploadAtTheConfiguredMaximum_Works_AndALargerOneIsRefused()
        {
            var (real, _) = await ClientsAsync(("Storage:MaxUploadBytes", (3 * Megabyte).ToString()));

            var atMaximum = await real.PostAsync("/upload", Form("file", "max.bin", new byte[3 * Megabyte]));
            atMaximum.StatusCode.Should().Be(HttpStatusCode.OK, await atMaximum.Content.ReadAsStringAsync());

            var over = await real.PostAsync("/upload", Form("file", "over.bin", new byte[4 * Megabyte + 1]));
            over.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        }

        [Fact]
        public async Task AProfilePictureUpToItsOwnLimit_Works()
        {
            var (real, _) = await ClientsAsync();
            var png = new byte[(int)AvatarService.MaxBytes];
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(png, 0);

            var response = await real.PutAsync("/user/avatar", Form("avatar", "me.png", png));
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

            var over = await real.PutAsync("/user/avatar", Form("avatar", "me.png", new byte[4 * Megabyte]));
            over.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        }

        [Fact]
        public async Task AWholeUploadChunk_IsAccepted()
        {
            var (real, _) = await ClientsAsync();
            var started = await real.PostAsJsonAsync("/uploads", new { name = "chunked.bin", size = ChunkedUploadService.ChunkSize });
            started.StatusCode.Should().Be(HttpStatusCode.OK, await started.Content.ReadAsStringAsync());
            var id = (await ReadJsonAsync(started)).GetProperty("uploadId").GetString();

            var chunk = new ByteArrayContent(new byte[ChunkedUploadService.ChunkSize]);
            chunk.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            var put = await real.PutAsync($"/uploads/{id}/chunks/0", chunk);

            put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        }

        // The listing is written row by row; it must read exactly like the list serialised in one go
        [Fact]
        public async Task TheFileList_IsTheSameJsonAsBefore()
        {
            var client = await NewUserAsync();
            await UploadFileAsync(client, "é & b+'.txt", "x");

            var response = await client.GetAsync("/files");

            response.Content.Headers.ContentType!.ToString().Should().Be("application/json; charset=utf-8");
            var body = await response.Content.ReadAsStringAsync();
            var options = Factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()
                .Value.SerializerOptions;
            body.Should().Be(JsonSerializer.Serialize(JsonSerializer.Deserialize<List<FileModel>>(body, options), options));
            body.Should().StartWith("[{\"_id\":");
        }
    }

    public class HealthTests(WebApplicationFactory<Program> factory) : IntegrationTestBase(factory)
    {
        private sealed class CountingHealth(IConfiguration config) : DatabaseHealth(config, NullLogger<DatabaseHealth>.Instance)
        {
            public int Queries;
            public bool Fails;

            protected override Task QueryAsync(CancellationToken ct)
            {
                Interlocked.Increment(ref Queries);
                return Fails ? Task.FromException(new TimeoutException("down")) : Task.CompletedTask;
            }
        }

        private WebApplicationFactory<Program> With(CountingHealth health) =>
            WithHost(builder => builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DatabaseHealth>();
                services.AddSingleton<DatabaseHealth>(health);
            }), Factory);

        private static CountingHealth Fake(bool fails = false) => new(new ConfigurationBuilder().Build()) { Fails = fails };

        [Fact]
        public async Task Health_Is200_WhenTheDatabaseAnswers_AndSaysNothingElse()
        {
            var response = await Anonymous().GetAsync("/health");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await response.Content.ReadAsStringAsync()).Should().Be("{\"success\":\"Healthy\"}");
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
        }

        [Fact]
        public async Task Health_Is503_WhenTheDatabaseDoesNot_AndManyCallsMakeOneQuery()
        {
            var health = Fake(fails: true);
            var client = Anonymous(With(health));

            var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => client.GetAsync("/health")));

            responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.ServiceUnavailable);
            (await responses[0].Content.ReadAsStringAsync()).Should().Be("{\"error\":\"Unavailable\"}");
            health.Queries.Should().Be(1);
        }

        [Fact]
        public async Task TheDatabaseCheck_FailsForADatabaseItCannotOpen()
        {
            var missing = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(TestEnvironment.ConnectionString)
            {
                InitialCatalog = "FvTest_missing_" + Guid.NewGuid().ToString("N")
            }.ConnectionString;
            var health = new DatabaseHealth(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = missing
            }).Build(), NullLogger<DatabaseHealth>.Instance);

            (await health.IsHealthyAsync()).Should().BeFalse();
        }

        // The compose files' health check, run as written (the image has bash but no curl)
        [Theory]
        [InlineData("docker-compose.yml", false)]
        [InlineData("deploy/docker-compose.yml", false)]
        [InlineData("docker-compose.yml", true)]
        public async Task TheComposeHealthCheck_FollowsTheHealthEndpoint(string file, bool broken)
        {
            if (OperatingSystem.IsWindows())
                return;
            var kestrel = With(Fake(broken));
            kestrel.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
            using var client = kestrel.CreateClient();
            var compose = await File.ReadAllTextAsync(Path.Combine(TestEnvironment.RepositoryRoot, file));
            var test = Regex.Match(compose, @"test: (\[""CMD"", ""bash"".*\])").Groups[1].Value;
            var command = JsonSerializer.Deserialize<string[]>(test)![3].Replace("/8080", $"/{client.BaseAddress!.Port}");

            var start = new ProcessStartInfo("bash");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(command);
            using var bash = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await bash.WaitForExitAsync(timeout.Token);

            bash.ExitCode.Should().Be(broken ? 1 : 0);
        }
    }
}
