namespace Studiofed.Web.Models;

/// <summary>
/// Tracks the detailed history of each delivery attempt for a federated activity.
/// Used for diagnostics, metrics, and dead-letter queue management.
/// </summary>
public sealed class DeliveryLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid FederatedActivityId { get; set; }
    public FederatedActivity? FederatedActivity { get; set; }
    public int AttemptNumber { get; set; }
    public DateTimeOffset AttemptedUtc { get; set; } = DateTimeOffset.UtcNow;
    public int? HttpStatusCode { get; set; }
    public string? ErrorMessage { get; set; }
    public bool Success { get; set; }
    public long? ResponseTimeMs { get; set; }  // For metrics
    public string DestinationInbox { get; set; } = string.Empty;
}

