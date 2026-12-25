using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;

namespace Studiofed.Web.Services;

/// <summary>
/// Tells a GIF from a video among a remote post's MP4 attachments. Mastodon turns uploaded GIFs into MP4s and sends
/// them as plain <c>video/mp4</c> documents; what marks them as GIFs there is having no audio track. Studiofed uses
/// the same test, so those posts show here as animated images while real videos are still left out.
/// </summary>
public interface IRemoteGifs
{
    /// <summary>Null when it couldn't be checked: its server didn't answer, or didn't give the file.</summary>
    Task<bool?> IsGifAsync(string url, CancellationToken cancellationToken = default);
}

public sealed class RemoteGifs(IHttpClientFactory httpClientFactory, ILogger<RemoteGifs> logger) : IRemoteGifs
{
    /// <summary>
    /// How much of the file is read. Mastodon writes the index (moov) at the start of its MP4s, and a GIF-length
    /// clip's index is a few kilobytes; a file whose index isn't in this much is treated as a video.
    /// </summary>
    public const int PrefixBytes = 512 * 1024;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public async Task<bool?> IsGifAsync(string url, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(0, PrefixBytes - 1);
            using var response = await httpClientFactory.CreateClient(FederationNetwork.FetchClient)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                // Gone is an answer; anything else can pass.
                return response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone ? false : null;
            }

            // A server that ignores Range sends the whole file; only the start is read either way.
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[PrefixBytes];
            var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, timeout.Token);
            return Mp4.IsSilentVideo(buffer.AsSpan(0, read));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogDebug(ex, "Could not read the MP4 at {Url}", url);
            return null;
        }
    }
}

/// <summary>Just enough of the ISO base media format (MP4) to list a file's track types.</summary>
public static class Mp4
{
    /// <summary>
    /// Whether the file's index (moov), found in <paramref name="data"/>, has a video track and no sound track.
    /// False when the index isn't there in full.
    /// </summary>
    public static bool IsSilentVideo(ReadOnlySpan<byte> data)
    {
        if (Find(data, "moov"u8) is not { } moov)
        {
            return false;
        }

        var (video, sound) = (false, false);
        foreach (var trak in Children(data.Slice(moov.Start, moov.Length), "trak"u8))
        {
            var track = data.Slice(moov.Start, moov.Length).Slice(trak.Start, trak.Length);
            if (Find(track, "mdia"u8) is not { } mdia || Find(track.Slice(mdia.Start, mdia.Length), "hdlr"u8) is not { } hdlr)
            {
                continue;
            }

            // hdlr: version and flags (4 bytes), pre_defined (4), then the handler type.
            var handler = track.Slice(mdia.Start, mdia.Length).Slice(hdlr.Start, hdlr.Length);
            if (handler.Length < 12)
            {
                continue;
            }

            var type = handler.Slice(8, 4);
            video |= type.SequenceEqual("vide"u8);
            sound |= type.SequenceEqual("soun"u8);
        }

        return video && !sound;
    }

    /// <summary>The first box of this type among the boxes in <paramref name="data"/>, as its payload's place.</summary>
    private static (int Start, int Length)? Find(ReadOnlySpan<byte> data, ReadOnlySpan<byte> type)
    {
        foreach (var box in Children(data, type))
        {
            return box;
        }

        return null;
    }

    private static List<(int Start, int Length)> Children(ReadOnlySpan<byte> data, ReadOnlySpan<byte> type)
    {
        var found = new List<(int, int)>();
        var offset = 0;
        while (offset + 8 <= data.Length)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
            var header = 8;
            if (size == 1)
            {
                if (offset + 16 > data.Length)
                {
                    break;
                }

                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.Slice(offset + 8, 8));
                header = 16;
            }
            else if (size == 0)
            {
                // Runs to the end of the file, so it can't be whole here unless the data is the whole file.
                size = data.Length - offset;
            }

            if (size < header || offset + size > data.Length)
            {
                // Cut off: a box that isn't all here can't be read, and nothing after it is here either.
                break;
            }

            if (data.Slice(offset + 4, 4).SequenceEqual(type))
            {
                found.Add((offset + header, (int)size - header));
            }

            offset += (int)size;
        }

        return found;
    }
}
