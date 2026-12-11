using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

public sealed class AvatarsTests
{
    [Fact]
    public async Task Backfill_RemakesOlderAvatars_AndLeavesTheRest()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var storage = new InMemoryMediaStorage();
        storage.Objects["big.jpg"] = ([1, 2, 3], "image/jpeg");
        storage.Objects["wide.avatar.webp"] = ([4], "image/webp");
        storage.Objects["done.av.webp"] = ([1], "image/webp");
        storage.Objects["done.av-small.webp"] = ([1], "image/webp");
        db.LocalUsers.AddRange(
            new LocalUser { Username = "big", IconUrl = "big.jpg" },
            new LocalUser { Username = "wide", IconUrl = "wide.avatar.webp" },
            new LocalUser { Username = "done", IconUrl = "done.av.webp" },
            new LocalUser { Username = "remote", IconUrl = "https://elsewhere.example/a.png" },
            new LocalUser { Username = "missing", IconUrl = "gone.jpg" });
        await db.SaveChangesAsync();

        var shrunk = await new AvatarBackfill(db, storage, new FakeImageProcessor(), NullLogger<AvatarBackfill>.Instance).RunAsync();

        Assert.Equal(2, shrunk);
        var big = (await db.LocalUsers.SingleAsync(x => x.Username == "big")).IconUrl!;
        var wide = (await db.LocalUsers.SingleAsync(x => x.Username == "wide")).IconUrl!;
        Assert.True(Avatars.IsCurrent(big));
        Assert.True(Avatars.IsCurrent(wide));
        Assert.Equal(
            new[] { "done.av.webp", "done.av-small.webp", big, Avatars.SmallKey(big)!, wide, Avatars.SmallKey(wide)! }.Order(),
            storage.Objects.Keys.Order());
        Assert.Equal("square:200", System.Text.Encoding.UTF8.GetString(storage.Objects[Avatars.SmallKey(big)!].Content));
        Assert.Equal("gone.jpg", (await db.LocalUsers.SingleAsync(x => x.Username == "missing")).IconUrl);
    }

    [Theory]
    [InlineData("abc.av.webp", "abc.av-small.webp")]
    [InlineData("abc.avatar.webp", null)]
    [InlineData("images/a.png", null)]
    public void SmallKey_OnlyExistsForCurrentAvatars(string key, string? expected)
        => Assert.Equal(expected, Avatars.SmallKey(key));

    [Fact]
    public async Task Delete_RemovesBothPictures()
    {
        var storage = new InMemoryMediaStorage();
        storage.Objects["a.av.webp"] = ([1], "image/webp");
        storage.Objects["a.av-small.webp"] = ([1], "image/webp");
        storage.Objects["other.png"] = ([1], "image/png");

        await Avatars.DeleteAsync(storage, "a.av.webp", NullLogger.Instance, CancellationToken.None);

        Assert.Equal(["other.png"], storage.Objects.Keys.ToArray());
    }

    [Theory]
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 }, true)]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x45, 0x42, 0x50 }, true)]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, false)]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x41, 0x56, 0x45 }, false)]
    public void Animation_OnlyAsksGifAndWebpForEveryFrame(byte[] header, bool animatable)
    {
        Assert.Equal(animatable, Animation.IsAnimatable(header));
        Assert.Equal(animatable ? "[n=-1]" : "", Animation.LoadOptions(header));
    }
}
