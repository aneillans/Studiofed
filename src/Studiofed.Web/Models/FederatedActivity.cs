namespace Studiofed.Web.Models;

public enum ActivityDirection
{
    Inbound,
    Outbound
}

public sealed class FederatedActivity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ActivityId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = string.Empty;
    public ActivityDirection Direction { get; set; }
    public string? DestinationInbox { get; set; }

    /// <summary>
    /// What an outbound activity is about, such as a post's id. Activities with the same key go to an inbox one at a
    /// time, oldest first: a later one waits until those before it are delivered or given up on.
    /// </summary>
    public string? ObjectKey { get; set; }

    /// <summary>
    /// The id of the actor elsewhere this is for, when it's for that one alone (a Follow, the answer to one, a mention).
    /// It can then go to their new inbox if their server gives them another. Null for what goes to a whole server or a relay.
    /// </summary>
    public string? RecipientActorId { get; set; }
    public int DeliveryAttempts { get; set; }
    public string DeliveryStatus { get; set; } = "pending";
    public DateTimeOffset? DeliveredUtc { get; set; }
    public DateTimeOffset? NextRetryUtc { get; set; }  // For retry scheduling

    /// <summary>
    /// Set while a delivery worker holds this activity, so other replicas skip it. Cleared when the attempt is
    /// recorded; a worker that dies leaves it to expire, and the activity is picked up again then.
    /// </summary>
    public DateTimeOffset? ClaimedUntilUtc { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// The W3C traceparent of the work that queued this activity (an API request, say), so its delivery shows in
    /// that trace. Set by <see cref="Data.AppDbContext"/> when an outbound activity is saved inside a trace.
    /// </summary>
    public string? TraceParent { get; set; }

    // Navigation property
    public ICollection<DeliveryLog> DeliveryLogs { get; set; } = new List<DeliveryLog>();
}

