namespace Studiofed.Web.Models;

public sealed class LocalUser : IEmojiText
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Username { get; set; } = string.Empty;
    public string? Email { get; set; }

    /// <summary>When the person agreed to the server rules, privacy policy and terms (at sign-up). Null for older and admin-made accounts.</summary>
    public DateTimeOffset? PoliciesAcceptedUtc { get; set; }
    public string? PasswordHash { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;

    /// <summary>The accounts the bio mentions, linked in the federated one. As on Mastodon, a bio notifies nobody.</summary>
    public List<PostMention> SummaryMentions { get; set; } = [];
    public string? IconUrl { get; set; }  // Avatar/profile picture
    public string? ImageUrl { get; set; }  // Banner/header image
    // Open by default, as on Mastodon; users who want to approve followers turn this off in Settings.
    public bool AutoApproveFollows { get; set; } = true;
    public UserRole Role { get; set; } = UserRole.User;

    /// <summary>Show images marked sensitive without a cover (Mastodon's "show all" media setting). Off by default, as there.</summary>
    public bool ShowSensitiveMedia { get; set; }

    /// <summary>Show posts and comments behind a content warning straight away (Mastodon's "always expand"). Off by default, as there.</summary>
    public bool ExpandContentWarnings { get; set; }

    /// <summary>Play animated images as soon as they show instead of on hover or tap. Off by default, as on Mastodon.</summary>
    public bool AutoPlayAnimations { get; set; }

    /// <summary>New posts start out marked sensitive (Mastodon's "always mark media as sensitive"). Off by default, as there.</summary>
    public bool MarkSensitiveByDefault { get; set; }

    /// <summary>The licence new posts start with (and the actor's preferredLicense). All Rights Reserved by default, as on Pixelfed.</summary>
    public PhotoLicense DefaultLicense { get; set; } = PhotoLicense.AllRightsReserved;

    /// <summary>Draw each post's licence along the bottom of its images. On by default.</summary>
    public bool WatermarkLicense { get; set; } = true;

    /// <summary>Draw the owner's handle (@name@domain) along the bottom of their images. Off by default.</summary>
    public bool WatermarkHandle { get; set; }

    /// <summary>Where the watermark sits along the bottom edge. Bottom right by default.</summary>
    public WatermarkPosition WatermarkPosition { get; set; } = WatermarkPosition.BottomRight;

    /// <summary>A strip across the bottom (the default), a box behind the text, or shadowed text alone.</summary>
    public WatermarkStyle WatermarkStyle { get; set; } = WatermarkStyle.Strip;

    public WatermarkSize WatermarkSize { get; set; } = WatermarkSize.Medium;

    /// <summary>
    /// Set when this account's watermark settings change: the rendition sweep then deletes every stored rendition of
    /// its posts that the current watermark doesn't use, and clears it. Null when there's nothing to sweep.
    /// </summary>
    public DateTimeOffset? RenditionSweepRequestedUtc { get; set; }

    /// <summary>The handle domain at the time of the request, for servers without a configured public URL.</summary>
    public string? RenditionSweepDomain { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Set while an admin has the account suspended: it can't sign in, and it and everything it posted are hidden.
    /// The account is deleted once <c>Accounts:SuspendedDeletionDays</c> have passed, as on Mastodon.
    /// </summary>
    public DateTimeOffset? SuspendedUtc { get; set; }

    /// <summary>
    /// Set when the account is deleted. The row stays behind as a tombstone, keeping the username (so nobody can take
    /// over its actor address) and the keys that sign its Delete; everything else is cleared.
    /// </summary>
    public DateTimeOffset? DeletedUtc { get; set; }

    /// <summary>Set once a deleted account's posts, images and other data have been removed.</summary>
    public DateTimeOffset? PurgedUtc { get; set; }

    /// <summary>
    /// The scheme and host the suspension or deletion came in on, for the addresses later work (the automatic deletion,
    /// its Delete) builds when <c>Federation:PublicBaseUrl</c> isn't set.
    /// </summary>
    public string? LifecycleBaseUrl { get; set; }

    /// <summary>
    /// Actor ids of this person's other accounts (ActivityPub <c>alsoKnownAs</c>). Another server checks that a
    /// <c>Move</c> to this account is listed here before moving its followers across, so a new account names its old one.
    /// </summary>
    public List<string> AlsoKnownAs { get; set; } = [];

    /// <summary>
    /// The actor id of the account this one moved to (<c>movedTo</c>), or null. A moved account can still sign in, but
    /// can't post or interact until the move is cancelled, as on Mastodon.
    /// </summary>
    public string? MovedToUri { get; set; }

    /// <summary>When the last <c>Move</c> went out, for <see cref="Options.AccountOptions.MoveCooldownDays"/>.</summary>
    public DateTimeOffset? LastMoveUtc { get; set; }

    /// <summary>Neither suspended nor deleted.</summary>
    public bool IsActive => SuspendedUtc is null && DeletedUtc is null;
    public string? PublicKeyPem { get; set; }
    public string? PrivateKeyPem { get; set; }

    /// <summary>The authenticator app's shared secret (base32): set while enrolling, in use once TotpEnabledUtc is set.</summary>
    public string? TotpSecret { get; set; }

    /// <summary>When setting up the authenticator app started, until a code from it turns it on.</summary>
    public DateTimeOffset? TotpStartedUtc { get; set; }
    public DateTimeOffset? TotpEnabledUtc { get; set; }

    /// <summary>The last 30-second step whose code was accepted, so a code can't be used twice.</summary>
    public long? TotpLastStep { get; set; }

    /// <summary>
    /// Whether signing in with a password also needs a second factor: an authenticator app or a passkey. Kept up to
    /// date by <see cref="Services.TwoFactor"/>, so reading it needs no join.
    /// </summary>
    public bool TwoFactorEnabled { get; set; }

    /// <summary>The address the account is changing to, until its owner opens the link sent there (see <see cref="Services.EmailChanges"/>).</summary>
    public string? PendingEmail { get; set; }
    public string? EmailChangeTokenHash { get; set; }

    /// <summary>When the last link sent stops working. Kept once it's used or dropped, as it also says when that was sent.</summary>
    public DateTimeOffset? EmailChangeExpiresUtc { get; set; }

    public ICollection<ImagePost> Posts { get; set; } = new List<ImagePost>();

    // Custom emoji in the text: see Services.CustomEmojis.AttachAsync.
    string IEmojiText.EmojiDomain => string.Empty;
    IEnumerable<string?> IEmojiText.EmojiTexts => [DisplayName, Summary];

    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public IReadOnlyList<CustomEmoji> Emojis { get; set; } = [];
}

