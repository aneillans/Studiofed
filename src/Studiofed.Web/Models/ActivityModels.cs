namespace Studiofed.Web.Models;

/// <summary>
/// A like of a local post: by a remote actor (from their Like activity) or by a local user. Exactly one of
/// <see cref="RemoteActorId"/> and <see cref="LocalUserId"/> is set, and each liker likes a post once.
/// </summary>
public sealed class LikeActivity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PostId { get; set; }
    public ImagePost? Post { get; set; }

    /// <summary>The remote liker's actor URI; null for a local user's like.</summary>
    public string? RemoteActorId { get; set; }

    /// <summary>The local liker; null for a remote actor's like.</summary>
    public Guid? LocalUserId { get; set; }
    public LocalUser? LocalUser { get; set; }

    /// <summary>The remote Like's id, so an Undo can name it; a generated id for a local like.</summary>
    public string ActivityId { get; set; } = string.Empty;
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A local user's like of a post kept from another server, sent there as a Like activity.</summary>
public sealed class RemotePostLike
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RemotePostId { get; set; }
    public RemotePost? RemotePost { get; set; }
    public Guid LocalUserId { get; set; }
    public LocalUser? LocalUser { get; set; }

    /// <summary>The id of the Like we sent, which an unlike's Undo names.</summary>
    public string ActivityId { get; set; } = string.Empty;
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// A local user's boost (ActivityPub Announce) of a remote post. The post is kept while the boost lasts.
/// </summary>
public sealed class RemotePostBoost
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RemotePostId { get; set; }
    public RemotePost? RemotePost { get; set; }
    public Guid LocalUserId { get; set; }
    public LocalUser? LocalUser { get; set; }

    /// <summary>The id of the Announce we sent, which an unboost's Undo names.</summary>
    public string ActivityId { get; set; } = string.Empty;
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// A boost (ActivityPub Announce) of a local post, by a remote actor or a local user.
/// </summary>
public sealed class AnnounceActivity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PostId { get; set; }
    public ImagePost? Post { get; set; }

    /// <summary>The remote booster's actor URI; null for a local user's boost.</summary>
    public string? RemoteActorId { get; set; }

    /// <summary>The local booster; null for a remote actor's boost.</summary>
    public Guid? LocalUserId { get; set; }
    public LocalUser? LocalUser { get; set; }

    /// <summary>The Announce's id, which an Undo names: the remote one received, or the one we sent.</summary>
    public string ActivityId { get; set; } = string.Empty;
    public string? Content { get; set; }  // Optional caption/commentary
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Represents a Delete activity in the Fediverse.
/// Used when a post or account is deleted by the owner.
/// </summary>
public sealed class DeleteActivity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? PostId { get; set; }
    public ImagePost? Post { get; set; }
    public string ActorId { get; set; } = string.Empty;
    public string ActivityId { get; set; } = string.Empty;
    public string DeletedObjectId { get; set; } = string.Empty;  // URL of deleted object
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Represents an Update activity in the Fediverse.
/// Used when a post or profile is edited.
/// </summary>
public sealed class UpdateActivity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? PostId { get; set; }
    public ImagePost? Post { get; set; }
    public string ActorId { get; set; } = string.Empty;
    public string ActivityId { get; set; } = string.Empty;
    public string UpdatedObjectId { get; set; } = string.Empty;  // URL of updated object
    public string UpdatedContent { get; set; } = string.Empty;   // New content/caption
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Represents an Undo activity in the Fediverse.
/// Used to undo a previous action (like, announce, follow, etc.).
/// </summary>
public sealed class UndoActivity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ActorId { get; set; } = string.Empty;
    public string ActivityId { get; set; } = string.Empty;
    public string UndoActivityType { get; set; } = string.Empty;  // "Like", "Announce", "Follow", etc.
    public string UndoActivityId { get; set; } = string.Empty;    // ID of the activity being undone
    public Guid? PostId { get; set; }
    public ImagePost? Post { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

