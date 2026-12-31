using Backend.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Sdk;

namespace Backend.Test
{
    // The session, token and sign-in-challenge queries filter on one user (or one token), but with few rows
    // SQL Server used to pick a table scan, which waits for (and can deadlock with) the locked rows of every
    // OTHER user. These keep one user's rows locked in an open transaction and check that another user's
    // calls never wait for them. A fresh database: its tables are tiny, the case where the scan was chosen.
    public class RowLockIsolationTests : IClassFixture<WebApplicationFactory<Program>>
    {
        private readonly WebApplicationFactory<Program> _baseFactory;

        public RowLockIsolationTests(WebApplicationFactory<Program> factory) => _baseFactory = factory;

        private static string NewHash() => Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

        // Far longer than any call needs, even on a very busy machine; only a backstop
        private static readonly TimeSpan GiveUp = TimeSpan.FromMinutes(2);

        // Watches the transaction holding the rows: a call that waits for them shows as a request it
        // blocks, which it never lets go of, so how slow the machine is doesn't matter
        private sealed class Watch(string connectionString, int holderSession)
        {
            public async Task<T> Promptly<T>(Task<T> call, string what)
            {
                var started = System.Diagnostics.Stopwatch.StartNew();
                await using var monitor = new SqlConnection(connectionString);
                await monitor.OpenAsync();
                while (!call.IsCompleted)
                {
                    await Task.WhenAny(call, Task.Delay(200));
                    if (call.IsCompleted)
                        break;
                    await using var blocked = new SqlCommand(
                        "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @Holder", monitor);
                    blocked.Parameters.AddWithValue("@Holder", holderSession);
                    if ((int)(await blocked.ExecuteScalarAsync())! > 0)
                        throw new XunitException($"{what} waited for rows locked by another user");
                    if (started.Elapsed > GiveUp)
                        throw new XunitException($"{what} did not finish within {GiveUp}");
                }
                return await call;
            }

            public Task Promptly(Task call, string what) => Promptly(call.ContinueWith(done =>
            {
                done.GetAwaiter().GetResult(); // a failed call fails the test
                return true;
            }, TaskScheduler.Default), what);
        }

        [Fact]
        public async Task AnotherUsersLockedRows_NeverBlockTheFileOwnershipQueries()
        {
            await using var db = await FreshDatabase.CreateAsync();
            await using var factory = db.CreateFactory(_baseFactory);
            await TestAccounts.CreateAsync(factory, "admin");
            var other = await TestAccounts.CreateAsync(factory, "other");
            var blocker = await TestAccounts.CreateAsync(factory, "blocker");
            using var scope = factory.Services.CreateScope();
            var data = scope.ServiceProvider.GetRequiredService<DatabaseServices>();

            // A few rows each (the starter folders): the small table where a scan was chosen
            async Task<Guid[]> ItemsOfAsync(string userId) =>
                (await data.GetFilesFromDb(userId)).Select(f => Guid.Parse(f._id!)).ToArray();
            var own = await ItemsOfAsync(other.UserId);
            var blocked = await ItemsOfAsync(blocker.UserId);
            own.Should().NotBeEmpty();
            blocked.Should().NotBeEmpty();

            await using var holder = new SqlConnection(db.ConnectionString);
            await holder.OpenAsync();
            await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync();
            await using var spid = new SqlCommand("SELECT CAST(@@SPID AS INT)", holder, transaction);
            var watch = new Watch(db.ConnectionString, (int)(await spid.ExecuteScalarAsync())!);
            try
            {
                await using (var lockRows = new SqlCommand("UPDATE Files SET UpdatedAt = UpdatedAt WHERE UserId = @U", holder, transaction))
                {
                    lockRows.Parameters.AddWithValue("@U", Guid.Parse(blocker.UserId));
                    (await lockRows.ExecuteNonQueryAsync()).Should().BeGreaterThanOrEqualTo(blocked.Length);
                }

                Guid[] missing = [Guid.NewGuid()];
                (await watch.Promptly(data.OwnsAllItemsAsync(own, other.UserId), "checking one's own items")).Should().BeTrue();
                (await watch.Promptly(data.OwnsAllItemsAsync(missing, other.UserId), "checking a missing item")).Should().BeFalse();
                (await watch.Promptly(data.AnyBelongsToAnotherAsync(OwnedKind.Item, own, other.UserId), "looking up one's own items")).Should().BeFalse();
                (await watch.Promptly(data.AnyBelongsToAnotherAsync(OwnedKind.Item, missing, other.UserId), "looking up a missing item")).Should().BeFalse();

                // And the watch does see a lookup that has to read a locked row
                var waits = () => watch.Promptly(data.AnyBelongsToAnotherAsync(OwnedKind.Item, blocked, other.UserId), "looking up the blocker's items");
                (await waits.Should().ThrowAsync<XunitException>()).WithMessage("*waited for rows locked*");
            }
            finally
            {
                await transaction.RollbackAsync();
            }
        }

        [Fact]
        public async Task AnotherUsersLockedRows_NeverBlockTokenSessionAndChallengeQueries()
        {
            await using var db = await FreshDatabase.CreateAsync();
            await using var factory = db.CreateFactory(_baseFactory);
            await TestAccounts.CreateAsync(factory, "admin"); // the first account is the administrator
            var other = await TestAccounts.CreateAsync(factory, "other");
            var blocker = await TestAccounts.CreateAsync(factory, "blocker");
            using var scope = factory.Services.CreateScope();
            var data = scope.ServiceProvider.GetRequiredService<DatabaseServices>();

            // The blocker has a session, refresh token, account token and login challenge
            await data.StoreAccountTokenAsync(blocker.UserId, "reset-password", NewHash(), null, DateTime.UtcNow.AddHours(1));
            await data.StoreLoginChallengeAsync(blocker.UserId, NewHash(), TimeSpan.FromMinutes(5));

            await using var holder = new SqlConnection(db.ConnectionString);
            await holder.OpenAsync();
            await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync();
            await using var spid = new SqlCommand("SELECT CAST(@@SPID AS INT)", holder, transaction);
            var watch = new Watch(db.ConnectionString, (int)(await spid.ExecuteScalarAsync())!);
            try
            {
                await using (var lockRows = new SqlCommand(@"
                    UPDATE RefreshTokens SET RevokedAt = RevokedAt WHERE UserId = @U;
                    UPDATE Sessions SET LastUsedAt = LastUsedAt WHERE UserId = @U;
                    UPDATE AccountTokens SET UsedAt = UsedAt WHERE UserId = @U;
                    UPDATE LoginChallenges SET Attempts = Attempts WHERE UserId = @U;", holder, transaction))
                {
                    lockRows.Parameters.AddWithValue("@U", Guid.Parse(blocker.UserId));
                    (await lockRows.ExecuteNonQueryAsync()).Should().BeGreaterThanOrEqualTo(4);
                }

                var user = other.UserId;
                var expires = DateTime.UtcNow.AddDays(1);

                // Sign-in and refresh
                var session = await watch.Promptly(data.CreateSessionAsync(user, "test", "127.0.0.1"), "creating a session");
                var first = NewHash();
                (await watch.Promptly(data.StoreRefreshTokenAsync(user, session, first, expires), "storing a refresh token")).Should().BeTrue();
                var second = NewHash();
                var rotated = await watch.Promptly(data.ConsumeAndReplaceRefreshTokenAsync(first, second, expires, "127.0.0.1", "test"), "rotating a refresh token");
                rotated!.Valid.Should().BeTrue();
                var lookedUp = await watch.Promptly(data.ConsumeAndReplaceRefreshTokenAsync(first, NewHash(), expires, "127.0.0.1", "test"), "looking up a used refresh token");
                lookedUp!.Valid.Should().BeFalse();
                (await watch.Promptly(data.GetSessionIdForTokenAsync(second), "finding a token's session")).Should().Be(session);
                (await watch.Promptly(data.GetActiveSessionsAsync(user), "listing sessions")).Should().NotBeEmpty();
                var seen = (DateTime?)null;
                (await watch.Promptly(data.ReplaceSessionTokenWithinGraceAsync(user, session, NewHash(), expires, seen), "replacing a token within grace")).Should().BeTrue();

                // Signing out
                await watch.Promptly(data.RevokeRefreshTokenAsync(second), "revoking a refresh token");
                await watch.Promptly(data.RevokeOtherSessionsAsync(user, null), "signing out other sessions");
                await watch.Promptly(data.RevokeAllRefreshTokensAsync(user), "revoking every refresh token");
                await watch.Promptly(data.RevokeSessionAsync(user, session), "signing out a session");
                (await watch.Promptly(data.StoreRefreshTokenAsync(user, session, NewHash(), expires), "storing another refresh token")).Should().BeTrue();

                // Emailed links
                var link = NewHash();
                await watch.Promptly(data.StoreAccountTokenAsync(user, "reset-password", link, null, expires), "storing an account token");
                (await watch.Promptly(data.ConsumeAccountTokenAsync("reset-password", link), "using an account token")).Should().NotBeNull();
                await watch.Promptly(data.CancelPendingEmailChangeAsync(user), "cancelling an email change");
                await watch.Promptly(data.CancelEmailChangeAndSignOutAsync(user), "cancelling an email change from the old address");
                (await watch.Promptly(data.ConfirmEmailChangeAsync(user, NewHash()), "confirming an email change")).Outcome
                    .Should().Be(DatabaseServices.EmailChangeOutcome.Invalid);

                // Two-factor sign-in challenges
                var challenge = NewHash();
                await watch.Promptly(data.StoreLoginChallengeAsync(user, challenge, TimeSpan.FromMinutes(5)), "storing a login challenge");
                (await watch.Promptly(data.StartLoginChallengeAttemptAsync(challenge, 5), "counting a challenge attempt")).Should().Be(user);
                (await watch.Promptly(data.CompleteLoginChallengeAsync(challenge), "completing a challenge")).Should().BeTrue();
                await watch.Promptly(data.DisableTotpAsync(user), "turning two-factor off");

                // Password change and suspension: sign out everything of this user only
                (await watch.Promptly(data.SetPasswordAndSignOutAsync(user, "not-a-real-hash"), "changing a password")).Success.Should().BeTrue();
                (await watch.Promptly(data.SetSuspendedAsync(user, true), "suspending")).Success.Should().BeTrue();
                (await watch.Promptly(data.SetSuspendedAsync(user, false), "unsuspending")).Success.Should().BeTrue();

                // And the watch does see a call that waits for them
                var waits = () => watch.Promptly(data.RevokeAllRefreshTokensAsync(blocker.UserId), "revoking the blocker's tokens");
                (await waits.Should().ThrowAsync<XunitException>()).WithMessage("*waited for rows locked*");
            }
            finally
            {
                await transaction.RollbackAsync();
            }
        }
    }
}
