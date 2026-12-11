using Studiofed.Web.Models;
using System.Threading.Channels;

namespace Studiofed.Web.Services;

/// <summary>Original object keys waiting for their renditions to be created after upload.</summary>
public interface IRenditionQueue
{
    bool TryQueue(string originalKey, Watermark? watermark = null, bool animated = false);
    IAsyncEnumerable<RenditionJob> DequeueAsync(CancellationToken cancellationToken);
}

/// <summary>
/// An image to render every width of, with the watermark its post carries (null for none), and its moving
/// renditions too when it's <paramref name="Animated"/>.
/// </summary>
public sealed record RenditionJob(string OriginalKey, Watermark? Watermark = null, bool Animated = false);

public sealed class ChannelRenditionQueue : IRenditionQueue
{
    // A dropped key is not lost work: its renditions are created on first request instead.
    private readonly Channel<RenditionJob> _channel = Channel.CreateBounded<RenditionJob>(new BoundedChannelOptions(1024)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false
    });

    public bool TryQueue(string originalKey, Watermark? watermark = null, bool animated = false)
        => _channel.Writer.TryWrite(new RenditionJob(originalKey, watermark, animated));

    public IAsyncEnumerable<RenditionJob> DequeueAsync(CancellationToken cancellationToken)
        => _channel.Reader.ReadAllAsync(cancellationToken);
}

public sealed class RenditionBackgroundService(
    IRenditionQueue queue,
    IServiceScopeFactory scopeFactory,
    ILogger<RenditionBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in queue.DequeueAsync(stoppingToken))
        {
            using var span = Telemetry.StudiofedTelemetry.Source.StartActivity("renditions create");
            span?.SetTag("studiofed.media.key", job.OriginalKey);
            try
            {
                using var scope = scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<MediaRenditionService>().CreateAllAsync(job.OriginalKey, job.Watermark, job.Animated, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Telemetry.StudiofedTelemetry.Fail(span, ex);
                logger.LogError(ex, "Failed to create renditions for {Key}", job.OriginalKey);
            }
        }
    }
}
