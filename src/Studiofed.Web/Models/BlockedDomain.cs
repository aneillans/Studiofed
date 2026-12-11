namespace Studiofed.Web.Models;

public enum DomainBlockMode
{
    BlockAll,
    SilentDrop
}

public sealed class BlockedDomain
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Domain { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public DomainBlockMode Mode { get; set; } = DomainBlockMode.BlockAll;
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

