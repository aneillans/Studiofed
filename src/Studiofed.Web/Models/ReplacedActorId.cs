namespace Studiofed.Web.Models;

/// <summary>
/// An id a remote actor had until its server gave it another. Requests that read the old one, or the inbox that went with
/// it, can still be saving with them, so what names it is looked for again a while later: see
/// <see cref="Services.ReplacedActorIds"/>. Removed after the last look.
/// </summary>
public sealed class ReplacedActorId
{
    /// <summary>The id it had.</summary>
    public string OldUri { get; set; } = string.Empty;

    /// <summary>The id it has now.</summary>
    public string NewUri { get; set; } = string.Empty;

    /// <summary>The inboxes it had, if what's still to go to them is the actor's to redirect.</summary>
    public string? OldInbox { get; set; }
    public string? OldSharedInbox { get; set; }

    /// <summary>Accounts here whose deliveries aren't redirected.</summary>
    public List<string> Except { get; set; } = [];
    public DateTimeOffset ReplacedUtc { get; set; }

    /// <summary>When to look next.</summary>
    public DateTimeOffset DueUtc { get; set; }
}
