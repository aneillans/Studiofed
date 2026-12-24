namespace Studiofed.Web.Models;

public sealed class FollowRequest
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid LocalUserId { get; set; }
    public LocalUser? LocalUser { get; set; }

    /// <summary>
    /// Set when the follower is a user on this server. RemoteActorId then holds their local actor URL, so
    /// followers collections and counts treat them like anyone else, and RemoteInbox is empty: nothing is
    /// delivered to them over HTTP.
    /// </summary>
    public Guid? FollowerUserId { get; set; }
    public LocalUser? FollowerUser { get; set; }
    public string RemoteActorId { get; set; } = string.Empty;
    public string RemoteInbox { get; set; } = string.Empty;
    public string ActivityId { get; set; } = string.Empty;
    public bool Approved { get; set; }
    public bool Rejected { get; set; }
    public string? RejectionReason { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ApprovedUtc { get; set; }
    public DateTimeOffset? RejectedUtc { get; set; }

    /// <summary>
    /// The stored id of this server's answer to the current Follow (<paramref name="kind"/> is accept, reject,
    /// remove or reject-suspended). It names the Follow's own id, so a follower who follows again (as servers do after a Move) gets a
    /// fresh answer, while a Follow delivered twice gets the same id and isn't answered twice.
    /// </summary>
    public string ResponseActivityId(string kind)
        => $"{kind}:{Id}:{Hash(ActivityId)[..16]}";

    /// <summary>
    /// What answers to this follower are delivered in order by (<see cref="FederatedActivity.ObjectKey"/>). It names
    /// the two accounts, not the Follow: other servers apply an answer to whatever follow the two have.
    /// </summary>
    public string ObjectKey() => $"follower:{LocalUserId:N}{KeyEnd(RemoteActorId)}";

    /// <summary>The end of every <see cref="ObjectKey"/> for this follower, whoever they follow.</summary>
    public static string KeyEnd(string remoteActorId) => $":{Hash(remoteActorId)[..32]}";

    private static string Hash(string value)
        => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
}

