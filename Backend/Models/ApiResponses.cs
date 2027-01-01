namespace Backend.Models
{
    // Shapes of the simple JSON responses, used to describe them in the OpenAPI docs
    public record SuccessResponse(string Success);

    public record ErrorResponse(string Error);

    // POST /user/verify-email: PasswordReset is true when confirming also made the account the first
    // administrator and replaced its password, so it has to be chosen with "Forgot password"
    public record VerifyEmailResponse(string Success, bool PasswordReset);

    public record TokenResponse(string Success);

    public record TokenUpdateResponse(string Success, string Token);

    // PendingEmail / PendingEmailExpiresAt (UTC) are left out unless an email change is waiting to be confirmed
    public record UserInfoResponse(string FirstName, string LastName, string Email, DateTime? AvatarUpdatedAt, bool EmailVerified,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? PendingEmail = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        DateTime? PendingEmailExpiresAt = null);

    // POST /user/email/change: the address now waiting to be confirmed, and when its link expires (UTC)
    public record EmailChangeRequestedResponse(string Success, string PendingEmail, DateTime ExpiresAt);

    // POST /user/email/confirm: the account's new email and a new access token carrying it
    public record EmailChangeConfirmedResponse(string Success, string Email, string Token);

    // GET /user/info in hosted mode while the first-login notice is due: the usual fields plus
    // these two (the contact address is left out when none is set)
    public record HostedUserInfoResponse(string FirstName, string LastName, string Email, DateTime? AvatarUpdatedAt, bool EmailVerified,
        bool HostedNotice,
        int HostedInactiveDays,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? HostedContactEmail,
        string? PendingEmail = null,
        DateTime? PendingEmailExpiresAt = null)
        : UserInfoResponse(FirstName, LastName, Email, AvatarUpdatedAt, EmailVerified, PendingEmail, PendingEmailExpiresAt);

    // GET /site: what the public privacy page is built from. Privacy is null on a self-hosted install
    // (the page doesn't exist there); nothing in it is per-user
    public record SiteInfoResponse(PrivacySiteInfo? Privacy);

    // Hosted mode's settings behind the privacy page. ContactEmail is left out when none is set;
    // TrashRetentionDays is how long the recycle bin keeps deleted files; LoginLocation says whether a GeoIP database is installed (the admin page can show where a sign-in came from);
    // EmailUndoDays is how long the link that undoes an email change works (and the old address is kept)
    public record PrivacySiteInfo(int InactiveDays, int WarningDays, int TrashRetentionDays, bool LoginLocation, int EmailUndoDays,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? ContactEmail);
}
