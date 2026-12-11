namespace Studiofed.Web.Services;

public interface IEmailQueue
{
    bool TryQueue(EmailMessage message);
    IAsyncEnumerable<EmailMessage> DequeueAsync(CancellationToken cancellationToken);
}

