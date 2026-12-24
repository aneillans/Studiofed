namespace Studiofed.Web.Services;

public interface IEmailQueue
{
    /// <summary>
    /// Queues a message, or returns false when there's no room. One of many (<paramref name="bulk"/>) gets only part of
    /// the queue, so a password reset doesn't have to wait for all of them.
    /// </summary>
    bool TryQueue(EmailMessage message, bool bulk = false);
    IAsyncEnumerable<EmailMessage> DequeueAsync(CancellationToken cancellationToken);
}

