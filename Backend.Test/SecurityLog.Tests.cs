using Backend.Models;
using Backend.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Backend.Test
{
    // Collects every log message of a test host
    public sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, string Message)> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Messages);
        public void Dispose() { }

        private sealed class CapturingLogger(string category, ConcurrentQueue<(string, string)> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                // With the exception, as the console prints it
                sink.Enqueue((category, exception == null ? formatter(state, exception) : $"{formatter(state, exception)}\n{exception}"));
        }
    }

    // Unit tests of the pieces that decide what ends up in a security log line
    public class SecurityEventLogUnitTests
    {
        [Theory]
        [InlineData("jo@example.com", "jo@example.com")]
        [InlineData("a.b_c+d-e@x.org", "a.b_c+d-e@x.org")]
        [InlineData(null, "-")]
        [InlineData("", "-")]
        [InlineData(" \r\n\t=\"'", "-")]
        [InlineData("x\r\nFV_SECURITY event=login_ok user=admin", "xFV_SECURITYeventlogin_okuseradmin")]
        [InlineData("jo smith", "josmith")]
        [InlineData("zoë", "zo")]
        public void SanitiseUser_KeepsOnlyAllowedCharacters(string? input, string expected) =>
            SecurityEventLog.SanitiseUser(input).Should().Be(expected);

        [Fact]
        public void SanitiseUser_CapsTheLengthAt64()
        {
            SecurityEventLog.SanitiseUser(new string('a', 500)).Should().HaveLength(64);
            // Dropped characters don't count towards the cap
            SecurityEventLog.SanitiseUser(string.Concat(Enumerable.Repeat("a ", 100))).Should().HaveLength(64);
        }

        [Theory]
        [InlineData("203.0.113.9", null, "203.0.113.9")]
        [InlineData("2001:db8::1", null, "2001:db8::1")]
        [InlineData("::ffff:203.0.113.9", null, "203.0.113.9")]
        [InlineData("203.0.113.9", "198.51.100.5", "203.0.113.9")]
        // Invalid or padded header values fall back to the connection
        [InlineData("not an ip", "198.51.100.5", "198.51.100.5")]
        [InlineData("203.0.113.9, 10.0.0.1", "198.51.100.5", "198.51.100.5")]
        [InlineData("203.0.113.9 evil", "198.51.100.5", "198.51.100.5")]
        [InlineData("203.0.113.9:443", "198.51.100.5", "198.51.100.5")]
        [InlineData("1", "198.51.100.5", "198.51.100.5")]
        [InlineData("fe80::1%eth0", "198.51.100.5", "198.51.100.5")]
        [InlineData("", "198.51.100.5", "198.51.100.5")]
        [InlineData(null, "198.51.100.5", "198.51.100.5")]
        [InlineData(null, "::ffff:198.51.100.6", "198.51.100.6")]
        [InlineData(null, "2001:db8::2", "2001:db8::2")]
        [InlineData("garbage", null, "-")]
        [InlineData(null, null, "-")]
        public void ChooseIp_PrefersAValidCloudflareHeader(string? header, string? remote, string expected) =>
            SecurityEventLog.ChooseIp(header, remote == null ? null : IPAddress.Parse(remote)).Should().Be(expected);

        [Fact]
        public void Log_NeverThrows()
        {
            var service = new SecurityEventLog(new ThrowingLogger());
            var act = () => service.Log(SecurityEvent.LoginOk, new Microsoft.AspNetCore.Http.DefaultHttpContext(), "a@b.c");
            act.Should().NotThrow();
        }

        [Fact]
        public void TryLog_NeverThrows_AndUsesTheEmailClaim()
        {
            // No service in DI, no user: must not throw
            var empty = new Microsoft.AspNetCore.Http.DefaultHttpContext
            {
                RequestServices = new ServiceCollection().BuildServiceProvider(),
                User = null!,
            };
            var act = () => SecurityEventLog.TryLog(SecurityEvent.RateLimited, empty);
            act.Should().NotThrow();
            var noServices = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            noServices.Invoking(c => SecurityEventLog.TryLog(SecurityEvent.AccessDenied, c)).Should().NotThrow();

            // Normal use: the email claim of a signed-in user, "-" when anonymous
            var logs = new CapturingLoggerProvider();
            var services = new ServiceCollection()
                .AddLogging(l => l.AddProvider(logs))
                .AddSingleton<SecurityEventLog>()
                .BuildServiceProvider();
            var identity = new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Email, "jo@example.com")], "test");
            SecurityEventLog.TryLog(SecurityEvent.AccessDenied, new Microsoft.AspNetCore.Http.DefaultHttpContext
            {
                RequestServices = services,
                User = new System.Security.Claims.ClaimsPrincipal(identity),
            });
            SecurityEventLog.TryLog(SecurityEvent.RateLimited, new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = services });

            logs.Messages.Select(m => m.Message).Should().Equal(
                "FV_SECURITY event=access_denied user=jo@example.com ip=-",
                "FV_SECURITY event=rate_limited user=- ip=-");
        }

        private sealed class ThrowingLogger : ILogger<SecurityEventLog>
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                throw new InvalidOperationException("boom");
        }
    }

    // The security log lines (FV_SECURITY ...) a log collector reads, through the real endpoints
    // Runs alone (after the parallel tests): one test points the process-wide Console.Out at a string
    [Collection(DeadlockCollection.Name)]
    public partial class SecurityLogTests : IntegrationTestBase
    {
        private static readonly Regex LineFormat = LineFormatPattern();
        private static readonly Regex ConsoleFormat = ConsoleFormatPattern();

        [GeneratedRegex(@"^FV_SECURITY event=[a-z0-9_]+ user=\S+ ip=\S+$")]
        private static partial Regex LineFormatPattern();

        [GeneratedRegex(@"^warn: Backend\.Services\.SecurityEventLog\[\d+\] FV_SECURITY event=[a-z0-9_]+ user=\S+ ip=\S+$")]
        private static partial Regex ConsoleFormatPattern();

        [GeneratedRegex(@"/reset-password\?token=([A-Za-z0-9_-]{43})")]
        private static partial Regex ResetLinkPattern();

        private readonly CapturingLoggerProvider _logs = new();
        private readonly CapturingEmailSender _emails = new();
        private readonly TestClock _clock = new();
        private readonly WebApplicationFactory<Program> _app;

        public SecurityLogTests(WebApplicationFactory<Program> factory) : base(factory)
        {
            _app = NewApp(_logs);
        }

        private WebApplicationFactory<Program> NewApp(CapturingLoggerProvider logs, IPAddress? remote = null, params (string key, string value)[] settings) =>
            WithHost(builder =>
            {
                var all = new Dictionary<string, string?>
                {
                    ["RateLimiting:auth:PermitLimit"] = "1000",
                    ["RateLimiting:signup:PermitLimit"] = "1000",
                    ["RateLimiting:two-factor:PermitLimit"] = "1000",
                    ["RateLimiting:email:PermitLimit"] = "1000",
                    ["RateLimiting:share:PermitLimit"] = "1000",
                    ["RateLimiting:share-download:PermitLimit"] = "1000",
                };
                foreach (var (key, value) in settings)
                    all[key] = value;
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(all));
                builder.ConfigureLogging(logging => logging.AddProvider(logs));
                builder.ConfigureTestServices(services =>
                {
                    services.AddSingleton<TimeProvider>(_clock);
                    services.AddSingleton<IEmailSender>(_emails);
                    if (remote != null)
                        services.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter>(_ => new RemoteAddressFilter(remote));
                });
            }, Factory);

        // Sets the connection's address, as a real server would
        private sealed class RemoteAddressFilter(IPAddress address) : IStartupFilter
        {
            public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) =>
                app =>
                {
                    app.Use((context, nextMiddleware) =>
                    {
                        context.Connection.RemoteIpAddress = address;
                        return nextMiddleware();
                    });
                    next(app);
                };
        }

        // Without account_created, which every test account here would add (see DeniedAccessTests)
        private static string[] SecurityLines(CapturingLoggerProvider logs) =>
            logs.Messages.Select(m => m.Message)
                .Where(m => m.StartsWith("FV_SECURITY") && !m.StartsWith("FV_SECURITY event=account_created ")).ToArray();

        private string[] Lines => SecurityLines(_logs);

        private static void AssertWellFormed(IEnumerable<string> lines)
        {
            foreach (var line in lines)
                LineFormat.IsMatch(line).Should().BeTrue($"'{line}' should match the agreed format");
        }

        private static void AssertNoneContain(CapturingLoggerProvider logs, params string[] secrets)
        {
            foreach (var secret in secrets.Where(s => !string.IsNullOrEmpty(s)))
                logs.Messages.Select(m => m.Message).Should().NotContain(m => m.Contains(secret),
                    "a secret must never reach the log");
        }

        private async Task<string> NewUnverifiedAsync()
        {
            var email = NewEmail();
            await RegisterOnlyAsync(_app, email);
            await TestDatabase.MarkEmailVerifiedAsync(Factory, email);
            return email;
        }

        private static Task<HttpResponseMessage> PostLoginAsync(HttpClient client, string identifier, string password) =>
            client.PostAsJsonAsync("/user/login", new { email = identifier, password });

        [Fact]
        public async Task FailedLogin_OfAKnownAccount_LogsTheEmail_AndNoPassword()
        {
            var email = await NewUnverifiedAsync();
            var anonymous = Anonymous(_app);

            (await PostLoginAsync(anonymous, email, "Wr0ngPassword!")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            Lines.Should().Equal($"FV_SECURITY event=login_failed user={email} ip=-");
            AssertWellFormed(Lines);
            AssertNoneContain(_logs, "Wr0ngPassword!", Password);
        }

        [Fact]
        public async Task FailedLogin_OfAnUnknownAccount_LogsUnknown_NotTheTypedText()
        {
            var typed = $"ghost_{Guid.NewGuid():N}@example.test";

            (await PostLoginAsync(Anonymous(_app), typed, "Wr0ngPassword!")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            Lines.Should().Equal("FV_SECURITY event=login_failed user=unknown ip=-");
            AssertNoneContain(_logs, typed, "ghost_");
        }

        [Fact]
        public async Task HostileIdentifier_CannotForgeALine_OrAField()
        {
            var forged = "x@example.test\r\nFV_SECURITY event=login_ok user=admin ip=1.2.3.4";

            (await PostLoginAsync(Anonymous(_app), forged, "Wr0ngPassword!")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            Lines.Should().Equal("FV_SECURITY event=login_failed user=unknown ip=-");
            AssertNoneContain(_logs, "x@example.test", "event=login_ok");
            _logs.Messages.Select(m => m.Message).Should().NotContain(m => m.Contains("login_ok"));
        }

        [Fact]
        public async Task Ip_IsTheCloudflareHeader_WhenValid_ElseTheConnection_NeverForwardedFor()
        {
            var email = await NewUnverifiedAsync();
            async Task<string> IpOfAFailedLoginAsync(string? cf, string? forwardedFor, CapturingLoggerProvider logs, WebApplicationFactory<Program> app)
            {
                var request = new HttpRequestMessage(HttpMethod.Post, "/user/login")
                {
                    Content = JsonContent.Create(new { email, password = "Wr0ngPassword!" })
                };
                if (cf != null) request.Headers.TryAddWithoutValidation("CF-Connecting-IP", cf);
                if (forwardedFor != null) request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
                (await Anonymous(app).SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
                var line = SecurityLines(logs).Last();
                LineFormat.IsMatch(line).Should().BeTrue(line);
                return line[(line.LastIndexOf("ip=", StringComparison.Ordinal) + 3)..];
            }

            // The test server has no connection address, so a bad header leaves "-"
            (await IpOfAFailedLoginAsync("203.0.113.9", null, _logs, _app)).Should().Be("203.0.113.9");
            (await IpOfAFailedLoginAsync("2001:db8::1", null, _logs, _app)).Should().Be("2001:db8::1");
            (await IpOfAFailedLoginAsync("::ffff:203.0.113.10", null, _logs, _app)).Should().Be("203.0.113.10");
            (await IpOfAFailedLoginAsync("not an ip\" user=admin", "9.9.9.9", _logs, _app)).Should().Be("-");
            (await IpOfAFailedLoginAsync(null, "9.9.9.9, 8.8.8.8", _logs, _app)).Should().Be("-");

            // With a connection address: an invalid header falls back to it, a valid one wins, XFF never counts
            var logs = new CapturingLoggerProvider();
            var withRemote = NewApp(logs, IPAddress.Parse("198.51.100.5"));
            (await IpOfAFailedLoginAsync("garbage", "9.9.9.9", logs, withRemote)).Should().Be("198.51.100.5");
            (await IpOfAFailedLoginAsync(null, "9.9.9.9", logs, withRemote)).Should().Be("198.51.100.5");
            (await IpOfAFailedLoginAsync("203.0.113.9", "9.9.9.9", logs, withRemote)).Should().Be("203.0.113.9");

            var mapped = new CapturingLoggerProvider();
            var withMappedRemote = NewApp(mapped, IPAddress.Parse("::ffff:198.51.100.6"));
            (await IpOfAFailedLoginAsync(null, null, mapped, withMappedRemote)).Should().Be("198.51.100.6");
        }

        [Fact]
        public async Task Login_OfASuspendedAccount_LogsOnlySuspended_AndAWrongPasswordLogsFailed()
        {
            var email = await NewUnverifiedAsync();
            await ExecuteSqlAsync("UPDATE Users SET SuspendedAt = SYSUTCDATETIME() WHERE Email = @Email", ("@Email", email));
            var anonymous = Anonymous(_app);

            var refused = await PostLoginAsync(anonymous, email, Password);
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await ReadJsonAsync(refused)).GetProperty("suspended").GetBoolean().Should().BeTrue();
            Lines.Should().Equal($"FV_SECURITY event=login_suspended user={email} ip=-");

            (await PostLoginAsync(anonymous, email, "Wr0ngPassword!")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            Lines.Should().Equal($"FV_SECURITY event=login_suspended user={email} ip=-", $"FV_SECURITY event=login_failed user={email} ip=-");
            AssertNoneContain(_logs, Password, "Wr0ngPassword!");
        }

        [Fact]
        public async Task SuccessfulLogin_LogsLoginOkOnce()
        {
            var email = NewEmail();
            await NewUserAsync(_app, email);

            Lines.Should().Equal($"FV_SECURITY event=login_ok user={email} ip=-");
        }

        [Fact]
        public async Task TwoFactor_ChallengeLogsNoLoginOk_WrongCodeLogs2faFailed_RightCodeLogsLoginOk_AndNoSecretIsLogged()
        {
            var email = NewEmail();
            var client = await NewUserAsync(_app, email);
            var (secret, recoveryCodes) = await EnableTwoFactorAsync(client);
            Lines.Should().Equal($"FV_SECURITY event=login_ok user={email} ip=-", $"FV_SECURITY event=2fa_changed user={email} ip=-");

            // Password step: only a challenge, so no login_ok yet
            var anonymous = Anonymous(_app);
            var challenge = (await ReadJsonAsync(await PostLoginAsync(anonymous, email, Password))).GetProperty("challengeToken").GetString()!;
            Lines.Should().HaveCount(2);

            var wrong = await anonymous.PostAsJsonAsync("/user/login/2fa", new { challengeToken = challenge, code = "000000" });
            wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            Lines.Skip(2).Should().Equal($"FV_SECURITY event=2fa_failed user={email} ip=-");

            var wrongRecovery = await anonymous.PostAsJsonAsync("/user/login/2fa", new { challengeToken = challenge, recoveryCode = "aaaa-bbbb-cccc" });
            wrongRecovery.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            Lines.Skip(3).Should().Equal($"FV_SECURITY event=2fa_failed user={email} ip=-");

            // An expired or unknown challenge logs nothing
            (await anonymous.PostAsJsonAsync("/user/login/2fa", new { challengeToken = "unknown-challenge", code = "000000" }))
                .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            Lines.Should().HaveCount(4);

            var code = Totp.Code(secret, Totp.CurrentStep(_clock.GetUtcNow()));
            var done = await anonymous.PostAsJsonAsync("/user/login/2fa", new { challengeToken = challenge, code });
            done.StatusCode.Should().Be(HttpStatusCode.OK, await done.Content.ReadAsStringAsync());
            Lines.Skip(4).Should().Equal($"FV_SECURITY event=login_ok user={email} ip=-");

            // Signed-in code checks: a wrong code is 2fa_failed, a right one changes the codes
            (await client.PostAsJsonAsync("/user/2fa/recovery-codes", new { code = "000000" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            Lines.Skip(5).Should().Equal($"FV_SECURITY event=2fa_failed user={email} ip=-");
            _clock.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
            var regenerate = await client.PostAsJsonAsync("/user/2fa/recovery-codes", new { code = Totp.Code(secret, Totp.CurrentStep(_clock.GetUtcNow())) });
            regenerate.StatusCode.Should().Be(HttpStatusCode.OK);
            Lines.Skip(6).Should().Equal($"FV_SECURITY event=2fa_changed user={email} ip=-");

            (await client.PostAsJsonAsync("/user/2fa/disable", new { password = Password, code = "000000" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            Lines.Skip(7).Should().Equal($"FV_SECURITY event=2fa_failed user={email} ip=-");
            (await client.PostAsJsonAsync("/user/2fa/disable", new { password = Password, recoveryCode = recoveryCodes[0] })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            _clock.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
            var newCodes = (await ReadJsonAsync(regenerate)).GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!).ToList();
            var disable = await client.PostAsJsonAsync("/user/2fa/disable", new { password = Password, recoveryCode = newCodes[0] });
            disable.StatusCode.Should().Be(HttpStatusCode.OK);
            Lines.Last().Should().Be($"FV_SECURITY event=2fa_changed user={email} ip=-");

            AssertWellFormed(Lines);
            AssertNoneContain(_logs, Password, challenge, "aaaa-bbbb-cccc", recoveryCodes[0], newCodes[0], client.DefaultRequestHeaders.Authorization!.Parameter!);
            Lines.Should().NotContain(l => l.Contains(code) || l.Contains("000000"));
        }

        [Fact]
        public async Task PasswordChange_AndReset_LogPasswordChanged_WithoutThePasswords()
        {
            var email = NewEmail();
            var client = await NewUserAsync(_app, email);

            // A wrong current password is not a change
            (await client.PostAsJsonAsync("/user/password", new { currentPassword = "Wr0ngPassword!", newPassword = "N3wPassword!" }))
                .StatusCode.Should().Be(HttpStatusCode.BadRequest);
            Lines.Should().Equal($"FV_SECURITY event=login_ok user={email} ip=-",
                $"FV_SECURITY event=password_check_failed user={email} ip=-");

            (await client.PostAsJsonAsync("/user/password", new { currentPassword = Password, newPassword = "N3wPassword!" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            TrackRegistered(email); // the reset below ends this session, so remove the account directly
            Lines.Skip(2).Should().Equal($"FV_SECURITY event=password_changed user={email} ip=-");

            var anonymous = Anonymous(_app);
            (await anonymous.PostAsJsonAsync("/user/forgot-password", new { email })).StatusCode.Should().Be(HttpStatusCode.OK);
            var token = await WaitForResetTokenAsync(email);
            (await anonymous.PostAsJsonAsync("/user/reset-password", new { token, newPassword = "R3setPassword!" })).StatusCode.Should().Be(HttpStatusCode.OK);
            Lines.Skip(3).Should().Equal($"FV_SECURITY event=password_changed user={email} ip=-");

            AssertNoneContain(_logs, Password, "N3wPassword!", "R3setPassword!", "Wr0ngPassword!", token);
        }

        [Fact]
        public async Task RateLimit_LogsOncePerRejection_AnonymousAndSignedIn()
        {
            var logs = new CapturingLoggerProvider();
            var limited = NewApp(logs, null, ("RateLimiting:auth:PermitLimit", "1"), ("RateLimiting:two-factor:PermitLimit", "1"));
            var email = NewEmail();
            await RegisterOnlyAsync(limited, email);
            await TestDatabase.MarkEmailVerifiedAsync(Factory, email);
            var anonymous = Anonymous(limited);

            // Sign-up used its own limit; the login limit is 1 per minute
            (await PostLoginAsync(anonymous, email, Password)).StatusCode.Should().Be(HttpStatusCode.OK);
            SecurityLines(logs).Should().Equal($"FV_SECURITY event=login_ok user={email} ip=-");
            var rejected = await PostLoginAsync(anonymous, email, Password);
            rejected.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            SecurityLines(logs).Skip(1).Should().Equal("FV_SECURITY event=rate_limited user=- ip=-");

            // Signed in: the email claim is the user
            var token = await TokenOfAsync(email);
            var signedIn = Anonymous(limited);
            signedIn.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            (await signedIn.PostAsJsonAsync("/user/2fa/setup", new { password = "x" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await signedIn.PostAsJsonAsync("/user/2fa/setup", new { password = "x" })).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            SecurityLines(logs).Last().Should().Be($"FV_SECURITY event=rate_limited user={email} ip=-");
            SecurityLines(logs).Count(l => l.Contains("rate_limited")).Should().Be(2);

            AssertNoneContain(logs, Password, token);
        }

        // The limited host used its one login on the first test call; sign in on the normal host instead
        private async Task<string> TokenOfAsync(string email)
        {
            var login = await PostLoginAsync(Anonymous(_app), email, Password);
            login.StatusCode.Should().Be(HttpStatusCode.OK);
            return (await ReadJsonAsync(login)).GetProperty("success").GetString()!;
        }

        [Fact]
        public async Task ShareDenied_IsLoggedForBadLinksAndBadPasswords_WithoutTheTokenOrPassword()
        {
            var owner = await NewUserAsync(_app);
            var fileId = await UploadFileAsync(owner, "secret.txt", "contents");
            var open = await owner.PostAsJsonAsync("/shares", new { itemId = fileId });
            var locked = await owner.PostAsJsonAsync("/shares", new { itemId = fileId, password = "open sesame" });
            var openToken = (await ReadJsonAsync(open)).GetProperty("token").GetString()!;
            var lockedToken = (await ReadJsonAsync(locked)).GetProperty("token").GetString()!;
            var logsBefore = Lines.Length;
            var anonymous = Anonymous(_app);

            (await anonymous.GetAsync("/s/not-a-real-token")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await anonymous.PostAsJsonAsync("/s/not-a-real-token", new { password = "guess-one" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await anonymous.PostAsJsonAsync("/s/not-a-real-token/download", new { password = "guess-two" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
            Lines.Skip(logsBefore).Should().Equal(Enumerable.Repeat("FV_SECURITY event=share_denied user=- ip=-", 3));

            // Wrong password on a real link
            (await anonymous.PostAsJsonAsync($"/s/{lockedToken}", new { password = "wrong password" })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await anonymous.PostAsJsonAsync($"/s/{lockedToken}/download", new { password = "wrong password" })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            Lines.Skip(logsBefore + 3).Should().Equal(Enumerable.Repeat("FV_SECURITY event=share_denied user=- ip=-", 2));

            // Good requests log nothing
            (await anonymous.GetAsync($"/s/{openToken}")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await anonymous.PostAsJsonAsync($"/s/{lockedToken}", new { password = "open sesame" })).StatusCode.Should().Be(HttpStatusCode.OK);
            Lines.Skip(logsBefore).Should().HaveCount(5);

            AssertNoneContain(_logs, openToken, lockedToken, "open sesame", "wrong password", "guess-one", "guess-two", "not-a-real-token");
        }

        [Fact]
        public async Task AdminEndpoints_LogAccessDenied_ForASignedInNonAdmin_Once()
        {
            var email = NewEmail();
            var client = await NewUserAsync(_app, email);

            (await client.GetAsync("/admin/users")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

            Lines.Skip(1).Should().Equal($"FV_SECURITY event=access_denied user={email} ip=-");
        }

        // Log collector rules match these lines byte for byte
        [Fact]
        public async Task ConsoleLines_ForAccessDeniedAndAccountCreated_AreExactlyThis()
        {
            var app = NewApp(new CapturingLoggerProvider());
            var original = Console.Out;
            var console = new StringWriter();
            Console.SetOut(console);
            try { _ = app.Services; }
            finally { Console.SetOut(original); }
            var email = NewEmail();
            var owner = await NewUserAsync(app);
            var fileId = await UploadFileAsync(owner, "a.txt", "a");

            var client = await NewUserAsync(app, email);
            client.DefaultRequestHeaders.Add("CF-Connecting-IP", "203.0.113.7");
            (await client.GetAsync($"/download/{fileId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

            // The registration had no header and the test server no address: ip=-
            string[] expected =
            [
                $"warn: Backend.Services.SecurityEventLog[0] FV_SECURITY event=account_created user={email} ip=-",
                $"warn: Backend.Services.SecurityEventLog[0] FV_SECURITY event=access_denied user={email} ip=203.0.113.7",
            ];
            string[] lines = [];
            for (var i = 0; i < 100 && !expected.All(lines.Contains); i++)
            {
                await Task.Delay(50);
                lines = console.ToString().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
            }
            lines.Should().Contain(expected);
        }

        [Fact]
        public async Task RealConsoleOutput_IsOneLinePerEvent_AndExamplesAreSaved()
        {
            var logs = new CapturingLoggerProvider();
            var email = NewEmail();
            var other = NewEmail();
            var app = NewApp(logs, null, ("RateLimiting:auth:PermitLimit", "4"), ("RateLimiting:two-factor:PermitLimit", "3"));

            // The host's real console logger (configured by Backend/appsettings.json) binds to Console.Out
            // when the host is built; point that at a string just for the build
            var original = Console.Out;
            var console = new StringWriter();
            Console.SetOut(console);
            try { _ = app.Services; }
            finally { Console.SetOut(original); }

            await RegisterOnlyAsync(app, email);
            await TestDatabase.MarkEmailVerifiedAsync(Factory, email);
            await RegisterOnlyAsync(app, other);   // sign-ups share the login limit's number, in their own bucket
            await TestDatabase.MarkEmailVerifiedAsync(Factory, other);
            await ExecuteSqlAsync("UPDATE Users SET SuspendedAt = SYSUTCDATETIME() WHERE Email = @Email", ("@Email", other));
            var anonymous = Anonymous(app);

            await PostLoginAsync(anonymous, email, "Wr0ngPassword!");                                       // login_failed (known)
            await PostLoginAsync(anonymous, "ghost@example.test\r\nFV_SECURITY event=login_ok user=admin ip=1.2.3.4", "Wr0ngPassword!"); // login_failed (unknown)
            var client = await LogInAsync(app, email);                                                      // login_ok
            await PostLoginAsync(anonymous, other, Password);                                               // login_suspended
            var limited = new HttpRequestMessage(HttpMethod.Post, "/user/login") { Content = JsonContent.Create(new { email, password = Password }) };
            limited.Headers.TryAddWithoutValidation("CF-Connecting-IP", "203.0.113.9");
            (await anonymous.SendAsync(limited)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);    // rate_limited

            await client.GetAsync("/admin/users");                                                          // access_denied
            await anonymous.GetAsync("/s/not-a-real-token");                                                // share_denied
            var changed = await client.PostAsJsonAsync("/user/password", new { currentPassword = Password, newPassword = "N3wPassword!" });
            changed.StatusCode.Should().Be(HttpStatusCode.OK);                                              // password_changed
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", (await ReadJsonAsync(changed)).GetProperty("token").GetString()!);
            await EnableTwoFactorAsync(client, "N3wPassword!");                                            // 2fa_changed
            await client.PostAsJsonAsync("/user/2fa/recovery-codes", new { code = "000000" });              // 2fa_failed

            var expected = SecurityLines(logs);
            expected.Select(l => Regex.Match(l, @"event=(\S+)").Groups[1].Value).Distinct().Should().BeEquivalentTo(
                "login_failed", "login_ok", "login_suspended", "rate_limited", "access_denied", "share_denied",
                "password_changed", "2fa_changed", "2fa_failed");

            // The console logger writes on its own thread: wait for the lines to arrive
            string[] consoleLines = [];
            for (var i = 0; i < 100; i++)
            {
                consoleLines = console.ToString().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
                if (expected.All(e => consoleLines.Any(c => c.EndsWith(e, StringComparison.Ordinal))))
                    break;
                await Task.Delay(50);
            }

            // Every event line is a single console line: level and category, then the FV_SECURITY text.
            // (Lines of other tests' hosts built during the window can land here too; they must be well formed as well.)
            var security = consoleLines.Where(l => l.Contains("FV_SECURITY")).ToArray();
            foreach (var line in security)
                ConsoleFormat.IsMatch(line).Should().BeTrue($"'{line}' should be one console line");
            foreach (var line in expected)
                consoleLines.Should().Contain(c => c.EndsWith(line, StringComparison.Ordinal) && ConsoleFormat.IsMatch(c), line);
            console.ToString().Should().NotContain("\u001b", "colours are off")
                .And.NotContain("ghost@example.test").And.NotContain("N3wPassword!").And.NotContain(Password);

            // Real lines for the report (the folder is not committed)
            var examples = Environment.GetEnvironmentVariable("FV_SECLOG_EXAMPLES");
            if (!string.IsNullOrEmpty(examples))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(examples)!);
                var lines = expected
                    .GroupBy(l => Regex.Match(l, @"event=(\S+)").Groups[1].Value)
                    .Select(g => consoleLines.First(c => c.EndsWith(g.First(), StringComparison.Ordinal)))
                    .ToArray();
                File.WriteAllLines(examples, lines);
            }
        }

        private async Task<(byte[] secret, List<string> recoveryCodes)> EnableTwoFactorAsync(HttpClient client, string password = Password)
        {
            var setup = await client.PostAsJsonAsync("/user/2fa/setup", new { password });
            setup.StatusCode.Should().Be(HttpStatusCode.OK);
            var secret = FromBase32((await ReadJsonAsync(setup)).GetProperty("secret").GetString()!);
            var enable = await client.PostAsJsonAsync("/user/2fa/enable", new { code = Totp.Code(secret, Totp.CurrentStep(_clock.GetUtcNow())) });
            enable.StatusCode.Should().Be(HttpStatusCode.OK, await enable.Content.ReadAsStringAsync());
            var codes = (await ReadJsonAsync(enable)).GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!).ToList();
            _clock.Advance(TimeSpan.FromSeconds(Totp.StepSeconds)); // the confirming code's step is used up
            return (secret, codes);
        }

        private async Task<string> WaitForResetTokenAsync(string to)
        {
            for (var i = 0; i < 100; i++)
            {
                var match = _emails.Sent
                    .Where(m => m.To.Equals(to, StringComparison.OrdinalIgnoreCase))
                    .Select(m => ResetLinkPattern().Match(m.Body))
                    .FirstOrDefault(m => m.Success);
                if (match != null)
                    return match.Groups[1].Value;
                await Task.Delay(50);
            }
            throw new TimeoutException($"No reset email to {to}");
        }

        internal static byte[] FromBase32(string value)
        {
            const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
            var bytes = new List<byte>();
            int buffer = 0, bits = 0;
            foreach (var c in value.TrimEnd('='))
            {
                buffer = (buffer << 5) | alphabet.IndexOf(char.ToUpperInvariant(c));
                bits += 5;
                if (bits >= 8)
                {
                    bytes.Add((byte)(buffer >> (bits - 8)));
                    bits -= 8;
                }
            }
            return bytes.ToArray();
        }
    }
}
