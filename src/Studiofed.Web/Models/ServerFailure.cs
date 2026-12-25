namespace Studiofed.Web.Models;

/// <summary>
/// A server deliveries are failing to. Removed as soon as one arrives there, or something it signed arrives here (see
/// <see cref="Services.ServerFailures"/>).
/// </summary>
public sealed class ServerFailure
{
    /// <summary>The inbox's host, with its port if it isn't the usual one.</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>On how many different days a delivery has failed.</summary>
    public int Days { get; set; }

    /// <summary>The last of those days, in UTC.</summary>
    public DateOnly LastDay { get; set; }
}
