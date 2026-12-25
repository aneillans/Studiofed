namespace Studiofed.Web.Models;

/// <summary>
/// An email still to be sent. It's removed once sent, or given up on, as its text can hold a link that works, such as a
/// password reset's.
/// </summary>
public sealed class OutgoingEmail
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Recipient { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;

    /// <summary>What its link is for, if a later email's link takes the place of this one's. See <see cref="Services.OutgoingEmails.AddLatestAsync"/>.</summary>
    public string? Topic { get; set; }

    /// <summary>One of many, such as a notice to every account: those go after everything else.</summary>
    public bool Bulk { get; set; }
    public int Attempts { get; set; }

    /// <summary>When it's next to be sent. A worker that takes it moves this on, so no other does meanwhile.</summary>
    public DateTimeOffset NextAttemptUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When it's no longer worth sending: when its link stops working, or days after it was queued.</summary>
    public DateTimeOffset ExpiresUtc { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Why the last attempt failed, without the address.</summary>
    public string? LastError { get; set; }
}
