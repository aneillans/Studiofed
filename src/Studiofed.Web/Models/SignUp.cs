namespace Studiofed.Web.Models;

/// <summary>
/// An account being made: waiting for its email to be confirmed, for an admin's approval, or both. The account
/// itself (a <see cref="LocalUser"/>) is only created once nothing is outstanding, so nothing public exists until then.
/// </summary>
public sealed class SignUp
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Username { get; set; } = string.Empty;

    /// <summary>Lower-case username, unique among sign-ups.</summary>
    public string NormalizedUsername { get; set; } = string.Empty;

    /// <summary>Lower-case email, unique among sign-ups.</summary>
    public string Email { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;

    /// <summary>Why they want to join, for whoever reviews the application.</summary>
    public string? Reason { get; set; }

    public Guid? InviteId { get; set; }
    public Invite? Invite { get; set; }

    /// <summary>An admin has to approve the account before it's created.</summary>
    public bool NeedsApproval { get; set; }

    /// <summary>When the applicant agreed to the server rules and policies; carried onto the account.</summary>
    public DateTimeOffset? PoliciesAcceptedUtc { get; set; }

    public SignUpState State { get; set; } = SignUpState.Pending;

    /// <summary>Null until the address is confirmed (or when confirmation isn't required: set at sign-up).</summary>
    public DateTimeOffset? EmailConfirmedUtc { get; set; }

    /// <summary>SHA-256 of the confirmation link's token; null once confirmed.</summary>
    public string? ConfirmationTokenHash { get; set; }
    public int ConfirmationEmailsSent { get; set; }

    /// <summary>SHA-256 of the token in the link that lets the applicant answer an admin's question.</summary>
    public string? ReplyTokenHash { get; set; }

    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ReviewedUtc { get; set; }
    public ICollection<SignUpMessage> Messages { get; set; } = new List<SignUpMessage>();
}

public enum SignUpState
{
    /// <summary>Waiting for email confirmation or for review.</summary>
    Pending,

    /// <summary>An admin asked a question and is waiting for the applicant's answer.</summary>
    AwaitingInfo
}

/// <summary>A question from an admin, or the applicant's answer, on an application.</summary>
public sealed class SignUpMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SignUpId { get; set; }
    public bool FromAdmin { get; set; }

    /// <summary>The admin who wrote it; null for the applicant.</summary>
    public string? AuthorUsername { get; set; }
    public string Text { get; set; } = string.Empty;
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A link that lets someone sign up while registration is closed, made by a user (Mastodon's invites).</summary>
public sealed class Invite
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Code { get; set; } = string.Empty;
    public Guid CreatedById { get; set; }
    public LocalUser? CreatedBy { get; set; }

    /// <summary>A note for the maker's own reference.</summary>
    public string? Comment { get; set; }

    /// <summary>Null for no limit.</summary>
    public int? MaxUses { get; set; }
    public int Uses { get; set; }

    /// <summary>Null for never.</summary>
    public DateTimeOffset? ExpiresUtc { get; set; }

    /// <summary>People who join with it follow its maker.</summary>
    public bool AutoFollow { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;

    public bool IsUsable(DateTimeOffset now) => (MaxUses is null || Uses < MaxUses) && (ExpiresUtc is null || ExpiresUtc > now);
}

public static class SignUpLimits
{
    /// <summary>As Pixelfed's curated registration.</summary>
    public const int MaxReasonLength = 1000;
    public const int MaxMessageLength = 1000;

    /// <summary>As Mastodon's invite comment.</summary>
    public const int MaxInviteCommentLength = 420;

    /// <summary>Mastodon's choices for invite expiry, in minutes (30 minutes to a week); null is never.</summary>
    public static readonly int[] InviteExpiryMinutes = [30, 60, 360, 720, 1440, 10080];

    /// <summary>Mastodon's choices for an invite's uses; null is no limit.</summary>
    public static readonly int[] InviteMaxUses = [1, 5, 10, 25, 50, 100];
}
