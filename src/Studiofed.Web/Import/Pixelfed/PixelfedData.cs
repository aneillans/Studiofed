namespace Studiofed.Web.Import.Pixelfed;

// The rows the import reads from a Pixelfed database, with only the columns it uses. Ids are Pixelfed's
// (snowflake ids for profiles and statuses). Times are UTC.

public sealed record PfUser(
    long Id,
    long? ProfileId,
    string Username,
    string? Email,
    string? PasswordHash,
    bool IsAdmin,
    string? Status,
    bool TwoFactorEnabled,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? DeletedAt);

public sealed record PfProfile(
    long Id,
    long? UserId,
    string? Domain,
    string Username,
    string? Name,
    string? Bio,
    bool IsPrivate,
    string? PrivateKey,
    string? PublicKey,
    string? RemoteUrl,
    string? InboxUrl,
    string? SharedInbox,
    string? OutboxUrl,
    string? FollowersUrl,
    string? KeyId,
    string? AvatarUrl,
    string? Status,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt,
    DateTimeOffset? LastFetchedAt,
    DateTimeOffset? DeletedAt)
{
    public bool IsLocal => string.IsNullOrEmpty(Domain);
}

public sealed record PfStatus(
    long Id,
    long ProfileId,
    string? Uri,
    string? Url,
    string? ObjectUrl,
    string? Caption,
    string? Rendered,
    string? Type,
    string? Scope,
    string? Visibility,
    long? InReplyToId,
    long? ReblogOfId,
    bool IsNsfw,
    string? CwSummary,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? EditedAt,
    DateTimeOffset? DeletedAt);

public sealed record PfMedia(
    long Id,
    long? StatusId,
    int Order,
    string? Mime,
    string? MediaPath,
    string? ThumbnailPath,
    string? CdnUrl,
    string? ThumbnailUrl,
    string? Caption,
    int? Width,
    int? Height,
    string? Blurhash,
    DateTimeOffset? DeletedAt,
    long? License = null);

/// <summary>
/// An account's settings: whether it always opens content warnings, and its compose settings (JSON holding
/// default_license, among others).
/// </summary>
public sealed record PfUserSetting(long UserId, bool AlwaysShowCw, string? ComposeSettings);

public sealed record PfLike(long Id, long ProfileId, long StatusId, bool IsComment, DateTimeOffset? CreatedAt, DateTimeOffset? DeletedAt);

/// <summary>An accepted follow: <see cref="ProfileId"/> follows <see cref="FollowingId"/>.</summary>
public sealed record PfFollower(long Id, long ProfileId, long FollowingId, DateTimeOffset? CreatedAt);

/// <summary>A follow waiting for approval. <see cref="Activity"/> is the Follow as it arrived, for remote followers.</summary>
public sealed record PfFollowRequest(long Id, long FollowerId, long FollowingId, string? Activity, bool IsRejected, DateTimeOffset? CreatedAt);

public sealed record PfAvatar(long ProfileId, string? MediaPath, string? CdnUrl, string? RemoteUrl, bool IsRemote, DateTimeOffset? DeletedAt);

public sealed record PfHashtag(long StatusId, string Name);

public sealed record PfInstance(string Domain, bool Banned);

/// <summary>
/// A Pixelfed user filter (block or mute) by one account of another. Studiofed's blocks are server-wide, so these
/// are counted, not imported.
/// </summary>
public sealed record PfUserFilter(long ProfileId, long TargetProfileId, string? Type);

/// <summary>A Pixelfed collection: <see cref="Visibility"/> is public, private or draft.</summary>
public sealed record PfCollection(long Id, long ProfileId, string? Title, string? Description, string? Visibility, DateTimeOffset? CreatedAt);

/// <summary>A post in a collection, at its place (<see cref="Order"/>).</summary>
public sealed record PfCollectionItem(long CollectionId, long Order, string? ObjectType, long ObjectId);

/// <summary>Everything the import reads from Pixelfed, loaded up front.</summary>
public sealed class PixelfedData
{
    public List<PfUser> Users { get; init; } = [];

    /// <summary>Local profiles, and the remote profiles that follow, are followed by, like, reply to or boost them.</summary>
    public List<PfProfile> Profiles { get; init; } = [];

    /// <summary>Local users' statuses, and other statuses that reply to or boost them.</summary>
    public List<PfStatus> Statuses { get; init; } = [];
    public List<PfMedia> Media { get; init; } = [];
    public List<PfLike> Likes { get; init; } = [];
    public List<PfFollower> Followers { get; init; } = [];
    public List<PfFollowRequest> FollowRequests { get; init; } = [];
    public List<PfAvatar> Avatars { get; init; } = [];
    public List<PfHashtag> Hashtags { get; init; } = [];
    public List<PfInstance> Instances { get; init; } = [];
    public List<PfUserFilter> UserFilters { get; init; } = [];
    public List<PfUserSetting> UserSettings { get; init; } = [];
    public List<PfCollection> Collections { get; init; } = [];
    public List<PfCollectionItem> CollectionItems { get; init; } = [];
}
