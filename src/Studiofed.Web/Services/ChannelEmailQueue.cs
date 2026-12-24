using System.Threading.Channels;

namespace Studiofed.Web.Services;

public sealed class ChannelEmailQueue : IEmailQueue
{
    public const int Capacity = 512;
    public const int BulkCapacity = 64;

    private readonly Channel<EmailMessage> _channel = Channel.CreateBounded<EmailMessage>(new BoundedChannelOptions(Capacity)
    {
        // A full queue refuses the message, so whoever sends it can tell; DropWrite would drop it and say it was queued.
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
        SingleWriter = false
    });

    public bool TryQueue(EmailMessage message, bool bulk = false)
        => (!bulk || _channel.Reader.Count < BulkCapacity) && _channel.Writer.TryWrite(message);

    public IAsyncEnumerable<EmailMessage> DequeueAsync(CancellationToken cancellationToken)
        => _channel.Reader.ReadAllAsync(cancellationToken);
}

