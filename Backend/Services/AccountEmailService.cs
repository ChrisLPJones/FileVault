using Backend.Models;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Backend.Services;

// Email verification and password reset links.
//
// Each link carries a random 32-byte token; only its SHA-256 hash is stored, it works once, and
// verification links last 24 hours, reset links 1 hour. Links point at the frontend
// (App:FrontendUrl, or the first Cors:AllowedOrigins entry), whose pages call the API.
public partial class AccountEmailService(IConfiguration config, EmailQueue queue, IEmailSender sender)
{
    public const string VerifyPurpose = "verify-email";
    public const string ResetPurpose = "reset-password";
    public static readonly TimeSpan VerifyLifetime = TimeSpan.FromHours(24);
    public static readonly TimeSpan ResetLifetime = TimeSpan.FromHours(1);

    // Changing the email address: the link to the new address, and the "this wasn't me" link to the old one
    public const string ChangePurpose = "change-email";
    public const string CancelChangePurpose = "cancel-email-change";
    public static readonly TimeSpan ChangeLifetime = TimeSpan.FromHours(24);

    // Putting the old address back after a confirmed change: the link in the notice sent to it
    public const string UndoChangePurpose = "undo-email-change";

    public static int UndoDays(IConfiguration config) => config.GetValue("EmailChange:UndoDays", 3);

    public static void Validate(IConfiguration config)
    {
        if (UndoDays(config) is var days && days is < 1 or > 30)
            throw new InvalidOperationException($"EmailChange:UndoDays must be a whole number from 1 to 30, but it is {days}.");
    }

    public record UndoLink(string Token, string TokenHash, DateTime ExpiresAt);

    // A new undo link for a change about to be confirmed, or null with no mail server: the link
    // can take over the account, so it must never end up in the log instead of a mailbox
    public UndoLink? NewUndoLink()
    {
        if (sender is LogEmailSender)
            return null;
        var token = NewToken();
        return new UndoLink(token, HashToken(token), DateTime.UtcNow.AddDays(UndoDays(config)));
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{43}$")]
    private static partial Regex TokenFormat();

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private string FrontendUrl =>
        new[] { config["App:FrontendUrl"], config.GetSection("Cors:AllowedOrigins").Get<string[]>()?.FirstOrDefault() }
            .FirstOrDefault(url => !string.IsNullOrWhiteSpace(url))?.TrimEnd('/')
        ?? "http://localhost:5173";

    // Email the user a link to confirm their (current) address
    public async Task SendVerificationAsync(UserModel user, DatabaseServices db)
    {
        var token = NewToken();
        await db.StoreAccountTokenAsync(user.Id.ToString(), VerifyPurpose, HashToken(token), user.Email, DateTime.UtcNow + VerifyLifetime);

        queue.Enqueue(new EmailMessage(user.Email, "Confirm your FileVault email address",
            $"Hi {user.FirstName},\n\n" +
            "Please confirm this is your email address by opening this link:\n\n" +
            $"{FrontendUrl}/verify-email?token={token}\n\n" +
            "The link works once and expires in 24 hours. If you didn't create a FileVault account " +
            "or change your email address, you can ignore this email."));
    }

    // Someone signed up with an address that already has an account. Sent instead of an error, and with
    // nothing the person signing up typed; the only link is to the login page.
    public void SendAlreadyRegisteredNotice(string email) =>
        queue.Enqueue(new EmailMessage(email, "Someone tried to sign up with your email address",
            "Someone tried to create a FileVault account with this email address. You already have an account.\n\n" +
            "If it was you, sign in, or use \"Forgot password\" if you don't remember the password:\n\n" +
            $"{FrontendUrl}/login\n\n" +
            "If it wasn't you, you can ignore this email; nothing has changed."));

    // Email the user a link to choose a new password
    public async Task SendPasswordResetAsync(UserModel user, DatabaseServices db)
    {
        var token = NewToken();
        await db.StoreAccountTokenAsync(user.Id.ToString(), ResetPurpose, HashToken(token), user.Email, DateTime.UtcNow + ResetLifetime);

        queue.Enqueue(new EmailMessage(user.Email, "Reset your FileVault password",
            $"Hi {user.FirstName},\n\n" +
            "Someone (hopefully you) asked to reset the password for your FileVault account. " +
            "To choose a new password, open this link:\n\n" +
            $"{FrontendUrl}/reset-password?token={token}\n\n" +
            "The link works once and expires in 1 hour. If you didn't ask for this, you can ignore " +
            "this email; your password hasn't changed."));
    }

    // Store a pending change and email the NEW address. Normally it gets a link to confirm it; when
    // the address already has an account (addressInUse) its owner gets a notice without a link, and
    // everything else is the same, so the requester can't tell. The email goes to an address the
    // requester typed, so it carries no user-controlled text (not even their name). The send limits
    // are checked and the link stored in one step (see TryStoreEmailChangeTokenAsync); mayEmail is
    // asked only when they pass, and can hold the email back (too many to that address). A link
    // already waiting for the same address is then left working. A reserved address is treated the
    // same in every way except that nothing is sent to it. `seen`: see TryStoreEmailChangeTokenAsync. Returns the outcome and, unless
    // refused, when the pending link expires.
    public async Task<(DatabaseServices.EmailChangeStoreOutcome Outcome, DateTime Expires)> TrySendEmailChangeConfirmationAsync(
        UserModel user, string newEmail, DatabaseServices db, int maxPerDay, TimeSpan cooldown, bool addressInUse, Func<bool> mayEmail,
        bool reserved, DatabaseServices.UserAuthState seen)
    {
        var token = NewToken();
        var expires = DateTime.UtcNow + ChangeLifetime;
        bool? allowed = null; // asked once, however often the store is retried
        var (outcome, keptUntil) = await db.TryStoreEmailChangeTokenAsync(user.Id.ToString(), HashToken(token), newEmail, expires,
            DateTime.UtcNow - TimeSpan.FromHours(24), maxPerDay, cooldown, () => allowed ??= mayEmail(), seen);
        if (keptUntil is { } kept)
            return (outcome, kept);
        if (outcome != DatabaseServices.EmailChangeStoreOutcome.Stored || allowed != true || reserved)
            return (outcome, expires);

        queue.Enqueue(addressInUse
            ? new EmailMessage(newEmail, "Someone tried to use your email address",
                "Someone asked to use this email address for another FileVault account. It already belongs to " +
                "your account, so nothing has changed and there is nothing you need to do.\n\n" +
                $"{FrontendUrl}/login")
            : new EmailMessage(newEmail, "Confirm your new FileVault email address",
                "Someone asked to use this email address for their FileVault account.\n\n" +
                "If that was you, sign in to FileVault with your current details and open this link to confirm it:\n\n" +
                $"{FrontendUrl}/confirm-email?token={token}\n\n" +
                "The link expires in 24 hours. If it wasn't you, ignore this email; nothing will change."));
        return (outcome, expires);
    }

    // Tell the OLD address (the caller checks that it is a confirmed one) that a change was asked
    // for, with a link to cancel it and sign out everywhere
    public async Task SendEmailChangeRequestedNoticeAsync(UserModel user, string newEmail, DatabaseServices db)
    {
        var token = NewToken();
        await db.StoreAccountTokenAsync(user.Id.ToString(), CancelChangePurpose, HashToken(token), newEmail, DateTime.UtcNow + ChangeLifetime);

        queue.Enqueue(new EmailMessage(user.Email, "FileVault email address change requested",
            $"Hi {user.FirstName},\n\n" +
            $"Someone asked to change the email address of your FileVault account to {newEmail}. " +
            "Nothing changes until that address is confirmed from a signed-in session of your account.\n\n" +
            "If it was you, there is nothing to do. If it wasn't, open this link to cancel the change " +
            "and sign out of every device:\n\n" +
            $"{FrontendUrl}/cancel-email-change?token={token}\n\n" +
            "We then recommend resetting your password. The link expires in 24 hours."));
    }

    // Tell the old address its account now uses another one, with the link to undo that (the
    // caller has stored its hash, see ConfirmEmailChangeAsync)
    public void SendEmailChangedNotice(string oldEmail, string firstName, string newEmail, UndoLink? undo) =>
        queue.Enqueue(new EmailMessage(oldEmail, "Your FileVault email address was changed",
            $"Hi {firstName},\n\n" +
            $"The email address of your FileVault account was changed to {newEmail}. " +
            "You now sign in with the new address.\n\n" +
            (undo == null
                ? "If this wasn't you, contact your FileVault administrator."
                : "If this wasn't you, open this link to put this address back, sign out of every device and " +
                  "choose a new password:\n\n" +
                  $"{FrontendUrl}/undo-email-change?token={undo.Token}\n\n" +
                  $"The link works once and expires in {UndoDays(config)} day{(UndoDays(config) == 1 ? "" : "s")}. " +
                  "Two-factor authentication is not changed by it; if that stops you signing in, contact your " +
                  "FileVault administrator.")));

    // After an undo: tell the address that was replaced (the caller checks that it was a confirmed
    // one). No link.
    public void SendEmailChangeUndoneNotice(string replacedEmail, string firstName) =>
        queue.Enqueue(new EmailMessage(replacedEmail, "Your FileVault email address change was undone",
            $"Hi {firstName},\n\n" +
            "The change of your FileVault account to this email address was undone from the old address, " +
            "so you no longer sign in with this one.\n\n" +
            "If that wasn't you, contact your FileVault administrator."));

    // Tells a user their account will be removed for inactivity (hosted mode). Not queued: the caller
    // sends it and has to know whether that worked. The address is only emailed if it was confirmed.
    public EmailMessage InactivityWarning(string email, string firstName, DateTime removalDueAt, int inactiveDays, string? contactEmail)
    {
        var date = removalDueAt.ToString("d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
        var contact = string.IsNullOrWhiteSpace(contactEmail) ? "" : $"To ask for a permanent account, email {contactEmail}.\n\n";
        return new EmailMessage(email, "Your FileVault account will be removed soon",
            $"Hi {firstName},\n\n" +
            "You haven't used your FileVault account for a while. FileVault is a free service with limited hosting, " +
            $"so accounts that aren't used for {inactiveDays} days are removed along with their files.\n\n" +
            $"Your account will be removed on or after {date} (UTC).\n\n" +
            "To keep it, sign in to FileVault before then.\n\n" +
            contact +
            $"{FrontendUrl}/login");
    }

    // The stored form of a token from a link, or null if it isn't shaped like one
    public static string? HashIfWellFormed(string? token) =>
        token != null && TokenFormat().IsMatch(token) ? HashToken(token) : null;

    // Use a token: the user (and the email it was sent to), or null if it's unknown, used or expired
    public static async Task<DatabaseServices.AccountTokenUse?> ConsumeAsync(string? token, string purpose, DatabaseServices db) =>
        token != null && TokenFormat().IsMatch(token)
            ? await db.ConsumeAccountTokenAsync(purpose, HashToken(token))
            : null;
}
