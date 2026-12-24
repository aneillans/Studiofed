using Studiofed.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Studiofed.Web.Tests;

public sealed class MediaRenditionServiceTests
{
    private const string Original = "2026/01/01/abc.jpg";

    [Theory]
    [InlineData(1, 480)]
    [InlineData(480, 480)]
    [InlineData(481, 960)]
    [InlineData(1600, 1600)]
    [InlineData(99999, 2400)]
    public void SnapWidth_RoundsUpToASupportedWidth(int requested, int expected)
    {
        Assert.Equal(expected, MediaRenditionService.SnapWidth(requested));
    }

    [Fact]
    public async Task Open_ServesStoredRendition_WithoutRendering()
    {
        var (service, storage, processor) = Build();
        storage.Objects[MediaRenditionService.KeyFor(Original, 960)] = ("stored"u8.ToArray(), "image/webp");

        using var media = await service.OpenAsync(Original, 960);

        Assert.Equal("stored", await ReadText(media!));
        Assert.Empty(processor.RenderedWidths);
    }

    [Fact]
    public async Task Open_RendersStoresAndServes_WhenMissing()
    {
        var (service, storage, processor) = Build();
        storage.Objects[Original] = ([1, 2, 3], "image/jpeg");

        using var media = await service.OpenAsync(Original, 960);

        Assert.Equal("rendition:960", await ReadText(media!));
        Assert.Equal("image/webp", media!.ContentType);
        Assert.StartsWith("\"", media.ETag);
        Assert.Equal([960], processor.RenderedWidths);
        Assert.Equal("image/webp", storage.Objects["2026/01/01/abc.jpg.w960.webp"].ContentType);
    }

    [Fact]
    public async Task LargeOriginals_RenderOneAtATime_WithoutHoldingUpTheRest()
    {
        var patience = TimeSpan.FromSeconds(20);
        using var release = new ManualResetEventSlim();
        using var started = new SemaphoreSlim(0);
        var (rendering, most) = (0, 0);
        var (service, storage, _) = Build(new FakeImageProcessor
        {
            MemoryByLength = length => length > 1 ? LargeImages.TurnBytes : 0,
            Rendering = image =>
            {
                if (image.Length > 1)
                {
                    // Only the first is held up, so any that didn't wait for it would finish at once and be seen below.
                    most = Math.Max(most, Interlocked.Increment(ref rendering));
                    if (most == 1 && !release.IsSet)
                    {
                        started.Release();
                        release.Wait(patience);
                    }

                    Interlocked.Decrement(ref rendering);
                }
            }
        });
        // More large ones than can ever render at once.
        var large = Enumerable.Range(0, Environment.ProcessorCount + 2).Select(i => $"large{i}.avif").ToList();
        large.ForEach(key => storage.Objects[key] = ([1, 2], "image/avif"));
        storage.Objects["small.jpg"] = ([1], "image/jpeg");

        var waiting = new List<Task<MediaObject?>> { Task.Run(() => service.OpenAsync(large[0], 480)) };
        Assert.True(await started.WaitAsync(patience));
        // One at a time: the in-memory store isn't safe for writes from several threads, and these wait before any.
        foreach (var key in large.Skip(1))
        {
            waiting.Add(service.OpenAsync(key, 480));
        }

        using (var small = await Task.Run(() => service.OpenAsync("small.jpg", 480)).WaitAsync(patience))
        {
            Assert.NotNull(small);
        }

        Assert.All(waiting, task => Assert.False(task.IsCompleted));
        release.Set();
        foreach (var media in await Task.WhenAll(waiting).WaitAsync(patience))
        {
            Assert.NotNull(media);
            media.Dispose();
        }

        Assert.Equal(1, most);
    }

    [Fact]
    public async Task Open_ReturnsNull_WhenOriginalMissing_OrNotAnImage()
    {
        var (missing, _, _) = Build();
        Assert.Null(await missing.OpenAsync(Original, 480));

        var (undecodable, storage, _) = Build(new FakeImageProcessor { Undecodable = true });
        storage.Objects[Original] = ("<svg/>"u8.ToArray(), "image/svg+xml");
        Assert.Null(await undecodable.OpenAsync(Original, 480));
        Assert.Empty(storage.Writes);
    }

    [Fact]
    public async Task CreateAll_RendersOnlyMissingWidths_ReadingTheOriginalOnce()
    {
        var (service, storage, processor) = Build();
        storage.Objects[Original] = ([1, 2, 3], "image/jpeg");
        storage.Objects[MediaRenditionService.KeyFor(Original, 480)] = ("old"u8.ToArray(), "image/webp");

        await service.CreateAllAsync(Original);

        Assert.Equal([960, 1600, 2400], processor.RenderedWidths);
        Assert.Single(storage.Reads, key => key == Original);
        Assert.Equal("old", System.Text.Encoding.UTF8.GetString(storage.Objects[MediaRenditionService.KeyFor(Original, 480)].Content));
    }

    private static (MediaRenditionService, InMemoryMediaStorage, FakeImageProcessor) Build(FakeImageProcessor? processor = null)
    {
        var storage = new InMemoryMediaStorage();
        processor ??= new FakeImageProcessor();
        return (new MediaRenditionService(storage, processor, NullLogger<MediaRenditionService>.Instance), storage, processor);
    }

    private static async Task<string> ReadText(MediaObject media)
    {
        using var reader = new StreamReader(media.Content);
        return await reader.ReadToEndAsync();
    }
}
