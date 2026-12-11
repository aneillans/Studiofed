using Microsoft.Extensions.Logging.Abstractions;
using NetVips;
using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

public sealed class BlurHashTests
{
    [Fact]
    public void Encode_ASolidColour_CarriesItsColour()
    {
        var red = Enumerable.Range(0, 8 * 6).SelectMany(_ => new byte[] { 255, 0, 0 }).ToArray();

        // One component is the average colour alone: '0' (1×1), '0' (no AC range), "TI:j" (0xFF0000).
        Assert.Equal("00TI:j", BlurHash.Encode(red, 8, 6, 1, 1));
        // With Mastodon's 4×4, 'U' marks the size and the average colour is the same.
        var hash = BlurHash.Encode(red, 8, 6);
        Assert.Equal(36, hash.Length);
        Assert.Equal(('U', "TI:j"), (hash[0], hash[2..6]));
    }

    [Fact]
    public void Encode_ReflectsWhereColourIs()
    {
        // Light on the left, dark on the right, and the mirror image: same average, different components.
        static byte[] Split(bool lightLeft) => [.. Enumerable.Range(0, 16 * 16).SelectMany(i => (i % 16 < 8) == lightLeft ? new byte[] { 240, 240, 240 } : new byte[] { 20, 20, 20 })];

        var left = BlurHash.Encode(Split(true), 16, 16);
        var right = BlurHash.Encode(Split(false), 16, 16);

        Assert.Equal(left[2..6], right[2..6]);
        Assert.NotEqual(left[6..], right[6..]);
    }

    [Fact]
    public void Encode_RefusesTooFewPixels()
        => Assert.Throws<ArgumentException>(() => BlurHash.Encode(new byte[10], 4, 4));

    [Fact]
    public void Vips_ComputesAHash_ForARealImage_AndNoneForOtherData()
    {
        using var image = Image.Black(300, 200, bands: 3).NewFromImage(30, 120, 200);
        var processor = new VipsImageProcessor(NullLogger<VipsImageProcessor>.Instance);

        var hash = processor.ComputeBlurHash(new MemoryStream(image.JpegsaveBuffer()));

        Assert.NotNull(hash);
        Assert.Equal(36, hash.Length);
        Assert.Null(processor.ComputeBlurHash(new MemoryStream("not an image"u8.ToArray())));
    }

    [Fact]
    public async Task Backfill_FillsInMissingHashes_AndLeavesUnreadableImages()
    {
        await using var db = TestInbox.NewDb();
        var owner = InteractionKit.AddUser(db, "alice");
        var post = InteractionKit.AddPost(db, owner);
        var missing = post.Media.Single();
        var gone = new PostMedia { PostId = post.Id, Position = 1, ObjectKey = "gone.jpg", ContentType = "image/jpeg" };
        var kept = new PostMedia { PostId = post.Id, Position = 2, ObjectKey = "kept.jpg", ContentType = "image/jpeg", BlurHash = "existing" };
        db.PostMedia.AddRange(gone, kept);
        await db.SaveChangesAsync();
        var storage = new InMemoryMediaStorage();
        storage.Objects[missing.ObjectKey] = ([1, 2, 3], "image/jpeg");
        storage.Objects["kept.jpg"] = ([1, 2, 3], "image/jpeg");

        var filled = await new BlurHashBackfill(db, storage, new FakeImageProcessor()).RunAsync();

        Assert.Equal(1, filled);
        Assert.Equal("LKO2?U%2Tw=w]~RBVZRi};RPxuwH", (await db.PostMedia.FindAsync(missing.Id))!.BlurHash);
        Assert.Null((await db.PostMedia.FindAsync(gone.Id))!.BlurHash);
        Assert.Equal("existing", (await db.PostMedia.FindAsync(kept.Id))!.BlurHash);
    }
}
