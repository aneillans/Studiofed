namespace Studiofed.Web.Models;

/// <summary>
/// What a domain block does, as on Mastodon. <see cref="Suspend"/> refuses everything from the server and removes what
/// is kept from it; <see cref="Silence"/> (Mastodon's "limit") keeps it out of public timelines and makes its follows
/// need approval; <see cref="Noop"/> does neither, for a block that only rejects media or reports.
/// </summary>
public enum DomainBlockSeverity
{
    Suspend,
    Silence,
    Noop
}

/// <summary>
/// A server-wide block of a domain and its subdomains. The most specific block for a host applies, as on Mastodon.
/// </summary>
public sealed class BlockedDomain
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Domain { get; set; } = string.Empty;

    /// <summary>The private note, seen only by staff.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>The note shown with the block on the about page, when the server shows reasons.</summary>
    public string PublicComment { get; set; } = string.Empty;

    public DomainBlockSeverity Severity { get; set; } = DomainBlockSeverity.Suspend;

    /// <summary>Hide the server's images: posts from it show a link to the original instead.</summary>
    public bool RejectMedia { get; set; }

    /// <summary>Ignore reports (Flag activities) from the server.</summary>
    public bool RejectReports { get; set; }

    /// <summary>Partly mask the domain in the public list (see <see cref="Services.DomainBlocks.Obfuscate"/>).</summary>
    public bool Obfuscate { get; set; }

    /// <summary>This server's public URL when the block was made, for the Rejects and Undos the purge sends.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// When what was kept from a suspended server was removed. Null while that is still to do; set at once for other
    /// severities, and for blocks made before suspensions purged anything.
    /// </summary>
    public DateTimeOffset? PurgedUtc { get; set; }

    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}
