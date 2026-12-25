using System.Buffers.Binary;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

public sealed class RemoteGifsTests
{
    [Fact]
    public void SilentVideo_IsAGif()
        => Assert.True(Mp4.IsSilentVideo(File(Moov(Track("vide")))));

    [Fact]
    public void VideoWithSound_IsNot()
        => Assert.False(Mp4.IsSilentVideo(File(Moov(Track("vide"), Track("soun")))));

    [Fact]
    public void SoundOnly_IsNot()
        => Assert.False(Mp4.IsSilentVideo(File(Moov(Track("soun")))));

    [Fact]
    public void AnIndexCutOff_OrMissing_IsNot()
    {
        // The file's start, ending part way through its index.
        var whole = File(Moov(Track("vide")));
        Assert.False(Mp4.IsSilentVideo(whole.AsSpan(0, whole.Length - 64 - 8 - 10)));
        Assert.False(Mp4.IsSilentVideo(Box("ftyp", Encoding.ASCII.GetBytes("isom0000"))));
        Assert.False(Mp4.IsSilentVideo([]));
    }

    [Fact]
    public void BoxesWithLargeSizes_AreRead()
    {
        var payload = Track("vide");
        var large = new byte[16 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(large, 1);
        Encoding.ASCII.GetBytes("moov").CopyTo(large, 4);
        BinaryPrimitives.WriteUInt64BigEndian(large.AsSpan(8), (ulong)large.Length);
        payload.CopyTo(large, 16);

        Assert.True(Mp4.IsSilentVideo([.. Box("ftyp", new byte[8]), .. large]));
    }

    [Fact]
    public async Task Probe_AsksForTheStartOfTheFile_AndReadsTheTracks()
    {
        var http = new Files(new Dictionary<string, (HttpStatusCode, byte[])>
        {
            ["https://media.example/gif.mp4"] = (HttpStatusCode.PartialContent, File(Moov(Track("vide")))),
            ["https://media.example/talk.mp4"] = (HttpStatusCode.OK, File(Moov(Track("vide"), Track("soun")))),
            ["https://media.example/gone.mp4"] = (HttpStatusCode.NotFound, File(Moov(Track("vide")))),
        });
        var gifs = new RemoteGifs(http, NullLogger<RemoteGifs>.Instance);

        Assert.True(await gifs.IsGifAsync("https://media.example/gif.mp4"));
        Assert.False(await gifs.IsGifAsync("https://media.example/talk.mp4"));
        Assert.False(await gifs.IsGifAsync("https://media.example/gone.mp4"));
        // Not an answer: it may give the file in a while.
        Assert.Null(await gifs.IsGifAsync("https://media.example/refused.mp4"));
        Assert.All(http.Ranges, range => Assert.Equal($"bytes=0-{RemoteGifs.PrefixBytes - 1}", range));
    }

    // An MP4 laid out as Mastodon writes it: the file type, the index (moov), then the media data.
    private static byte[] File(byte[] moov) => [.. Box("ftyp", Encoding.ASCII.GetBytes("isom0000")), .. moov, .. Box("mdat", new byte[64])];

    private static byte[] Moov(params byte[][] tracks) => Box("moov", [.. Box("mvhd", new byte[100]), .. tracks.SelectMany(x => x)]);

    private static byte[] Track(string handler)
    {
        var hdlr = new byte[24];
        Encoding.ASCII.GetBytes(handler).CopyTo(hdlr, 8);
        return Box("trak", [.. Box("tkhd", new byte[84]), .. Box("mdia", [.. Box("mdhd", new byte[24]), .. Box("hdlr", hdlr), .. Box("minf", new byte[8])])]);
    }

    private static byte[] Box(string type, byte[] payload)
    {
        var box = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        payload.CopyTo(box, 8);
        return box;
    }

    private sealed class Files(Dictionary<string, (HttpStatusCode Status, byte[] Body)> files) : IHttpClientFactory
    {
        public List<string> Ranges { get; } = [];

        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler(Files owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                owner.Ranges.Add(request.Headers.Range?.ToString() ?? "");
                if (!owner._files.TryGetValue(request.RequestUri!.ToString(), out var file))
                {
                    throw new HttpRequestException("refused");
                }

                return Task.FromResult(new HttpResponseMessage(file.Status) { Content = new ByteArrayContent(file.Body) });
            }
        }

        private readonly Dictionary<string, (HttpStatusCode Status, byte[] Body)> _files = files;
    }
}
