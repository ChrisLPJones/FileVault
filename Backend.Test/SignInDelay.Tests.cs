using Backend.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;

namespace Backend.Test
{
    // The wait after wrong passwords and codes at sign-in, and the remembered browsers that keep
    // their own count. Time is moved with a test clock.
    public class SignInDelayTests : HardeningTestBase
    {
        private const string Wrong = "Wr0ngPassword";

        private readonly TestClock _clock = new();
        private readonly CapturingLoggerProvider _logs = new();
        private readonly CapturingEmailSender _emails = new();
        private readonly WebApplicationFactory<Program> _app;
        // Values that must never reach a log
        private readonly List<string> _secrets = [Wrong, Password];

        public SignInDelayTests(WebApplicationFactory<Program> factory)
            : base(factory)
        {
            _app = WithHost(builder => builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(_clock);
                services.AddSingleton<ILoggerProvider>(_logs);
                services.AddSingleton<IEmailSender>(_emails);
            }), Factory);
        }

        // A browser that has never been here: no cookies are kept
        private HttpClient Stranger() => _app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        private static Task<HttpResponseMessage> SignInAsync(HttpClient client, string email, string password, string? cookie = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/user/login") { Content = JsonContent.Create(new { email, password }) };
            if (cookie != null)
                request.Headers.Add("Cookie", cookie);
            return client.SendAsync(request);
        }

        private List<string> SecurityLines() =>
            _logs.Messages.Where(m => m.Message.StartsWith("FV_SECURITY", StringComparison.Ordinal)).Select(m => m.Message).ToList();

        private static int RetrySeconds(HttpResponseMessage response) => (int)response.Headers.RetryAfter!.Delta!.Value.TotalSeconds;

        private static async Task<string> ErrorOfAsync(HttpResponseMessage response) =>
            (await ReadJsonAsync(response)).GetProperty("error").GetString()!;

        private async Task<string> AccountAsync()
        {
            var email = NewEmail();
            await NewUserAsync(_app, email);
            return email;
        }

        private async Task WrongTimesAsync(HttpClient client, string email, int times, string? cookie = null)
        {
            for (var i = 0; i < times; i++)
                (await SignInAsync(client, email, Wrong, cookie)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        private static string BrowserCookieOf(HttpResponseMessage response) =>
            response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("fv_browser=", StringComparison.Ordinal)).Split(';')[0];

        private async Task<string> RememberedAsync(string email, string? cookie = null)
        {
            var response = await SignInAsync(Stranger(), email, Password, cookie);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var issued = BrowserCookieOf(response);
            _secrets.Add(issued["fv_browser=".Length..]);
            return issued;
        }

        private void AssertNoSecretsLogged()
        {
            var all = string.Join("\n", _logs.Messages.Select(m => m.Message));
            foreach (var secret in _secrets)
            {
                all.Should().NotContain(secret);
                all.Should().NotContain(Uri.EscapeDataString(secret));
            }
        }

        [Fact]
        public async Task EachWrongPasswordAfterTheFourth_MakesTheNextTryWaitLonger_UpTo15Minutes()
        {
            var email = await AccountAsync();
            var stranger = Stranger();
            await WrongTimesAsync(stranger, email, 4);

            var attempts = 4;
            foreach (var (seconds, time) in new[] { (30, "less than a minute"), (60, "1 minute"), (120, "2 minutes"), (240, "4 minutes"),
                         (480, "8 minutes"), (900, "15 minutes"), (900, "15 minutes"), (900, "15 minutes") })
            {
                await WrongTimesAsync(stranger, email, 1);
                attempts++;

                var refused = await SignInAsync(stranger, email, Password);
                refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, $"after {attempts} wrong passwords");
                RetrySeconds(refused).Should().Be(seconds);
                (await ErrorOfAsync(refused)).Should().Be($"Too many attempts. Try again in {time}.");

                // Tries during the wait don't lengthen it
                _clock.Advance(TimeSpan.FromSeconds(seconds - 1));
                var still = await SignInAsync(stranger, email, Wrong);
                still.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
                RetrySeconds(still).Should().Be(1);
                _clock.Advance(TimeSpan.FromSeconds(1));
            }

            (await SignInAsync(stranger, email, Password)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task TheLogLines_AreOnePerFailure_OnePerRefusal_AndOnePerWaitStarted()
        {
            var email = await AccountAsync();
            var stranger = Stranger();
            _logs.Messages.Clear();
            await WrongTimesAsync(stranger, email, 5);
            await SignInAsync(stranger, email, Wrong);
            _clock.Advance(TimeSpan.FromSeconds(30));
            await WrongTimesAsync(stranger, email, 1);

            var failed = $"FV_SECURITY event=login_failed user={email} ip=-";
            var delayed = $"FV_SECURITY event=login_delayed user={email} ip=-";
            SecurityLines().Should().Equal(failed, failed, failed, failed, failed, delayed,
                $"FV_SECURITY event=rate_limited user={email} ip=-", failed, delayed);
            AssertNoSecretsLogged();
        }

        [Fact]
        public async Task ASuccess_OrADayWithoutAFailure_StartsTheCountOver()
        {
            var email = await AccountAsync();
            var stranger = Stranger();

            await WrongTimesAsync(stranger, email, 5);
            _clock.Advance(TimeSpan.FromSeconds(30));
            (await SignInAsync(stranger, email, Password)).StatusCode.Should().Be(HttpStatusCode.OK);
            await WrongTimesAsync(stranger, email, 4);
            (await SignInAsync(stranger, email, Password)).StatusCode.Should().Be(HttpStatusCode.OK);

            await WrongTimesAsync(stranger, email, 5);
            _clock.Advance(TimeSpan.FromHours(24));
            await WrongTimesAsync(stranger, email, 4);

            // Just short of a day the count is still there: this is the fifth
            _clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromMinutes(1));
            await WrongTimesAsync(stranger, email, 1);
            RetrySeconds(await SignInAsync(stranger, email, Password)).Should().Be(30);
        }

        [Fact]
        public async Task ParallelTries_CannotGetPastTheWait()
        {
            var email = await AccountAsync();

            var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => SignInAsync(Stranger(), email, Wrong)));

            responses.Count(r => r.StatusCode == HttpStatusCode.Unauthorized).Should().Be(5);
            responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests).Should().Be(15);
        }

        private static async Task<string> WithoutDateAsync(HttpResponseMessage response) =>
            $"{(int)response.StatusCode}\n" +
            string.Join('\n', response.Headers.Concat(response.Content.Headers).Where(h => h.Key != "Date")
                .Select(h => $"{h.Key}: {string.Join(',', h.Value)}").Order()) +
            "\n" + await response.Content.ReadAsStringAsync();

        [Fact]
        public async Task RealMadeUpUnconfirmedAndSuspendedAddresses_AreAnsweredTheSame()
        {
            var real = await AccountAsync();
            var suspended = await AccountAsync();
            await ExecuteSqlAsync("UPDATE Users SET SuspendedAt = SYSUTCDATETIME() WHERE Email = @Email", ("@Email", suspended));
            var unconfirmed = NewEmail();
            await RegisterOnlyAsync(_app, unconfirmed);

            async Task<List<string>> AnswersAsync(string email, string password)
            {
                var answers = new List<string>();
                foreach (var wait in new[] { 0, 0, 0, 0, 0, 0, 30, 0, 60, 0 })
                {
                    _clock.Advance(TimeSpan.FromSeconds(wait));
                    answers.Add(await WithoutDateAsync(await SignInAsync(Stranger(), email, password)));
                }
                return answers;
            }

            var madeUp = await AnswersAsync(NewEmail(), Wrong);
            madeUp[5].Should().StartWith("429").And.Contain("Retry-After: 30");
            (await AnswersAsync(real, Wrong)).Should().Equal(madeUp);
            (await AnswersAsync(suspended, Wrong)).Should().Equal(madeUp);
            (await AnswersAsync(unconfirmed, Wrong)).Should().Equal(madeUp);
            // The right password of an unconfirmed address is a failure like any other
            _clock.Advance(TimeSpan.FromHours(24));
            (await AnswersAsync(unconfirmed, Password)).Should().Equal(madeUp);
        }

        [Fact]
        public async Task ARememberedBrowser_GetsInDuringAnAttack_AndHasItsOwnSteps()
        {
            var email = await AccountAsync();
            var cookie = await RememberedAsync(email);
            var stranger = Stranger();
            await WrongTimesAsync(stranger, email, 5);
            (await SignInAsync(stranger, email, Password)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

            (await SignInAsync(Stranger(), email, Password, cookie)).StatusCode.Should().Be(HttpStatusCode.OK);
            // The cookie alone is nothing without the password, and its count has the same steps
            await WrongTimesAsync(Stranger(), email, 5, cookie);
            var refused = await SignInAsync(Stranger(), email, Password, cookie);
            refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            RetrySeconds(refused).Should().Be(30);
            AssertNoSecretsLogged();
        }

        [Fact]
        public async Task TheCookie_IsHttpOnly_StrictAndKeptTo_UserRoutes_For180Days_AndSecureOverHttps()
        {
            var email = await AccountAsync();
            var https = _app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, BaseAddress = new Uri("https://localhost") });

            var response = await SignInAsync(https, email, Password);

            var header = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("fv_browser=", StringComparison.Ordinal));
            header.ToLowerInvariant().Should().Contain("httponly").And.Contain("samesite=strict").And.Contain("path=/user").And.Contain("; secure");
            var expires = DateTimeOffset.Parse(Regex.Match(header, "expires=([^;]+)").Groups[1].Value);
            expires.Should().BeCloseTo(_clock.GetUtcNow().AddDays(180), TimeSpan.FromMinutes(1));
        }

        [Theory]
        [InlineData("forged")]
        [InlineData("altered")]
        [InlineData("expired")]
        [InlineData("another account's")]
        [InlineData("from before a password change")]
        [InlineData("not base64")]
        [InlineData("truncated")]
        public async Task ACookieThatIsNoGood_CountsAsNoCookie(string kind)
        {
            var client = NewEmail();
            var owner = await NewUserAsync(_app, client);
            var cookie = await RememberedAsync(client);
            switch (kind)
            {
                case "forged":
                    cookie = "fv_browser=" + Convert.ToBase64String(new byte[76]);
                    break;
                case "altered":
                    var value = Uri.UnescapeDataString(cookie["fv_browser=".Length..]).ToCharArray();
                    value[20] = value[20] == 'A' ? 'B' : 'A';
                    cookie = "fv_browser=" + Uri.EscapeDataString(new string(value));
                    break;
                case "not base64":
                    cookie = "fv_browser=*not*base64*";
                    break;
                case "truncated":
                    cookie = cookie[..(cookie.Length / 2)];
                    break;
                case "expired":
                    _clock.Advance(TimeSpan.FromDays(181));
                    break;
                case "another account's":
                    cookie = await RememberedAsync(await AccountAsync());
                    break;
                default:
                    // The change is stamped with the real time, the cookie with the test clock's start
                    await Task.Delay(50);
                    await ExecuteSqlAsync("UPDATE Users SET TokensValidAfter = @Now WHERE Email = @Email",
                        ("@Now", DateTime.UtcNow), ("@Email", client));
                    break;
            }
            await WrongTimesAsync(Stranger(), client, 5);

            var withCookie = await SignInAsync(Stranger(), client, Password, cookie);
            var without = await SignInAsync(Stranger(), client, Password);

            withCookie.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            (await WithoutDateAsync(withCookie)).Should().Be(await WithoutDateAsync(without));
        }

        [Fact]
        public async Task SeveralAccounts_AreRememberedInOneBrowser()
        {
            var first = await AccountAsync();
            var second = await AccountAsync();
            var cookie = await RememberedAsync(first);
            cookie = await RememberedAsync(second, cookie);

            foreach (var email in new[] { first, second })
            {
                await WrongTimesAsync(Stranger(), email, 5);
                (await SignInAsync(Stranger(), email, Password, cookie)).StatusCode.Should().Be(HttpStatusCode.OK);
            }
        }

        private async Task<HttpStatusCode> DuringAnAttackAsync(string email, string cookie)
        {
            _clock.Advance(TimeSpan.FromHours(24));
            await WrongTimesAsync(Stranger(), email, 5);
            return (await SignInAsync(Stranger(), email, Password, cookie)).StatusCode;
        }

        [Fact]
        public async Task ABrowser_RemembersFiveAccounts_DroppingTheOneSignedInToLongestAgo()
        {
            var emails = new List<string>();
            string? cookie = null;
            for (var i = 0; i < RememberedBrowser.MaxAccounts + 1; i++)
            {
                emails.Add(await AccountAsync());
                cookie = await RememberedAsync(emails[i], cookie);
            }

            (await DuringAnAttackAsync(emails[0], cookie!)).Should().Be(HttpStatusCode.TooManyRequests);
            foreach (var email in emails.Skip(1))
                (await DuringAnAttackAsync(email, cookie!)).Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task DeletingOneAccount_KeepsTheOthersRemembered()
        {
            var staying = await AccountAsync();
            var leaving = await AccountAsync();
            var cookie = await RememberedAsync(leaving, await RememberedAsync(staying));
            var client = await LogInAsync(_app, leaving);
            var request = new HttpRequestMessage(HttpMethod.Delete, "/user") { Content = JsonContent.Create(new { password = Password }) };
            request.Headers.Add("Authorization", client.DefaultRequestHeaders.Authorization!.ToString());
            request.Headers.Add("Cookie", cookie);

            var deleted = await Stranger().SendAsync(request);

            deleted.StatusCode.Should().Be(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync());
            var rest = BrowserCookieOf(deleted);
            rest.Length.Should().BeLessThan(cookie.Length).And.BeGreaterThan("fv_browser=".Length);
            (await DuringAnAttackAsync(staying, rest)).Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task TurningTwoFactorOffAndOnAgain_EndsTheBrowsersOwnCodeCount()
        {
            var email = await AccountAsync();
            var signedIn = await SignInAsync(Stranger(), email, Password);
            var cookie = BrowserCookieOf(signedIn);
            var owner = await LogInAsync(_app, email);
            var first = await EnableWithCookieAsync(owner, cookie);
            var disable = await owner.PostAsJsonAsync("/user/2fa/disable", new { password = Password, code = CodeNow(first.secret) });
            disable.StatusCode.Should().Be(HttpStatusCode.OK, await disable.Content.ReadAsStringAsync());
            _clock.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
            var secret = await EnableTwoFactorAsync(await LogInAsync(_app, email)); // without the cookie

            await WrongCodesAsync(email, 5);

            (await CodeAsync(await ChallengeAsync(email, first.cookie), CodeNow(secret), first.cookie))
                .StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }

        private async Task<(byte[] secret, string cookie)> EnableWithCookieAsync(HttpClient client, string cookie)
        {
            var setup = await ReadJsonAsync(await client.PostAsJsonAsync("/user/2fa/setup", new { password = Password }));
            var secret = FromBase32(setup.GetProperty("secret").GetString()!);
            var request = new HttpRequestMessage(HttpMethod.Post, "/user/2fa/enable")
            {
                Content = JsonContent.Create(new { code = CodeNow(secret) })
            };
            request.Headers.Add("Authorization", client.DefaultRequestHeaders.Authorization!.ToString());
            request.Headers.Add("Cookie", cookie);
            var enabled = await Stranger().SendAsync(request);
            enabled.StatusCode.Should().Be(HttpStatusCode.OK, await enabled.Content.ReadAsStringAsync());
            _clock.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
            return (secret, BrowserCookieOf(enabled));
        }

        [Fact]
        public async Task LoggingOut_KeepsTheBrowserRemembered_AndDeletingTheAccountForgetsIt()
        {
            var email = await AccountAsync();
            var browser = _app.CreateClient();
            var signedIn = await SignInAsync(browser, email, Password);
            browser.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", (await ReadJsonAsync(signedIn)).GetProperty("success").GetString());
            (await browser.PostAsync("/user/logout", null)).Headers.GetValues("Set-Cookie")
                .Should().NotContain(c => c.StartsWith("fv_browser=", StringComparison.Ordinal));

            await WrongTimesAsync(Stranger(), email, 5);
            (await SignInAsync(browser, email, Password)).StatusCode.Should().Be(HttpStatusCode.OK);

            var deleted = await browser.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/user")
            {
                Content = JsonContent.Create(new { password = Password })
            });
            deleted.StatusCode.Should().Be(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync());
            BrowserCookieOf(deleted).Should().Be("fv_browser=");
        }

        [Fact]
        public async Task ChangingThePasswordWhileSignedIn_KeepsThisBrowserRemembered_NotTheOthers()
        {
            const string changed = "Changed1Pass";
            var email = await AccountAsync();
            var other = await RememberedAsync(email);
            var browser = _app.CreateClient();
            var signedIn = await SignInAsync(browser, email, Password);
            browser.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", (await ReadJsonAsync(signedIn)).GetProperty("success").GetString());
            await Task.Delay(50);
            _clock.Advance(TimeSpan.FromMinutes(1));

            (await browser.PostAsJsonAsync("/user/password", new { currentPassword = Password, newPassword = changed }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            await WrongTimesAsync(Stranger(), email, 5);

            (await SignInAsync(browser, email, changed)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await SignInAsync(Stranger(), email, changed, other)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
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

        private string CodeNow(byte[] secret) => Totp.Code(secret, Totp.CurrentStep(_clock.GetUtcNow()));

        private async Task<(string email, byte[] secret)> TwoFactorAccountAsync()
        {
            var email = NewEmail();
            var client = await NewUserAsync(_app, email);
            var setup = await ReadJsonAsync(await client.PostAsJsonAsync("/user/2fa/setup", new { password = Password }));
            var text = setup.GetProperty("secret").GetString()!;
            _secrets.Add(text);
            var secret = FromBase32(text);
            (await client.PostAsJsonAsync("/user/2fa/enable", new { code = CodeNow(secret) })).StatusCode.Should().Be(HttpStatusCode.OK);
            _clock.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
            return (email, secret);
        }

        private async Task<string> ChallengeAsync(string email, string? cookie = null, string password = Password)
        {
            var response = await SignInAsync(Stranger(), email, password, cookie);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.Contains("Set-Cookie").Should().BeFalse("nothing is remembered before the code");
            var challenge = (await ReadJsonAsync(response)).GetProperty("challengeToken").GetString()!;
            _secrets.Add(challenge);
            return challenge;
        }

        private Task<HttpResponseMessage> CodeAsync(string challengeToken, string code, string? cookie = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/user/login/2fa")
            {
                Content = JsonContent.Create(new { challengeToken, code })
            };
            if (cookie != null)
                request.Headers.Add("Cookie", cookie);
            return Stranger().SendAsync(request);
        }

        private async Task WrongCodesAsync(string email, int times, string? cookie = null)
        {
            var challenge = await ChallengeAsync(email, cookie);
            for (var i = 0; i < times; i++)
                (await CodeAsync(challenge, "000000", cookie)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        [Fact]
        public async Task WrongCodes_MakeTheNextTryWait_AndRefusedTriesLeaveTheChallengeItsTries()
        {
            var (email, secret) = await TwoFactorAccountAsync();
            _logs.Messages.Clear();
            await WrongCodesAsync(email, 4);
            var challenge = await ChallengeAsync(email); // the password is counted apart, and was right
            (await CodeAsync(challenge, "000000")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            for (var i = 0; i < 10; i++)
            {
                var refused = await CodeAsync(challenge, CodeNow(secret));
                refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
                RetrySeconds(refused).Should().Be(30);
                (await ErrorOfAsync(refused)).Should().Be("Too many attempts. Try again in less than a minute.");
            }
            _clock.Advance(TimeSpan.FromSeconds(30));
            var ok = await CodeAsync(challenge, CodeNow(secret));

            ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
            ok.Headers.GetValues("Set-Cookie").Should().Contain(c => c.StartsWith("fv_browser=", StringComparison.Ordinal));
            var failed = $"FV_SECURITY event=2fa_failed user={email} ip=-";
            var limited = $"FV_SECURITY event=rate_limited user={email} ip=-";
            SecurityLines().Should().Equal(Enumerable.Repeat(failed, 5)
                .Append($"FV_SECURITY event=2fa_delayed user={email} ip=-")
                .Concat(Enumerable.Repeat(limited, 10))
                .Append($"FV_SECURITY event=login_ok user={email} ip=-"));
            AssertNoSecretsLogged();
            // The success cleared the count
            await WrongCodesAsync(email, 4);
        }

        [Fact]
        public async Task ParallelCodes_AcrossSeveralSignIns_CannotGetPastTheWait()
        {
            var (email, _) = await TwoFactorAccountAsync();
            var challenges = new[] { await ChallengeAsync(email), await ChallengeAsync(email), await ChallengeAsync(email) };

            var responses = await Task.WhenAll(Enumerable.Range(0, 15).Select(i => CodeAsync(challenges[i % 3], "000000")));

            responses.Count(r => r.StatusCode == HttpStatusCode.Unauthorized).Should().Be(5);
            responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests).Should().Be(10);
        }

        [Fact]
        public async Task ARememberedBrowser_GivesItsCodeWhileOthersWait()
        {
            var (email, secret) = await TwoFactorAccountAsync();
            var first = await CodeAsync(await ChallengeAsync(email), CodeNow(secret));
            var cookie = BrowserCookieOf(first);
            _clock.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
            await WrongCodesAsync(email, 5);
            (await CodeAsync(await ChallengeAsync(email), CodeNow(secret))).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

            (await CodeAsync(await ChallengeAsync(email, cookie), CodeNow(secret), cookie)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        private async Task<byte[]> EnableTwoFactorAsync(HttpClient client)
        {
            var setup = await ReadJsonAsync(await client.PostAsJsonAsync("/user/2fa/setup", new { password = Password }));
            var secret = FromBase32(setup.GetProperty("secret").GetString()!);
            (await client.PostAsJsonAsync("/user/2fa/enable", new { code = CodeNow(secret) })).StatusCode.Should().Be(HttpStatusCode.OK);
            _clock.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
            return secret;
        }

        private static void Authorize(HttpClient client, string token) =>
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        // Signs in with the password only, in a browser that keeps its cookies
        private async Task<HttpClient> BrowserAsync(string email)
        {
            var browser = _app.CreateClient();
            var response = await SignInAsync(browser, email, Password);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            Authorize(browser, (await ReadJsonAsync(response)).GetProperty("success").GetString()!);
            return browser;
        }

        [Fact]
        public async Task CookiesFromThePasswordAlone_ShareTheAccountsCodeCount()
        {
            var email = await AccountAsync();
            var cookies = new[] { await RememberedAsync(email), await RememberedAsync(email), await RememberedAsync(email) };
            var secret = await EnableTwoFactorAsync(await BrowserAsync(email));

            await WrongCodesAsync(email, 5, cookies[0]);

            foreach (var cookie in cookies.Skip(1))
                (await CodeAsync(await ChallengeAsync(email, cookie), CodeNow(secret), cookie))
                    .StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }

        [Fact]
        public async Task TheBrowserThatTurnedTwoFactorOn_KeepsItsOwnCodeCount_AlsoAfterAPasswordChange()
        {
            const string changed = "Changed1Pass";
            var email = await AccountAsync();
            var browser = await BrowserAsync(email);
            var secret = await EnableTwoFactorAsync(browser);
            await Task.Delay(50);
            _clock.Advance(TimeSpan.FromMinutes(1));

            async Task CodeGetsInWhileOthersWaitAsync(string password)
            {
                var attacker = await ChallengeAsync(email, password: password);
                for (var i = 0; i < 5; i++)
                    (await CodeAsync(attacker, "000000")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
                (await CodeAsync(await ChallengeAsync(email, password: password), CodeNow(secret)))
                    .StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

                var challenge = (await ReadJsonAsync(await SignInAsync(browser, email, password))).GetProperty("challengeToken").GetString();
                var response = await browser.PostAsJsonAsync("/user/login/2fa", new { challengeToken = challenge, code = CodeNow(secret) });
                response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
                Authorize(browser, (await ReadJsonAsync(response)).GetProperty("success").GetString()!);
                _clock.Advance(TimeSpan.FromHours(24));
            }

            await CodeGetsInWhileOthersWaitAsync(Password);

            var change = await browser.PostAsJsonAsync("/user/password", new { currentPassword = Password, newPassword = changed });
            change.StatusCode.Should().Be(HttpStatusCode.OK, await change.Content.ReadAsStringAsync());
            change.Headers.GetValues("Set-Cookie").Should().Contain(c => c.StartsWith("fv_browser=", StringComparison.Ordinal));

            await CodeGetsInWhileOthersWaitAsync(changed);
        }

        [Fact]
        public async Task APasswordResetByEmail_ClearsTheWaits_AndRemembersThatBrowser()
        {
            const string changed = "Changed1Pass";
            var (email, secret) = await TwoFactorAccountAsync();
            await WrongCodesAsync(email, 5);
            await WrongTimesAsync(Stranger(), email, 5);

            (await Stranger().PostAsJsonAsync("/user/forgot-password", new { email })).StatusCode.Should().Be(HttpStatusCode.OK);
            string? token = null;
            for (var i = 0; i < 100 && token == null; i++)
            {
                token = _emails.Sent.Where(m => m.To == email).Select(m => Regex.Match(m.Body, @"reset-password\?token=([A-Za-z0-9_-]{43})"))
                    .FirstOrDefault(m => m.Success)?.Groups[1].Value;
                await Task.Delay(50);
            }
            await Task.Delay(50);
            _clock.Advance(TimeSpan.FromSeconds(1));
            var reset = await Stranger().PostAsJsonAsync("/user/reset-password", new { token, newPassword = changed });
            reset.StatusCode.Should().Be(HttpStatusCode.OK, await reset.Content.ReadAsStringAsync());
            var cookie = BrowserCookieOf(reset);

            var challenge = await ChallengeAsync(email, password: changed);
            (await CodeAsync(challenge, CodeNow(secret))).StatusCode.Should().Be(HttpStatusCode.OK);

            await WrongTimesAsync(Stranger(), email, 5);
            (await SignInAsync(Stranger(), email, changed, cookie)).StatusCode.Should().Be(HttpStatusCode.OK);

            // The link alone earns no count of wrong codes
            _clock.Advance(TimeSpan.FromHours(24));
            var attacker = await ChallengeAsync(email, password: changed);
            for (var i = 0; i < 5; i++)
                (await CodeAsync(attacker, "000000")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await CodeAsync(await ChallengeAsync(email, cookie, changed), CodeNow(secret), cookie))
                .StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }
    }

    public class SignInDelaySettingsTests
    {
        private static IConfiguration With(string key, string value) =>
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();

        [Fact]
        public void TheDefaults_AreTheDocumentedSteps()
        {
            var delays = SignInDelays.From(new ConfigurationBuilder().Build());

            Enumerable.Range(1, 11).Select(n => (int)delays.After(n).TotalSeconds)
                .Should().Equal(0, 0, 0, 0, 30, 60, 120, 240, 480, 900, 900);
            delays.After(1_000_000).Should().Be(TimeSpan.FromMinutes(15));
            delays.ResetAfter.Should().Be(TimeSpan.FromHours(24));
        }

        [Theory]
        [InlineData("SignInDelay:FreeAttempts", "0")]
        [InlineData("SignInDelay:FirstSeconds", "0")]
        [InlineData("SignInDelay:MaxSeconds", "10")]
        [InlineData("SignInDelay:MaxSeconds", "90000")]
        [InlineData("SignInDelay:ResetHours", "0")]
        public void AnImpossibleSetting_StopsTheApiStarting(string key, string value)
        {
            var check = () => SignInDelays.Validate(With(key, value));

            check.Should().Throw<InvalidOperationException>().WithMessage($"{key}*");
        }

        [Fact]
        public async Task AnOldLimitStillSet_IsWarnedAboutAtStartUp()
        {
            var logs = new CapturingLoggerProvider();
            await using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
                .UseSetting("RateLimiting:signin-failures:PermitLimit", "50")
                .ConfigureLogging(logging => logging.AddProvider(logs)));

            _ = app.Services;

            logs.Messages.Select(m => m.Message).Should().ContainSingle(m => m.StartsWith("RateLimiting:signin-failures is no longer used"))
                .And.NotContain(m => m.StartsWith("RateLimiting:2fa-failures"));
        }
    }
}
