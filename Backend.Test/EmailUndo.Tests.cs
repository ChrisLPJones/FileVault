using Backend.Models;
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
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Backend.Test
{
    // Undoing a confirmed email change with the link sent to the old address
    public partial class EmailUndoTests : IntegrationTestBase
    {
        private const string UndoPurpose = AccountEmailService.UndoChangePurpose;

        private readonly CapturingEmailSender _emails = new();
        private readonly CapturingLoggerProvider _logs = new();
        private readonly WebApplicationFactory<Program> _app;

        public EmailUndoTests(WebApplicationFactory<Program> factory)
            : base(factory, ("RateLimiting:email:PermitLimit", "1000"), ("EmailChange:ResendCooldownSeconds", "0"))
        {
            _app = WithHost(builder => builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IEmailSender>(_emails);
                services.AddSingleton<ILoggerProvider>(_logs);
            }), Factory);
        }

        [GeneratedRegex(@"/(confirm-email|reset-password|undo-email-change)\?token=([A-Za-z0-9_-]{43})")]
        private static partial Regex LinkPattern();

        private string[] Tokens(string to, string kind) => _emails.Sent
            .Where(m => m.To.Equals(to, StringComparison.OrdinalIgnoreCase))
            .Select(m => LinkPattern().Match(m.Body))
            .Where(m => m.Success && m.Groups[1].Value == kind)
            .Select(m => m.Groups[2].Value)
            .ToArray();

        private async Task<string> WaitForTokenAsync(string to, string kind, int alreadySeen = 0)
        {
            for (var i = 0; i < 100; i++)
            {
                if (Tokens(to, kind).Skip(alreadySeen).FirstOrDefault() is { } token)
                    return token;
                await Task.Delay(50);
            }
            throw new TimeoutException($"No {kind} email to {to}");
        }

        // Change and confirm; returns the token of the undo link sent to the old address
        private async Task<string> ChangeEmailAsync(HttpClient client, string from, string to)
        {
            TrackRegistered(to);
            var seen = Tokens(from, "undo-email-change").Length;
            var change = await client.PostAsJsonAsync("/user/email/change", new { email = to, currentPassword = Password });
            change.StatusCode.Should().Be(HttpStatusCode.OK, await change.Content.ReadAsStringAsync());
            var confirm = await client.PostAsJsonAsync("/user/email/confirm", new { token = await WaitForTokenAsync(to, "confirm-email") });
            confirm.StatusCode.Should().Be(HttpStatusCode.OK, await confirm.Content.ReadAsStringAsync());
            return await WaitForTokenAsync(from, "undo-email-change", seen);
        }

        private Task<HttpResponseMessage> UndoAsync(string token) =>
            Anonymous(_app).PostAsJsonAsync("/user/undo-email-change", new { token });

        private async Task<HttpStatusCode> LoginStatusAsync(string email, string password = Password) =>
            (await Anonymous(_app).PostAsJsonAsync("/user/login", new LoginModel { Email = email, Password = password })).StatusCode;

        private async Task<string> UserIdAsync(string email) =>
            (await TestDatabase.ScalarAsync(Factory, "SELECT Id FROM Users WHERE Email = @Email", ("@Email", email)))!.ToString()!;

        private async Task<int> CountAsync(string sql, string userId) =>
            Convert.ToInt32(await TestDatabase.ScalarAsync(Factory, sql, ("@Id", userId)));

        [Fact]
        public async Task Undo_RestoresTheAddress_EndsPasswordAndSessions_AndEmailsAResetLink()
        {
            var email = NewEmail();
            var other = NewEmail();
            var client = await NewUserAsync(_app, email);
            var userId = await UserIdAsync(email);
            var token = await ChangeEmailAsync(client, email, other);

            var notice = _emails.Sent.Last(m => m.To == email && m.Body.Contains("undo-email-change"));
            notice.Body.Should().Contain("expires in 3 days").And.Contain("Two-factor authentication is not changed");
            ((string)(await TestDatabase.ScalarAsync(Factory, "SELECT TokenHash FROM AccountTokens WHERE UserId = @Id AND Purpose = 'undo-email-change'", ("@Id", userId)))!)
                .Should().Be(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))));
            // A further change waiting to be confirmed
            (await client.PostAsJsonAsync("/user/email/change", new { email = NewEmail(), currentPassword = Password }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            // Wrong passwords at the old address have made it wait
            for (var i = 0; i < 6; i++)
                await LoginStatusAsync(email, "wrong-Passw0rd");
            (await LoginStatusAsync(email, "wrong-Passw0rd")).Should().Be(HttpStatusCode.TooManyRequests);

            var response = await UndoAsync(token);

            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            (await ReadJsonAsync(response)).GetProperty("success").GetString().Should()
                .Be("Your old email address is back and every device has been signed out. We've emailed it a link to choose a new password.");
            (await client.GetAsync("/user/info")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await CountAsync("SELECT COUNT(*) FROM RefreshTokens WHERE UserId = @Id AND RevokedAt IS NULL", userId)).Should().Be(0);
            (await CountAsync("SELECT COUNT(*) FROM AccountTokens WHERE UserId = @Id AND Purpose = 'change-email' AND UsedAt IS NULL", userId)).Should().Be(0);
            (await UserIdAsync(email)).Should().Be(userId);
            (await CountAsync("SELECT COUNT(*) FROM Users WHERE Id = @Id AND EmailVerified = 1", userId)).Should().Be(1);
            (await LoginStatusAsync(email)).Should().Be(HttpStatusCode.Unauthorized, "the password is unusable now, and the wait is over");
            _logs.Messages.Select(m => m.Message).Should().Contain($"FV_SECURITY event=password_changed user={email} ip=-");
            _logs.Messages.Select(m => m.Message).Should().NotContain(m => m.Contains(token));

            var reset = await Anonymous(_app).PostAsJsonAsync("/user/reset-password",
                new { token = await WaitForTokenAsync(email, "reset-password"), newPassword = "N3wPassword!" });
            reset.StatusCode.Should().Be(HttpStatusCode.OK, await reset.Content.ReadAsStringAsync());
            (await LoginStatusAsync(email, "N3wPassword!")).Should().Be(HttpStatusCode.OK);

            // The replaced address is told, without a link
            var undone = _emails.Sent.Single(m => m.To == other && m.Subject.Contains("undone"));
            undone.Body.Should().Contain("contact your FileVault administrator").And.NotContain("http").And.NotContain("token=");

            var again = await UndoAsync(token);
            again.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await ReadJsonAsync(again)).GetProperty("error").GetString().Should().Be("This link is invalid or has expired.");
        }

        [Fact]
        public async Task AResetLinkForAnAddressTheAccountNoLongerHas_IsRefused()
        {
            var email = NewEmail();
            var other = NewEmail();
            var client = await NewUserAsync(_app, email);
            var token = await ChangeEmailAsync(client, email, other);
            (await UndoAsync(token)).StatusCode.Should().Be(HttpStatusCode.OK);
            var userId = await UserIdAsync(email);

            // A reset link asked for just before the undo and stored just after it, and one with no address
            async Task<HttpResponseMessage> ResetWithLinkForAsync(char letter, string? address)
            {
                var link = new string(letter, 43);
                await ExecuteSqlAsync(@"INSERT INTO AccountTokens (UserId, Purpose, TokenHash, Email, ExpiresAt)
                    VALUES (@Id, 'reset-password', @Hash, NULLIF(@Email, ''), DATEADD(hour, 1, SYSUTCDATETIME()))",
                    ("@Id", userId), ("@Hash", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(link)))), ("@Email", address ?? ""));
                return await Anonymous(_app).PostAsJsonAsync("/user/reset-password", new { token = link, newPassword = "N3wPassword!" });
            }
            async Task<object?> HashAsync() =>
                await TestDatabase.ScalarAsync(Factory, "SELECT PasswordHash FROM Users WHERE Id = @Id", ("@Id", userId));
            var before = await HashAsync();

            var refused = await ResetWithLinkForAsync('e', other);
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await ReadJsonAsync(refused)).GetProperty("error").GetString().Should()
                .Be("This reset link is invalid or has expired. Please ask for a new one.");
            (await HashAsync()).Should().Be(before);

            (await ResetWithLinkForAsync('f', null)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await ResetWithLinkForAsync('g', email.ToUpperInvariant())).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task TheFirstLink_SurvivesAFurtherChangeAndAPasswordReset_AndEndsTheLaterLinks()
        {
            var first = NewEmail();
            var second = NewEmail();
            var third = NewEmail();
            var client = await NewUserAsync(_app, first);
            var firstLink = await ChangeEmailAsync(client, first, second);
            client = await LogInAsync(_app, second);
            var secondLink = await ChangeEmailAsync(client, second, third);

            // Whoever holds the account now resets its password
            (await Anonymous(_app).PostAsJsonAsync("/user/forgot-password", new { email = third })).StatusCode.Should().Be(HttpStatusCode.OK);
            (await Anonymous(_app).PostAsJsonAsync("/user/reset-password",
                new { token = await WaitForTokenAsync(third, "reset-password"), newPassword = "N3wPassword!" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            (await UndoAsync(firstLink)).StatusCode.Should().Be(HttpStatusCode.OK);

            await UserIdAsync(first);
            (await UndoAsync(secondLink)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        [Fact]
        public async Task UsingTheLaterLink_LeavesTheEarlierOneWorking()
        {
            var first = NewEmail();
            var second = NewEmail();
            var third = NewEmail();
            var client = await NewUserAsync(_app, first);
            var firstLink = await ChangeEmailAsync(client, first, second);
            var secondLink = await ChangeEmailAsync(client, second, third);

            (await UndoAsync(secondLink)).StatusCode.Should().Be(HttpStatusCode.OK);
            await UserIdAsync(second);
            (await UndoAsync(firstLink)).StatusCode.Should().Be(HttpStatusCode.OK);
            await UserIdAsync(first);
        }

        private async Task<HttpResponseMessage> SignUpAsync(string email) =>
            await Anonymous(_app).PostAsJsonAsync("/user/register",
                new UserModel { FirstName = "Core", LastName = "Tester", Email = email, Password = Password });

        private async Task<int> AccountsAsync(string email) =>
            Convert.ToInt32(await TestDatabase.ScalarAsync(Factory, "SELECT COUNT(*) FROM Users WHERE Email = @Email", ("@Email", email)));

        [Fact]
        public async Task SigningUpWithTheOldAddress_CreatesNothing_SendsNothing_AndTheUndoStillWorks()
        {
            var email = NewEmail();
            var other = NewEmail();
            var client = await NewUserAsync(_app, email);
            var token = await ChangeEmailAsync(client, email, other);
            var userId = await UserIdAsync(other);
            var sent = _emails.Sent.Count(m => m.To == email);
            var fresh = NewEmail();
            TrackRegistered(fresh);

            var response = await SignUpAsync(email.ToUpperInvariant());
            var ordinary = await SignUpAsync(fresh);

            response.StatusCode.Should().Be(ordinary.StatusCode);
            (await response.Content.ReadAsStringAsync()).Should().Be(await ordinary.Content.ReadAsStringAsync());
            (await AccountsAsync(email)).Should().Be(0);
            await WaitForEmailAsync(fresh);
            _emails.Sent.Count(m => m.To.Equals(email, StringComparison.OrdinalIgnoreCase)).Should().Be(sent);

            (await UndoAsync(token)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await UserIdAsync(email)).Should().Be(userId);
        }

        private async Task WaitForEmailAsync(string to)
        {
            for (var i = 0; i < 100 && _emails.Sent.All(m => m.To != to); i++)
                await Task.Delay(50);
        }

        [Fact]
        public async Task AnAdministratorCannotCreateAnAccountWithAReservedAddress()
        {
            var email = NewEmail();
            var adminEmail = NewEmail();
            var client = await NewUserAsync(_app, email);
            var admin = await NewUserAsync(_app, adminEmail);
            await ExecuteSqlAsync("UPDATE Users SET IsAdmin = 1 WHERE Email = @Email", ("@Email", adminEmail));
            await ChangeEmailAsync(client, email, NewEmail());

            var response = await admin.PostAsJsonAsync("/admin/users",
                new { firstName = "New", lastName = "User", email, password = Password });

            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await ReadJsonAsync(response)).GetProperty("error").GetString().Should().Be("Email already exists");
            (await AccountsAsync(email)).Should().Be(0);
        }

        [Fact]
        public async Task AnotherAccountCannotChangeToAReservedAddress_ButItsOwnerCan()
        {
            var email = NewEmail();
            var other = NewEmail();
            var client = await NewUserAsync(_app, email);
            await ChangeEmailAsync(client, email, other);
            var ownerId = await UserIdAsync(other);
            var strangerEmail = NewEmail();
            var stranger = await NewUserAsync(_app, strangerEmail);
            var strangerId = await UserIdAsync(strangerEmail);
            var sent = _emails.Sent.Count(m => m.To == email);

            var request = await stranger.PostAsJsonAsync("/user/email/change", new { email, currentPassword = Password });

            request.StatusCode.Should().Be(HttpStatusCode.OK);
            (await ReadJsonAsync(request)).GetProperty("pendingEmail").GetString().Should().Be(email);
            // The stranger's notice to their own address is queued after anything for `email`
            await WaitForEmailAsync(strangerEmail);
            _emails.Sent.Count(m => m.To == email).Should().Be(sent);

            // Even with a working link for it (made by hand), the change is refused
            var token = new string('c', 43);
            await ExecuteSqlAsync(@"UPDATE AccountTokens SET TokenHash = @Hash
                WHERE UserId = @Id AND Purpose = 'change-email' AND UsedAt IS NULL",
                ("@Id", strangerId), ("@Hash", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))));
            (await stranger.PostAsJsonAsync("/user/email/confirm", new { token })).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await AccountsAsync(email)).Should().Be(0);

            var owner = await LogInAsync(_app, other);
            await ChangeEmailAsync(owner, other, email);
            (await UserIdAsync(email)).Should().Be(ownerId);
        }

        [Fact]
        public async Task AskingTwice_MovesTheExpiry_ForAReservedAddressAsForAFreeOne()
        {
            var email = NewEmail();
            var client = await NewUserAsync(_app, email);
            await ChangeEmailAsync(client, email, NewEmail());
            var stranger = await NewUserAsync(_app);
            var sent = _emails.Sent.Count(m => m.To == email);

            foreach (var address in new[] { email, NewEmail() })
            {
                async Task<DateTime> AskAsync()
                {
                    var response = await stranger.PostAsJsonAsync("/user/email/change", new { email = address, currentPassword = Password });
                    response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
                    return (await ReadJsonAsync(response)).GetProperty("expiresAt").GetDateTime();
                }
                var first = await AskAsync();
                await Task.Delay(30);
                (await AskAsync()).Should().BeAfter(first);
            }
            _emails.Sent.Count(m => m.To == email).Should().Be(sent);
        }

        [Fact]
        public async Task TheAddressIsFreeAgain_WhenTheLinkExpires_OrIsEndedByUsingAnEarlierOne()
        {
            var first = NewEmail();
            var second = NewEmail();
            var third = NewEmail();
            var client = await NewUserAsync(_app, first);
            var firstLink = await ChangeEmailAsync(client, first, second);
            await ChangeEmailAsync(client, second, third);

            // Using the first link ends the one that held the second address
            (await UndoAsync(firstLink)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await SignUpAsync(second)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await AccountsAsync(second)).Should().Be(1);

            var email = NewEmail();
            var other = NewEmail();
            var another = await NewUserAsync(_app, email);
            await ChangeEmailAsync(another, email, other);
            await ExecuteSqlAsync("UPDATE AccountTokens SET ExpiresAt = DATEADD(minute, -1, SYSUTCDATETIME()) WHERE Email = @Email", ("@Email", email));
            TrackRegistered(email);
            (await SignUpAsync(email)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await AccountsAsync(email)).Should().Be(1);
        }

        [Fact]
        public async Task AnAccountThatAlreadyHadTheAddress_Is409_ChangesNothing_AndKeepsTheLink()
        {
            var email = NewEmail();
            var other = NewEmail();
            var client = await NewUserAsync(_app, email);
            var token = await ChangeEmailAsync(client, email, other);
            var userId = await UserIdAsync(other);
            // As if registered before addresses were reserved
            const string expire = "UPDATE AccountTokens SET ExpiresAt = DATEADD(minute, @Minutes, SYSUTCDATETIME()) WHERE UserId = @Id AND Purpose = 'undo-email-change'";
            await ExecuteSqlAsync(expire, ("@Id", userId), ("@Minutes", -1));
            await RegisterOnlyAsync(_app, email);
            await ExecuteSqlAsync(expire, ("@Id", userId), ("@Minutes", 60));

            var response = await UndoAsync(token);

            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await ReadJsonAsync(response)).GetProperty("error").GetString().Should().Be("That address now belongs to another account");
            (await UserIdAsync(other)).Should().Be(userId);
            (await client.GetAsync("/user/info")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await CountAsync("SELECT COUNT(*) FROM AccountTokens WHERE UserId = @Id AND Purpose = 'undo-email-change' AND UsedAt IS NULL", userId)).Should().Be(1);

            await ExecuteSqlAsync("DELETE FROM Files WHERE UserId IN (SELECT Id FROM Users WHERE Email = @Email); " +
                "DELETE FROM Users WHERE Email = @Email;", ("@Email", email));
            (await UndoAsync(token)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task AnExpiredOrMadeUpLink_Is400_AndDeletingTheAccountRemovesTheLinks()
        {
            var email = NewEmail();
            var other = NewEmail();
            var client = await NewUserAsync(_app, email);
            var token = await ChangeEmailAsync(client, email, other);
            var userId = await UserIdAsync(other);

            (await UndoAsync(new string('a', 43))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await UndoAsync("short")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            await ExecuteSqlAsync("UPDATE AccountTokens SET ExpiresAt = DATEADD(minute, -1, SYSUTCDATETIME()) WHERE UserId = @Id AND Purpose = @Purpose",
                ("@Id", userId), ("@Purpose", UndoPurpose));
            (await UndoAsync(token)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

            await ExecuteSqlAsync("DELETE FROM Files WHERE UserId = @Id; DELETE FROM Users WHERE Id = @Id;", ("@Id", userId));
            (await CountAsync("SELECT COUNT(*) FROM AccountTokens WHERE UserId = @Id", userId)).Should().Be(0);
        }

        [Fact]
        public async Task ASuspendedAccount_StaysSuspended_AndGetsNoResetLink()
        {
            var email = NewEmail();
            var other = NewEmail();
            var client = await NewUserAsync(_app, email);
            var token = await ChangeEmailAsync(client, email, other);
            var userId = await UserIdAsync(other);
            await ExecuteSqlAsync("UPDATE Users SET SuspendedAt = SYSUTCDATETIME() WHERE Id = @Id", ("@Id", userId));

            var response = await UndoAsync(token);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await ReadJsonAsync(response)).GetProperty("success").GetString().Should().Contain("suspended");
            (await CountAsync("SELECT COUNT(*) FROM Users WHERE Id = @Id AND SuspendedAt IS NOT NULL", userId)).Should().Be(1);
            (await CountAsync("SELECT COUNT(*) FROM AccountTokens WHERE UserId = @Id AND Purpose = 'reset-password' AND UsedAt IS NULL", userId)).Should().Be(0);
        }

        [Fact]
        public async Task WithNoMailServer_NoUndoLinkIsMade()
        {
            var email = NewEmail();
            var other = NewEmail();
            TrackRegistered(other);
            var client = await NewUserAsync(Factory, email);
            var userId = await UserIdAsync(email);
            var token = new string('b', 43);
            await ExecuteSqlAsync(@"INSERT INTO AccountTokens (UserId, Purpose, TokenHash, Email, ExpiresAt)
                VALUES (@Id, 'change-email', @Hash, @Email, DATEADD(hour, 1, SYSUTCDATETIME()))",
                ("@Id", userId), ("@Hash", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))), ("@Email", other));

            (await client.PostAsJsonAsync("/user/email/confirm", new { token })).StatusCode.Should().Be(HttpStatusCode.OK);

            (await CountAsync("SELECT COUNT(*) FROM AccountTokens WHERE UserId = @Id AND Purpose = 'undo-email-change'", userId)).Should().Be(0);
        }

        [Theory]
        [InlineData("1", true)]
        [InlineData("30", true)]
        [InlineData("0", false)]
        [InlineData("31", false)]
        public void UndoDays_IsCheckedAtStartUp(string days, bool ok)
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["EmailChange:UndoDays"] = days }).Build();
            var check = () => AccountEmailService.Validate(config);
            if (ok)
                check.Should().NotThrow();
            else
                check.Should().Throw<InvalidOperationException>().WithMessage("EmailChange:UndoDays*");
        }
    }
}
