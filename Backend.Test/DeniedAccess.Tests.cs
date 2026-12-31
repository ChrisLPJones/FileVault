using Backend.Routes;
using Backend.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Backend.Test
{
    // access_denied when a request names another account's item, and account_created
    public class DeniedAccessTests : IntegrationTestBase
    {
        private const string Ip = "203.0.113.7";

        private readonly CapturingLoggerProvider _logs = new();
        private readonly WebApplicationFactory<Program> _app;

        public DeniedAccessTests(WebApplicationFactory<Program> factory) : base(factory)
        {
            _app = NewApp(_logs);
        }

        private WebApplicationFactory<Program> NewApp(CapturingLoggerProvider logs, Action<IServiceCollection>? services = null,
            params (string key, string value)[] settings) =>
            WithHost(builder =>
            {
                builder.ConfigureLogging(logging => logging.AddProvider(logs));
                if (services != null)
                    builder.ConfigureTestServices(services);
            }, settings.Length == 0 ? Factory : WithSettings([("RateLimiting:signup:PermitLimit", "1000"), .. settings]));

        private sealed record Account(HttpClient Client, string Email);

        private async Task<Account> NewAccountAsync(WebApplicationFactory<Program>? app = null)
        {
            var email = NewEmail();
            var client = await NewUserAsync(app ?? _app, email);
            client.DefaultRequestHeaders.Add("CF-Connecting-IP", Ip);
            return new Account(client, email);
        }

        private string[] Lines => Events(_logs, "access_denied");

        private static string[] Events(CapturingLoggerProvider logs, string name) =>
            logs.Messages.Select(m => m.Message).Where(m => m.StartsWith($"FV_SECURITY event={name} ")).ToArray();

        private static string Line(string user) => $"FV_SECURITY event=access_denied user={user} ip={Ip}";

        private static async Task<(HttpStatusCode status, string body)> AnswerAsync(HttpResponseMessage response) =>
            (response.StatusCode, await response.Content.ReadAsStringAsync());

        // B's request with A's ID gets exactly the answer of the same request with an ID nobody has,
        // and only the first is logged, once
        private async Task AssertDeniedAsync(Account b, string what, string othersId, Func<string, Task<HttpResponseMessage>> send)
        {
            var before = Lines.Length;
            var missing = await AnswerAsync(await send(Guid.NewGuid().ToString()));
            Lines.Should().HaveCount(before, what + ": an ID nobody has is not logged");

            var others = await AnswerAsync(await send(othersId));

            others.Should().Be(missing, what);
            ((int)others.status).Should().BeOneOf([400, 404], what);
            Lines.Skip(before).Should().Equal([Line(b.Email)], what);
        }

        private static async Task<HttpResponseMessage> UploadFormAsync(HttpClient client, string parentId)
        {
            var form = new MultipartFormDataContent
            {
                { new ByteArrayContent("x"u8.ToArray()), "file", "b.txt" },
                { new StringContent(parentId), "parentId" }
            };
            return await client.PostAsync("/upload", form);
        }

        private static async Task<string> PostForIdAsync(HttpClient client, string url, object body, string property)
        {
            var response = await client.PostAsJsonAsync(url, body);
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            return (await ReadJsonAsync(response)).GetProperty(property).GetString()!;
        }

        private static async Task<string> ListingAsync(HttpClient client, string url = "/files") =>
            await (await client.GetAsync(url)).Content.ReadAsStringAsync();

        [Fact]
        public async Task EveryRouteWithAnId_RefusesAnothersLikeAMissingOne_AndLogsItOnce()
        {
            var a = await NewAccountAsync();
            var folder = await CreateFolderAsync(a.Client, "a-folder");
            var file = await UploadFileAsync(a.Client, "a-secret.png", "a's contents", folder);
            var binned = await UploadFileAsync(a.Client, "a-binned.txt", "gone");
            (await a.Client.DeleteAsync($"/delete/{binned}")).StatusCode.Should().Be(HttpStatusCode.OK);
            var share = await PostForIdAsync(a.Client, "/shares", new { itemId = file, password = "open sesame" }, "id");
            var session = (await ReadArrayAsync(await a.Client.GetAsync("/user/sessions")))[0].GetProperty("id").GetString()!;
            var before = (await ListingAsync(a.Client), await ListingAsync(a.Client, "/trash"), await ListingAsync(a.Client, "/shares"));

            var b = await NewAccountAsync();
            var own = await UploadFileAsync(b.Client, "b.txt", "b");
            var ownFolder = await CreateFolderAsync(b.Client, "b-folder");
            var c = b.Client;
            var logsBefore = _logs.Messages.Count;

            var cases = new (string what, string id, Func<string, Task<HttpResponseMessage>> send)[]
            {
                ("download", file, id => c.GetAsync($"/download/{id}")),
                ("thumbnail", file, id => c.GetAsync($"/files/{id}/thumbnail")),
                ("opened", file, id => c.PostAsync($"/files/{id}/opened", null)),
                ("favourite", file, id => c.PutAsync($"/files/{id}/favourite", null)),
                ("unfavourite", file, id => c.DeleteAsync($"/files/{id}/favourite")),
                ("zip", file, id => c.PostAsJsonAsync("/download/zip", new { ids = new[] { id } })),
                ("rename", file, id => c.PatchAsJsonAsync("/rename", new { id, newName = "taken.txt" })),
                ("move a source", file, id => c.PutAsJsonAsync("/move", new { sourceIds = new[] { id }, destinationId = ownFolder })),
                ("move into", folder, id => c.PutAsJsonAsync("/move", new { sourceIds = new[] { own }, destinationId = id })),
                ("copy a source", file, id => c.PostAsJsonAsync("/copy", new { sourceIds = new[] { id }, destinationId = ownFolder })),
                ("copy into", folder, id => c.PostAsJsonAsync("/copy", new { sourceIds = new[] { own }, destinationId = id })),
                ("delete", file, id => c.DeleteAsync($"/delete/{id}")),
                ("bulk delete", file, id => DeleteWithBodyAsync(c, "/delete", new { ids = new[] { id } })),
                ("new folder", folder, id => c.PostAsJsonAsync("/folder", new { name = "x", parentId = id })),
                ("upload", folder, id => UploadFormAsync(c, id)),
                ("start upload", folder, id => c.PostAsJsonAsync("/uploads", new { name = "x.bin", size = 1, parentId = id })),
                ("restore", binned, id => c.PostAsJsonAsync("/trash/restore", new { ids = new[] { id } })),
                ("purge", binned, id => c.DeleteAsync($"/trash/{id}")),
                ("share", file, id => c.PostAsJsonAsync("/shares", new { itemId = id })),
                ("share password", share, id => c.GetAsync($"/shares/{id}/password")),
                ("revoke share", share, id => c.DeleteAsync($"/shares/{id}")),
                ("sign out a session", session, id => c.DeleteAsync($"/user/sessions/{id}")),
            };
            foreach (var (what, id, send) in cases)
                await AssertDeniedAsync(b, what, id, send);

            (await ListingAsync(a.Client), await ListingAsync(a.Client, "/trash"), await ListingAsync(a.Client, "/shares"))
                .Should().Be(before, "nothing of A's changed");
            (await a.Client.GetStringAsync($"/download/{file}")).Should().Be("a's contents");
            // Nothing logged since B started names an item
            var written = _logs.Messages.Skip(logsBefore).Select(m => m.Message).Where(m => m.StartsWith("FV_SECURITY")).ToList();
            foreach (var secret in new[] { file, folder, binned, share, session, "a-secret", "a-folder", "a-binned" })
                written.Should().NotContain(m => m.Contains(secret));
        }

        [Fact]
        public async Task AnUnfinishedUpload_IsUntouchableByAnotherAccount_AndItsOwnerCanStillFinishIt()
        {
            var a = await NewAccountAsync();
            var content = new byte[ChunkedUploadService.ChunkSize + 10];
            Random.Shared.NextBytes(content);
            var upload = await PostForIdAsync(a.Client, "/uploads", new { name = "a.bin", size = content.Length }, "uploadId");
            Task<HttpResponseMessage> PutAsync(HttpClient client, string id, int index, byte[] bytes) =>
                client.PutAsync($"/uploads/{id}/chunks/{index}", new ByteArrayContent(bytes));
            (await PutAsync(a.Client, upload, 0, content[..ChunkedUploadService.ChunkSize])).StatusCode.Should().Be(HttpStatusCode.OK);

            var b = await NewAccountAsync();
            await AssertDeniedAsync(b, "view", upload, id => b.Client.GetAsync($"/uploads/{id}"));
            await AssertDeniedAsync(b, "send the missing chunk", upload, id => PutAsync(b.Client, id, 1, new byte[10]));
            await AssertDeniedAsync(b, "overwrite a chunk", upload, id => PutAsync(b.Client, id, 0, new byte[10]));
            await AssertDeniedAsync(b, "complete", upload, id => b.Client.PostAsync($"/uploads/{id}/complete", null));
            await AssertDeniedAsync(b, "cancel", upload, id => b.Client.DeleteAsync($"/uploads/{id}"));

            var status = await ReadJsonAsync(await a.Client.GetAsync($"/uploads/{upload}"));
            status.GetProperty("receivedChunks").EnumerateArray().Select(e => e.GetInt32()).Should().Equal(0);
            (await PutAsync(a.Client, upload, 1, content[ChunkedUploadService.ChunkSize..])).StatusCode.Should().Be(HttpStatusCode.OK);
            var done = await a.Client.PostAsync($"/uploads/{upload}/complete", null);
            done.StatusCode.Should().Be(HttpStatusCode.OK, await done.Content.ReadAsStringAsync());
            var fileId = (await ReadJsonAsync(done)).GetProperty("id").GetString()!;
            (await a.Client.GetByteArrayAsync($"/download/{fileId}")).Should().Equal(content);
        }

        [Fact]
        public async Task BulkRequests_NamingSeveralOfAnothersItems_LogOneLineEach()
        {
            var a = await NewAccountAsync();
            var others = new List<string>();
            for (var i = 0; i < 3; i++)
                others.Add(await UploadFileAsync(a.Client, $"a{i}.txt", "a"));
            var binned = new List<string>();
            for (var i = 0; i < 2; i++)
            {
                binned.Add(await UploadFileAsync(a.Client, $"bin{i}.txt", "a"));
                (await a.Client.DeleteAsync($"/delete/{binned[i]}")).StatusCode.Should().Be(HttpStatusCode.OK);
            }
            var b = await NewAccountAsync();
            var requests = new Func<Task<HttpResponseMessage>>[]
            {
                () => b.Client.PostAsJsonAsync("/download/zip", new { ids = others }),
                () => b.Client.PutAsJsonAsync("/move", new { sourceIds = others }),
                () => b.Client.PostAsJsonAsync("/copy", new { sourceIds = others }),
                () => DeleteWithBodyAsync(b.Client, "/delete", new { ids = others }),
                () => b.Client.PostAsJsonAsync("/trash/restore", new { ids = binned }),
                // Far past the 2100 parameters one query can take
                () => DeleteWithBodyAsync(b.Client, "/delete",
                    new { ids = Enumerable.Range(0, 3000).Select(_ => Guid.NewGuid().ToString()).Append(others[0]).ToArray() }),
            };

            for (var i = 0; i < requests.Length; i++)
            {
                (await requests[i]()).StatusCode.Should().Be(HttpStatusCode.NotFound);
                Lines.Should().Equal(Enumerable.Repeat(Line(b.Email), i + 1));
            }
        }

        [Fact]
        public async Task MissingItems_AndOnesOwnBinnedItems_AreNotLogged()
        {
            var b = await NewAccountAsync();
            var binned = await UploadFileAsync(b.Client, "old.txt", "x");
            (await b.Client.DeleteAsync($"/delete/{binned}")).StatusCode.Should().Be(HttpStatusCode.OK);
            var missing = Guid.NewGuid().ToString();

            foreach (var id in new[] { binned, missing, "not-an-id" })
            {
                (await b.Client.GetAsync($"/download/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
                (await b.Client.PutAsync($"/files/{id}/favourite", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
                (await b.Client.PatchAsJsonAsync("/rename", new { id, newName = "n.txt" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
                (await b.Client.DeleteAsync($"/delete/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
                (await b.Client.PostAsJsonAsync("/download/zip", new { ids = new[] { id } })).StatusCode.Should().Be(HttpStatusCode.NotFound);
                (await b.Client.PostAsJsonAsync("/folder", new { name = "x", parentId = id })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await b.Client.PutAsJsonAsync("/move", new { sourceIds = new[] { id } })).StatusCode.Should().Be(HttpStatusCode.NotFound);
            }

            Lines.Should().BeEmpty();
        }

        [Fact]
        public async Task BulkDelete_IsAllOrNothing_AndSkipsOnesOwnBinnedItems()
        {
            var a = await NewAccountAsync();
            var others = await UploadFileAsync(a.Client, "a.txt", "a");
            var b = await NewAccountAsync();
            var folder = await CreateFolderAsync(b.Client, "f");
            var child = await UploadFileAsync(b.Client, "child.txt", "c", folder);
            var file = await UploadFileAsync(b.Client, "b.txt", "b");
            var binned = await UploadFileAsync(b.Client, "old.txt", "o");
            (await b.Client.DeleteAsync($"/delete/{binned}")).StatusCode.Should().Be(HttpStatusCode.OK);
            var before = await ListingAsync(b.Client);

            foreach (var bad in new[] { others, Guid.NewGuid().ToString(), "not-an-id", "", new string('x', 200) })
            {
                var refused = await DeleteWithBodyAsync(b.Client, "/delete", new { ids = new[] { file, bad } });
                refused.StatusCode.Should().Be(HttpStatusCode.NotFound, bad);
                (await ReadJsonAsync(refused)).GetProperty("error").GetString().Should().Be("File not found.");
                (await ListingAsync(b.Client)).Should().Be(before, "nothing is deleted");
            }
            Lines.Should().Equal(Line(b.Email));
            (await a.Client.GetStringAsync($"/download/{others}")).Should().Be("a");

            // A child after its folder, and one binned before, are skipped
            var deleted = await DeleteWithBodyAsync(b.Client, "/delete", new { ids = new[] { folder, child, binned, file } });
            deleted.StatusCode.Should().Be(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync());
            (await ListFilesAsync(b.Client)).Select(Id).Should().NotContain([folder, child, file]);
            Lines.Should().HaveCount(1);
        }

        [Fact]
        public async Task BulkDelete_WithTextThatIsNotAnId_DeletesNothing_AndStillLogsAnothersIdOnce()
        {
            var a = await NewAccountAsync();
            var others = await UploadFileAsync(a.Client, "a.txt", "a");
            var b = await NewAccountAsync();
            var own = await UploadFileAsync(b.Client, "b.txt", "b");
            var before = await ListingAsync(b.Client);
            var longText = Enumerable.Repeat(new string('<', 100_000), 5).ToArray();

            async Task RefusedAsync(object ids)
            {
                var refused = await DeleteWithBodyAsync(b.Client, "/delete", new { ids });
                refused.StatusCode.Should().Be(HttpStatusCode.NotFound);
                (await ReadJsonAsync(refused)).GetProperty("error").GetString().Should().Be("File not found.");
                (await ListingAsync(b.Client)).Should().Be(before, "nothing is deleted");
            }

            await RefusedAsync(longText);
            await RefusedAsync(longText.Append(own).ToArray());
            await RefusedAsync(longText[0]);
            foreach (var spelling in new[] { $"{{{own}}}", $" {own} ", own.Replace("-", "") })
                await RefusedAsync(new[] { spelling });
            Lines.Should().BeEmpty();

            await RefusedAsync(longText.Append(others).Append(own).ToArray());
            Lines.Should().Equal(Line(b.Email));

            var deleted = await DeleteWithBodyAsync(b.Client, "/delete", new { ids = new[] { own.ToUpperInvariant(), own } });
            deleted.StatusCode.Should().Be(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync());
            (await ListFilesAsync(b.Client)).Select(Id).Should().NotContain(own);
            (await a.Client.GetStringAsync($"/download/{others}")).Should().Be("a");
        }

        private sealed class FailingCheck(DatabaseServices db) : OtherAccountCheck(db)
        {
            public override Task<bool> BelongsToAnotherAsync(OwnedKind kind, IReadOnlyCollection<Guid> ids, string userId) =>
                throw new InvalidOperationException("the lookup failed");
        }

        [Fact]
        public async Task AFailingLookup_LeavesTheAnswerAsItWas()
        {
            var logs = new CapturingLoggerProvider();
            var app = NewApp(logs, services => services.Replace(ServiceDescriptor.Scoped<OtherAccountCheck, FailingCheck>()));
            var a = await NewAccountAsync();
            var file = await UploadFileAsync(a.Client, "a.txt", "a");
            var b = await NewAccountAsync(app);

            var others = await AnswerAsync(await b.Client.GetAsync($"/download/{file}"));
            var missing = await AnswerAsync(await b.Client.GetAsync($"/download/{Guid.NewGuid()}"));

            others.status.Should().Be(HttpStatusCode.NotFound);
            others.Should().Be(missing);
            Events(logs, "access_denied").Should().BeEmpty();
            logs.Messages.Select(m => m.Message).Should().Contain(
                "Could not check a refused request for another account's items (InvalidOperationException)");
        }

        private static object Registration(string email, string password = Password) =>
            new { firstName = "Core", lastName = "Tester", email, password };

        [Fact]
        public async Task AccountCreated_IsLoggedOncePerRealRegistration_AndTheAnswerDoesNotChange()
        {
            var client = Anonymous(_app);
            client.DefaultRequestHeaders.Add("CF-Connecting-IP", Ip);
            var email = NewEmail();
            TrackRegistered(email);

            var created = await AnswerAsync(await client.PostAsJsonAsync("/user/register", Registration(email)));
            var taken = await AnswerAsync(await client.PostAsJsonAsync("/user/register", Registration(email.ToUpperInvariant())));
            (await client.PostAsJsonAsync("/user/register", Registration(NewEmail(), "short"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

            created.status.Should().Be(HttpStatusCode.OK);
            taken.Should().Be(created);
            Events(_logs, "account_created").Should().Equal($"FV_SECURITY event=account_created user={email} ip={Ip}");
        }

        [Fact]
        public async Task AccountCreated_IsNotLoggedWhileSignUpsArePaused()
        {
            await NewUserAsync(); // at least one account in the last hour
            var logs = new CapturingLoggerProvider();
            var app = NewApp(logs, settings: [("App:Mode", "hosted"), ("Hosted:MaxSignupsPerHour", "1")]);

            var paused = await Anonymous(app).PostAsJsonAsync("/user/register", Registration(NewEmail()));

            paused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            Events(logs, "account_created").Should().BeEmpty();
        }

        [Fact]
        public async Task AccountCreated_ForAnAdministratorsNewAccount_NamesItWithTheAdministratorsIp()
        {
            var admin = await NewAccountAsync();
            var adminId = (await TestDatabase.ScalarAsync(Factory, "SELECT Id FROM Users WHERE Email = @Email", ("@Email", admin.Email)))!.ToString()!;
            await TestDatabase.SetAdminAsync(Factory, adminId, true);
            var email = NewEmail();
            TrackRegistered(email);
            var before = Events(_logs, "account_created").Length;
            var request = new { firstName = "Core", lastName = "Tester", email, password = Password };

            var created = await admin.Client.PostAsJsonAsync("/admin/users", request);
            created.StatusCode.Should().Be(HttpStatusCode.OK, await created.Content.ReadAsStringAsync());
            (await admin.Client.PostAsJsonAsync("/admin/users", request)).StatusCode.Should().Be(HttpStatusCode.Conflict);

            Events(_logs, "account_created").Skip(before).Should().Equal($"FV_SECURITY event=account_created user={email} ip={Ip}");
            await TestDatabase.SetAdminAsync(Factory, adminId, false);
        }
    }
}
