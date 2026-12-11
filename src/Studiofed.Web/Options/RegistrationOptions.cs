namespace Studiofed.Web.Options;

/// <summary>Who may open an account, and what they go through. Defaults follow Mastodon's.</summary>
public sealed class RegistrationOptions
{
    public const string SectionName = "Registration";

    /// <summary>Closed by default, as Mastodon's <c>registrations_mode: none</c>; invites still work unless <see cref="Invites"/> is Off.</summary>
    public RegistrationMode Mode { get; set; } = RegistrationMode.Closed;

    /// <summary>Who can make invite links. Everyone by default, as Mastodon's default role can invite.</summary>
    public InvitePolicy Invites { get; set; } = InvitePolicy.Everyone;

    /// <summary>
    /// New accounts confirm their email address before they can sign in, as on Mastodon (where it can't be turned off).
    /// Only applies when <c>Email:Enabled</c> is on; without email delivery there's no way to confirm.
    /// </summary>
    public bool RequireEmailConfirmation { get; set; } = true;

    /// <summary>Applications needing approval must say why they want to join. Off by default (Mastodon's <c>require_invite_text</c>).</summary>
    public bool RequireReason { get; set; }

    /// <summary>Shown on the sign-up page when registration is closed (Mastodon's <c>closed_registrations_message</c>). Empty by default.</summary>
    public string ClosedMessage { get; set; } = string.Empty;

    /// <summary>Emails admins when an application is waiting for review, and when an applicant answers a question. On by default, as Mastodon's admin setting.</summary>
    public bool NotifyAdmins { get; set; } = true;

    /// <summary>Sign-ups whose email isn't confirmed within this many days are deleted, as Mastodon does after 7.</summary>
    public int UnconfirmedDays { get; set; } = 7;

    /// <summary>How many confirmation emails one sign-up can ask for. 5, as Pixelfed's curated registration.</summary>
    public int ConfirmationEmailLimit { get; set; } = 5;
}

public enum RegistrationMode
{
    /// <summary>Anyone can create an account.</summary>
    Open,

    /// <summary>Anyone can apply; an admin approves each account before it can be used.</summary>
    Approval,

    /// <summary>No sign-ups except through an invite (if invites are on).</summary>
    Closed
}

public enum InvitePolicy
{
    Everyone,
    Admins,
    Off
}
