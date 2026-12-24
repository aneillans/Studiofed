namespace Studiofed.Web.Models;

public enum RemoteFollowState
{
    Pending = 0,
    Accepted = 1
}

/// <summary>A local user following someone on another server. Pending until their server sends Accept.</summary>
public sealed class RemoteFollow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid LocalUserId { get; set; }
    public LocalUser? LocalUser { get; set; }
    public Guid RemoteActorId { get; set; }
    public RemoteActor? RemoteActor { get; set; }

    /// <summary>The id of the Follow we sent, which their Accept or Reject refers to.</summary>
    public string FollowActivityId { get; set; } = string.Empty;
    public RemoteFollowState State { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? AcceptedUtc { get; set; }

    /// <summary>
    /// What the Follow and its Undo are delivered in order by (<see cref="FederatedActivity.ObjectKey"/>). It names the
    /// two accounts, not the Follow: other servers undo whatever follow the two have, so a late Undo mustn't overtake
    /// the Follow of someone followed again.
    /// </summary>
    public string ObjectKey() => $"follow:{LocalUserId:N}{KeyEnd(RemoteActorId)}";

    /// <summary>The end of every <see cref="ObjectKey"/> for this actor, whoever follows them.</summary>
    public static string KeyEnd(Guid remoteActorId) => $":{remoteActorId:N}";

    /// <summary>The id of the Undo of this follow. It names the row too: one brought over twice has the same Follow id again.</summary>
    public string UndoActivityId() => $"{FollowActivityId}/undo/{Id:N}";

    /// <summary>In the id of a follow brought over from Pixelfed, which sent the Follow itself and didn't keep its id.</summary>
    public const string ImportedId = "#follows/pixelfed-";
}
