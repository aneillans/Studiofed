using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;
using NetVips;
using Studiofed.Web.Controllers;
using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

/// <summary>Photo licences (API, ActivityPub, Pixelfed ids) and the watermark drawn along the bottom of served images.</summary>
public sealed class WatermarkTests
{
    private const string Domain = "studiofed.example";

    // ---- licences ----

    [Theory]
    [InlineData("cc-by-nc", PhotoLicense.CcByNc)]
    [InlineData(" CC0 ", PhotoLicense.Cc0)]
    [InlineData("all-rights-reserved", PhotoLicense.AllRightsReserved)]
    public void Licenses_ParseTheirCodes(string code, PhotoLicense expected)
    {
        Assert.True(PhotoLicenses.TryParse(code, out var license));
        Assert.Equal(expected, license);
    }

    [Fact]
    public void Licenses_TreatEmptyAsNone_AndRefuseUnknownCodes()
    {
        Assert.True(PhotoLicenses.TryParse("  ", out var none));
        Assert.Null(none);
        Assert.False(PhotoLicenses.TryParse("gpl", out _));
    }

    [Theory]
    [InlineData("https://creativecommons.org/licenses/by-nc-nd/4.0", PhotoLicense.CcByNcNd)]
    [InlineData("https://creativecommons.org/licenses/by-nc-nd/4.0/", PhotoLicense.CcByNcNd)]
    [InlineData("http://creativecommons.org/licenses/by/4.0/", PhotoLicense.CcBy)]
    [InlineData("https://rightsstatements.org/vocab/InC/1.0", PhotoLicense.AllRightsReserved)]
    [InlineData("https://example.com/my-licence", null)]
    public void Licenses_ReadFep6757Uris(string uri, PhotoLicense? expected)
        => Assert.Equal(expected, PhotoLicenses.FromUri(uri));

    [Fact]
    public void Licenses_ReadAnObjectsLicense_AsAUriAListOrALink()
    {
        static PhotoLicense? Read(string json) => PhotoLicenses.FromActivityPub(JsonDocument.Parse(json).RootElement);

        Assert.Equal(PhotoLicense.CcBySa, Read("""{"license":"https://creativecommons.org/licenses/by-sa/4.0"}"""));
        Assert.Equal(PhotoLicense.Cc0, Read("""{"license":["https://example.com/x","https://creativecommons.org/publicdomain/zero/1.0/"]}"""));
        Assert.Equal(PhotoLicense.CcByNd, Read("""{"license":{"type":"Link","href":"https://creativecommons.org/licenses/by-nd/4.0/"}}"""));
        Assert.Null(Read("""{"content":"no licence"}"""));
    }

    [Theory]
    [InlineData(null, PhotoLicense.AllRightsReserved)]
    [InlineData(0L, PhotoLicense.AllRightsReserved)]
    [InlineData(1L, PhotoLicense.AllRightsReserved)]
    [InlineData(14L, PhotoLicense.CcByNcSa)]
    [InlineData(16L, PhotoLicense.CcByNcNd)]
    [InlineData(99L, PhotoLicense.AllRightsReserved)]
    public void Licenses_MapPixelfedIds(long? id, PhotoLicense expected)
        => Assert.Equal(expected, PhotoLicenses.FromPixelfedId(id));

    // ---- watermark text ----

    [Fact]
    public void Watermark_IsTheLicence_AndOptionallyTheHandle()
    {
        var post = new ImagePost { License = PhotoLicense.CcByNc };

        Assert.Equal("CC BY-NC 4.0", Watermarks.For(post, new LocalUser { Username = "andy" }, Domain)?.Text);
        Assert.Equal("@andy@studiofed.example  ·  CC BY-NC 4.0", Watermarks.For(post, new LocalUser { Username = "andy", WatermarkHandle = true }, Domain)?.Text);
        Assert.Equal("@andy@studiofed.example", Watermarks.For(post, new LocalUser { Username = "andy", WatermarkHandle = true, WatermarkLicense = false }, Domain)?.Text);
        Assert.Null(Watermarks.For(post, new LocalUser { Username = "andy", WatermarkLicense = false }, Domain)?.Text);
        Assert.Null(Watermarks.For(post, null, Domain)?.Text);
    }

    [Fact]
    public void Watermark_TagsTellVersionsApart()
    {
        Assert.Equal(new Watermark("CC BY 4.0").Tag, new Watermark("CC BY 4.0").Tag);
        Assert.NotEqual(new Watermark("CC BY 4.0").Tag, new Watermark("CC0 1.0").Tag);
        Assert.Matches("^[0-9a-f]{10}$", new Watermark("CC BY 4.0").Tag);
        Assert.Equal("/api/media/x", Watermarks.Versioned("/api/media/x", null));
        Assert.Equal($"/api/media/x?v={new Watermark("CC0 1.0").Tag}", Watermarks.Versioned("/api/media/x", new Watermark("CC0 1.0")));
        Assert.Equal("k.jpg.w960.webp", MediaRenditionService.KeyFor("k.jpg", 960));
        Assert.Equal($"k.jpg.w960.{new Watermark("CC0 1.0").Tag}.webp", MediaRenditionService.KeyFor("k.jpg", 960, new Watermark("CC0 1.0")));
    }

    [Fact]
    public void Watermark_CarriesTheOwnersPlacement_AndItsTagChangesWithIt()
    {
        var post = new ImagePost { License = PhotoLicense.CcBy };
        var owner = new LocalUser { Username = "andy", WatermarkPosition = WatermarkPosition.BottomLeft, WatermarkStyle = WatermarkStyle.Shadow, WatermarkSize = WatermarkSize.Large };

        var watermark = Watermarks.For(post, owner, Domain);

        Assert.Equal(new Watermark("CC BY 4.0", WatermarkPosition.BottomLeft, WatermarkStyle.Shadow, WatermarkSize.Large), watermark);
        // The default look keeps the tag it had before placement was configurable; any other look gets its own.
        Assert.Equal(new Watermark("CC BY 4.0").Tag, new Watermark("CC BY 4.0", WatermarkPosition.BottomRight, WatermarkStyle.Strip, WatermarkSize.Medium).Tag);
        Assert.NotEqual(new Watermark("CC BY 4.0").Tag, watermark!.Tag);
        Assert.NotEqual(new Watermark("CC BY 4.0", Size: WatermarkSize.Small).Tag, new Watermark("CC BY 4.0", Size: WatermarkSize.Large).Tag);
    }

    [Fact]
    public async Task RemoveStale_KeepsTheCurrentRenditions_AndNothingElseThatSharesTheName()
    {
        var storage = new MemoryStorage();
        var current = new Watermark("CC BY 4.0");
        var keep = MediaRenditionService.KeysFor("a.jpg", current).Concat(["a.jpg", "a.jpg.wtf.webp", "a.jpg.w480.notatag.webp", "a.jpg2.w480.webp"]).ToList();
        var stale = MediaRenditionService.KeysFor("a.jpg").Append(MediaRenditionService.KeyFor("a.jpg", 1600, new Watermark("CC0 1.0"))).ToList();
        foreach (var key in keep.Concat(stale))
        {
            storage.Objects[key] = ([1], "image/webp");
        }

        Assert.Equal(stale.Count, await MediaRenditionService.RemoveStaleAsync(storage, "a.jpg", current));
        Assert.Equal(keep.Order(), storage.Objects.Keys.Order());

        Assert.Equal(4, await MediaRenditionService.RemoveStaleAsync(storage, "a.jpg", current, keepCurrent: false));
        Assert.Equal(["a.jpg", "a.jpg.w480.notatag.webp", "a.jpg.wtf.webp", "a.jpg2.w480.webp"], storage.Objects.Keys.Order());
    }

    [Fact]
    public async Task DeletePost_RemovesEveryStoredRendition_WhateverItsWatermark()
    {
        await using var db = TestInbox.NewDb();
        var post = Save(db, Post(new LocalUser { Username = "alice" }, PhotoLicense.CcBy));
        var (service, _, storage) = Posting(db);
        var keys = MediaRenditionService.KeysFor("orig.jpg")
            .Concat(MediaRenditionService.KeysFor("orig.jpg", new Watermark("CC BY 4.0")))
            .Concat(MediaRenditionService.KeysFor("orig.jpg", new Watermark("CC0 1.0", Style: WatermarkStyle.Box)))
            .Append("orig.jpg")
            .ToList();
        foreach (var key in keys)
        {
            storage.Objects[key] = ([1], "image/webp");
        }

        await service.DeletePostAsync(Request(), post);

        Assert.Empty(storage.Objects);
        Assert.Equal(keys.Order(), storage.Deleted.Order());
    }

    // ---- the sweep after a settings change ----

    [Fact]
    public async Task Sweep_DeletesRenditionsTheNewSettingsDontUse_QueuesTheNewOnes_AndFinishes()
    {
        await using var db = TestInbox.NewDb();
        var owner = Save(db, new LocalUser
        {
            Username = "alice",
            WatermarkHandle = true,
            WatermarkPosition = WatermarkPosition.BottomLeft,
            RenditionSweepRequestedUtc = DateTimeOffset.UtcNow,
            RenditionSweepDomain = Domain
        });
        var untouched = Save(db, new LocalUser { Username = "bob" });
        var post = Save(db, Post(owner, PhotoLicense.CcBy));
        var other = Save(db, Post(untouched, PhotoLicense.CcBy));
        other.Media[0].ObjectKey = "bob.jpg";
        await db.SaveChangesAsync();
        var storage = new MemoryStorage();
        var now = Watermarks.For(post, owner, Domain)!;
        var current = MediaRenditionService.KeysFor("orig.jpg", now).ToList();
        var stale = MediaRenditionService.KeysFor("orig.jpg", new Watermark("CC BY 4.0")).ToList();
        var bobs = MediaRenditionService.KeysFor("bob.jpg", new Watermark("CC BY 4.0", Style: WatermarkStyle.Box)).ToList();
        foreach (var key in current.Concat(stale).Concat(bobs))
        {
            storage.Objects[key] = ([1], "image/webp");
        }

        var queue = new RecordingRenditionQueue();
        var sweep = new RenditionSweep(db, storage, queue, new PublicUrls(Microsoft.Extensions.Options.Options.Create(new Studiofed.Web.Options.FederationOptions())), NullLogger<RenditionSweep>.Instance);

        Assert.Equal(1, await sweep.RunAsync());

        Assert.Equal(stale.Order(), storage.Deleted.Order());
        Assert.All(current.Concat(bobs), key => Assert.True(storage.Objects.ContainsKey(key)));
        Assert.Equal([now], queue.QueuedWatermarks);
        Assert.Equal("@alice@studiofed.example  ·  CC BY 4.0", now.Text);
        var swept = await db.LocalUsers.AsNoTracking().SingleAsync(x => x.Id == owner.Id);
        Assert.Null(swept.RenditionSweepRequestedUtc);
        Assert.Null(swept.RenditionSweepDomain);
        Assert.Equal(0, await sweep.RunAsync());
    }

    [Fact]
    public async Task Profile_ChangingHowTheWatermarkLooks_AsksForASweep_AndBadValuesAreRefused()
    {
        await using var db = TestInbox.NewDb();
        var owner = Save(db, new LocalUser { Username = "alice", Email = "a@example.com" });
        var controller = Profile(db, owner);

        Assert.IsType<ObjectResult>(await controller.Update(new UpdateProfileRequest(WatermarkPosition: "top-left"), CancellationToken.None));
        Assert.IsType<ObjectResult>(await controller.Update(new UpdateProfileRequest(WatermarkStyle: "neon"), CancellationToken.None));
        Assert.IsType<ObjectResult>(await controller.Update(new UpdateProfileRequest(WatermarkSize: "huge"), CancellationToken.None));
        _ = await controller.Update(new UpdateProfileRequest(DisplayName: "Alice"), CancellationToken.None);
        Assert.Null((await db.LocalUsers.AsNoTracking().SingleAsync()).RenditionSweepRequestedUtc);

        var ok = Assert.IsType<OkObjectResult>(await controller.Update(
            new UpdateProfileRequest(WatermarkPosition: "bottom-center", WatermarkStyle: "box", WatermarkSize: "small"), CancellationToken.None));

        var saved = await db.LocalUsers.AsNoTracking().SingleAsync();
        Assert.Equal((WatermarkPosition.BottomCenter, WatermarkStyle.Box, WatermarkSize.Small), (saved.WatermarkPosition, saved.WatermarkStyle, saved.WatermarkSize));
        Assert.NotNull(saved.RenditionSweepRequestedUtc);
        Assert.Equal(Domain, saved.RenditionSweepDomain);
        var body = JsonSerializer.Serialize(ok.Value);
        Assert.Contains("\"WatermarkPosition\":\"bottom-center\"", body);
        Assert.Contains("\"WatermarkStyle\":\"box\"", body);
        Assert.Contains("\"WatermarkSize\":\"small\"", body);
    }

    // ---- serving ----

    [Fact]
    public async Task Media_IsServedWatermarked_EvenWithoutAWidth_NeverTheCleanOriginal()
    {
        var storage = new MemoryStorage();
        storage.Objects["orig.jpg"] = ([1, 2, 3], "image/jpeg");
        await using var db = TestInbox.NewDb();
        var post = Save(db, Post(new LocalUser { Username = "andy" }, PhotoLicense.CcBy));
        var processor = new FakeImageProcessor();
        var controller = Media(db, storage, processor);

        var full = Assert.IsType<FileStreamResult>(await controller.Get(post.Id, null, false, CancellationToken.None));
        var small = Assert.IsType<FileStreamResult>(await controller.Get(post.Id, 400, false, CancellationToken.None));

        Assert.Equal("image/webp", full.ContentType);
        Assert.Equal([2400, 480], processor.RenderedWidths);
        Assert.Equal(["CC BY 4.0", "CC BY 4.0"], processor.Watermarks.Select(x => x?.Text));
        Assert.Equal("rendition:2400|CC BY 4.0", await Read(full));
        Assert.Equal("rendition:480|CC BY 4.0", await Read(small));
        Assert.True(storage.Objects.ContainsKey(MediaRenditionService.KeyFor("orig.jpg", 2400, new Watermark("CC BY 4.0"))));
    }

    [Fact]
    public async Task AnimatedMedia_IsServedMoving_WhenAskedOrWatermarkedWithoutAWidth_AndStillOtherwise()
    {
        var storage = new MemoryStorage();
        storage.Objects["orig.jpg"] = ([1, 2, 3], "image/gif");
        await using var db = TestInbox.NewDb();
        var post = Post(new LocalUser { Username = "andy" }, PhotoLicense.CcBy);
        post.Media[0].Animated = true;
        Save(db, post);
        var processor = new FakeImageProcessor { Animated = true };
        var controller = Media(db, storage, processor);

        var full = Assert.IsType<FileStreamResult>(await controller.Get(post.Id, null, false, CancellationToken.None));
        var moving = Assert.IsType<FileStreamResult>(await controller.Get(post.Id, 300, true, CancellationToken.None));
        var still = Assert.IsType<FileStreamResult>(await controller.Get(post.Id, 300, false, CancellationToken.None));

        Assert.Equal("animated:960|CC BY 4.0", await Read(full));
        Assert.Equal("animated:480|CC BY 4.0", await Read(moving));
        Assert.Equal("rendition:480|CC BY 4.0", await Read(still));
        Assert.True(storage.Objects.ContainsKey(MediaRenditionService.KeyFor("orig.jpg", 480, new Watermark("CC BY 4.0"), animated: true)));
    }

    [Fact]
    public async Task AnimatedRequests_ForStillImages_GetTheStillRendition()
    {
        var storage = new MemoryStorage();
        storage.Objects["orig.jpg"] = ([1, 2, 3], "image/jpeg");
        await using var db = TestInbox.NewDb();
        var post = Save(db, Post(new LocalUser { Username = "andy", WatermarkLicense = false }, PhotoLicense.CcBy));
        var processor = new FakeImageProcessor { Animated = true };

        var served = Assert.IsType<FileStreamResult>(await Media(db, storage, processor).Get(post.Id, 960, true, CancellationToken.None));

        Assert.Equal("rendition:960", await Read(served));
        Assert.Empty(processor.AnimatedWidths);
    }

    [Fact]
    public async Task AnimatedMedia_FallsBackToAStill_WhenNoMovingCopyCanBeMade()
    {
        var storage = new MemoryStorage();
        storage.Objects["orig.jpg"] = ([1, 2, 3], "image/gif");
        await using var db = TestInbox.NewDb();
        var post = Post(new LocalUser { Username = "andy", WatermarkLicense = false }, PhotoLicense.CcBy);
        post.Media[0].Animated = true;
        Save(db, post);

        // Animated = false: the processor refuses to make a moving copy, as for a GIF with too many frames.
        var served = Assert.IsType<FileStreamResult>(await Media(db, storage, new FakeImageProcessor()).Get(post.Id, 480, true, CancellationToken.None));

        Assert.Equal("rendition:480", await Read(served));
    }

    [Fact]
    public async Task RemoveStale_KeepsCurrentMovingCopies_AndDropsOlderOnes()
    {
        var storage = new MemoryStorage();
        var current = new Watermark("CC BY 4.0");
        var keep = MediaRenditionService.KeysFor("a.gif", current, animated: true).ToList();
        var stale = MediaRenditionService.KeysFor("a.gif", new Watermark("CC0 1.0"), animated: true).Concat(MediaRenditionService.KeysFor("a.gif", animated: true)).ToList();
        foreach (var key in keep.Concat(stale))
        {
            storage.Objects[key] = ([1], "image/webp");
        }

        var deleted = await MediaRenditionService.RemoveStaleAsync(storage, "a.gif", current);

        Assert.Equal(stale.Count, deleted);
        Assert.Equal(keep.Order(), storage.Objects.Keys.Order());
        Assert.Contains("a.gif.w480.anim.webp", stale);
    }

    [Fact]
    public void Note_CapsAWatermarkedAnimationAtItsLargestMovingCopy()
    {
        var post = Post(new LocalUser { Username = "andy" }, PhotoLicense.CcBy);
        post.Media[0].Width = 1920;
        post.Media[0].Height = 1080;
        post.Media[0].Animated = true;

        var note = JsonSerializer.SerializeToElement(new ActivityPubService(InteractionKit.Options()).BuildImageObject(Request(), post, 0, 0, 0));

        var attachment = note.GetProperty("attachment")[0];
        Assert.Equal((960, 540), (attachment.GetProperty("width").GetInt32(), attachment.GetProperty("height").GetInt32()));
    }

    [Theory]
    [InlineData(4800, 3000, 2400, 1500)]
    [InlineData(400, 20000, 328, 16383)]
    [InlineData(600, 400, 600, 400)]
    public void Note_GivesAWatermarkedImagesServedSize(int width, int height, int servedWidth, int servedHeight)
    {
        var post = Post(new LocalUser { Username = "andy" }, PhotoLicense.CcBy);
        (post.Media[0].Width, post.Media[0].Height) = (width, height);

        var note = JsonSerializer.SerializeToElement(new ActivityPubService(InteractionKit.Options()).BuildImageObject(Request(), post, 0, 0, 0));

        var attachment = note.GetProperty("attachment")[0];
        Assert.Equal((servedWidth, servedHeight), (attachment.GetProperty("width").GetInt32(), attachment.GetProperty("height").GetInt32()));
    }

    [Fact]
    public async Task Media_WithoutAWatermark_ServesTheOriginal()
    {
        var storage = new MemoryStorage();
        storage.Objects["orig.jpg"] = ([1, 2, 3], "image/jpeg");
        await using var db = TestInbox.NewDb();
        var post = Save(db, Post(new LocalUser { Username = "andy", WatermarkLicense = false }, PhotoLicense.CcBy));

        var original = Assert.IsType<FileStreamResult>(await Media(db, storage, new FakeImageProcessor()).Get(post.Id, null, false, CancellationToken.None));

        Assert.Equal("image/jpeg", original.ContentType);
    }

    // ---- posting ----

    [Fact]
    public async Task CreatePost_TakesTheOwnersDefaultLicence_AndRendersWithItsWatermark()
    {
        await using var db = TestInbox.NewDb();
        Save(db, new LocalUser { Username = "alice", DefaultLicense = PhotoLicense.CcByNcNd, WatermarkHandle = true });
        var (service, queue, _) = Posting(db);

        var byDefault = await service.CreatePostAsync(Request(), "alice", "c", [new NewMedia(File())]);
        var chosen = await service.CreatePostAsync(Request(), "alice", "c", [new NewMedia(File())], license: PhotoLicense.Cc0);

        Assert.Equal(PhotoLicense.CcByNcNd, byDefault.License);
        Assert.Equal(PhotoLicense.Cc0, chosen.License);
        Assert.Equal(["@alice@studiofed.example  ·  CC BY-NC-ND 4.0", "@alice@studiofed.example  ·  CC0 1.0"], queue.QueuedWatermarks.Select(x => x?.Text));
    }

    [Fact]
    public async Task UpdatePost_NewLicence_RendersAgain_AndDropsTheOldRenditions()
    {
        await using var db = TestInbox.NewDb();
        var post = Save(db, Post(new LocalUser { Username = "alice" }, PhotoLicense.AllRightsReserved));
        var (service, queue, storage) = Posting(db);
        // Renditions for the current licence, unmarked ones from before watermarks, and one from an even older licence.
        var current = MediaRenditionService.KeysFor("orig.jpg", new Watermark("© All rights reserved")).ToList();
        var stale = MediaRenditionService.KeysFor("orig.jpg").Append(MediaRenditionService.KeyFor("orig.jpg", 960, new Watermark("CC0 1.0"))).ToList();
        foreach (var key in current.Concat(stale).Append("orig.jpg"))
        {
            storage.Objects[key] = ([1], "image/webp");
        }

        await service.UpdatePostAsync(Request(), post, new PostEdits(Caption: "same licence"));
        Assert.Empty(queue.Queued);
        Assert.Empty(storage.Deleted);

        var edited = await service.UpdatePostAsync(Request(), post, new PostEdits(License: PhotoLicense.CcBy));

        Assert.Equal(PhotoLicense.CcBy, edited!.License);
        Assert.Equal(["CC BY 4.0"], queue.QueuedWatermarks.Select(x => x?.Text));
        Assert.Equal(current.Concat(stale).Order(), storage.Deleted.Order());
        Assert.True(storage.Objects.ContainsKey("orig.jpg"));
    }

    [Fact]
    public async Task Api_TakesALicenceOnUploadAndEdit_AndReturnsIt()
    {
        await using var db = TestInbox.NewDb();
        var owner = Save(db, new LocalUser { Username = "alice", DefaultLicense = PhotoLicense.CcByNc });
        var (posting, _, _) = Posting(db);
        var controller = new ApiImagesController(new PostgresImageRepository(db), posting, TestLikes.For(db), new PostgresAnnounceActivityRepository(db),
            new InteractionKit.Viewers(owner), new NoFollows(), Microsoft.Extensions.Options.Options.Create(new Studiofed.Web.Options.PostOptions()), TestBoosts.For(db), new SubmissionKeys(db))
        {
            ControllerContext = InteractionKit.Context()
        };

        var chosen = await controller.Upload("c", File(), null, null, null, null, null, null, null, null, null, null, "cc-by-sa", CancellationToken.None);
        var byDefault = await controller.Upload("c", File(), null, null, null, null, null, null, null, null, null, null, null, CancellationToken.None);
        Assert.IsType<ObjectResult>(await controller.Upload("c", File(), null, null, null, null, null, null, null, null, null, null, "mine", CancellationToken.None));

        var chosenId = (Guid)JsonSerializer.SerializeToElement(Assert.IsType<CreatedAtActionResult>(chosen).Value).GetProperty("Id").GetGuid();
        var defaultId = JsonSerializer.SerializeToElement(Assert.IsType<CreatedAtActionResult>(byDefault).Value).GetProperty("Id").GetGuid();
        Assert.Equal(PhotoLicense.CcBySa, (await db.ImagePosts.FindAsync(chosenId))!.License);
        Assert.Equal(PhotoLicense.CcByNc, (await db.ImagePosts.FindAsync(defaultId))!.License);

        Assert.IsType<ObjectResult>(await controller.Update(defaultId, new UpdatePostRequest(null, null, null, null, License: "mine"), CancellationToken.None));
        var ok = Assert.IsType<OkObjectResult>(await controller.Update(defaultId, new UpdatePostRequest(null, null, null, null, License: "cc0"), CancellationToken.None));

        var body = JsonSerializer.SerializeToElement(ok.Value);
        Assert.Equal("cc0", body.GetProperty("license").GetProperty("Code").GetString());
        Assert.Equal("https://creativecommons.org/publicdomain/zero/1.0/", body.GetProperty("license").GetProperty("Url").GetString());
        Assert.EndsWith($"?v={new Watermark("CC0 1.0").Tag}", body.GetProperty("mediaUrl").GetString());
        Assert.EndsWith($"?v={new Watermark("CC0 1.0").Tag}", body.GetProperty("media")[0].GetProperty("url").GetString());
    }

    // ---- federation ----

    [Fact]
    public void Note_CarriesItsLicence_AndAWatermarkedAttachment()
    {
        var post = Post(new LocalUser { Username = "andy" }, PhotoLicense.CcByNd);
        post.Media[0].Width = 4800;
        post.Media[0].Height = 3200;
        var activityPub = new ActivityPubService(InteractionKit.Options());

        var note = JsonSerializer.SerializeToElement(activityPub.BuildImageObject(Request(), post, 0, 0, 0));
        var create = JsonSerializer.SerializeToElement(activityPub.BuildCreateActivity(Request(), post));

        Assert.Equal("https://creativecommons.org/licenses/by-nd/4.0", note.GetProperty("license").GetString());
        var attachment = note.GetProperty("attachment")[0];
        Assert.Equal("image/webp", attachment.GetProperty("mediaType").GetString());
        Assert.EndsWith($"?v={new Watermark("CC BY-ND 4.0").Tag}", attachment.GetProperty("url").GetString());
        Assert.Equal((2400, 1600), (attachment.GetProperty("width").GetInt32(), attachment.GetProperty("height").GetInt32()));
        var terms = create.GetProperty("@context")[2];
        Assert.Equal("http://purl.org/dc/terms/license", terms.GetProperty("license").GetProperty("@id").GetString());
        Assert.Equal("https://w3id.org/fep/6757#preferredLicense", terms.GetProperty("preferredLicense").GetProperty("@id").GetString());
    }

    [Fact]
    public void Actor_NamesItsPreferredLicence()
    {
        var actor = JsonSerializer.SerializeToElement(new ActivityPubService(InteractionKit.Options())
            .BuildActor(Request(), new LocalUser { Username = "andy", PublicKeyPem = "pem", DefaultLicense = PhotoLicense.CcByNcNd }));

        Assert.Equal("https://creativecommons.org/licenses/by-nc-nd/4.0", actor.GetProperty("preferredLicense").GetString());
    }

    // ---- libvips ----

    [Fact]
    public void Vips_DrawsTheWatermarkAlongTheBottom_KeepingTheSize()
    {
        using var grey = Image.Black(1200, 800, bands: 3).NewFromImage(128, 128, 128);
        var processor = new VipsImageProcessor(NullLogger<VipsImageProcessor>.Instance);

        var plain = processor.CreateRendition(grey.JpegsaveBuffer(q: 95), 960);
        var marked = processor.CreateRendition(grey.JpegsaveBuffer(q: 95), 960, new Watermark("@andy@studiofed.example  ·  CC BY 4.0"));

        using var clean = Image.NewFromBuffer(plain!);
        using var image = Image.NewFromBuffer(marked!);
        Assert.Equal((clean.Width, clean.Height, clean.Bands), (image.Width, image.Height, image.Bands));
        // The top is untouched; the bottom band is darker, with lighter text in it.
        Assert.InRange(Math.Abs(image.Crop(0, 0, image.Width, 100).Avg() - clean.Crop(0, 0, clean.Width, 100).Avg()), 0, 2);
        using var band = image.Crop(0, image.Height - 12, image.Width, 12);
        Assert.True(band.Avg() < clean.Crop(0, clean.Height - 12, clean.Width, 12).Avg() - 10);
        using var textRows = image.Crop(image.Width / 2, image.Height - 30, image.Width / 2, 30);
        Assert.True(textRows.Max() > 200);
    }

    [Theory]
    [InlineData(WatermarkStyle.Strip, WatermarkPosition.BottomLeft)]
    [InlineData(WatermarkStyle.Box, WatermarkPosition.BottomLeft)]
    [InlineData(WatermarkStyle.Box, WatermarkPosition.BottomRight)]
    [InlineData(WatermarkStyle.Shadow, WatermarkPosition.BottomCenter)]
    public void Vips_PlacesTheTextWhereTheOwnerChose(WatermarkStyle style, WatermarkPosition position)
    {
        using var grey = Image.Black(1200, 800, bands: 3).NewFromImage(128, 128, 128);
        var processor = new VipsImageProcessor(NullLogger<VipsImageProcessor>.Instance);

        var marked = processor.CreateRendition(grey.JpegsaveBuffer(q: 95), 960, new Watermark("CC BY-NC 4.0", position, style));

        using var image = Image.NewFromBuffer(marked!);
        var third = image.Width / 3;
        var bottom = image.Height - 60;
        double Light(int column) { using var area = image.Crop(column * third, bottom, third, 60); return area.Max(); }
        double Dark(int column) { using var area = image.Crop(column * third, bottom, third, 60); return area.Min(); }
        var expected = position switch { WatermarkPosition.BottomLeft => 0, WatermarkPosition.BottomCenter => 1, _ => 2 };

        // White text only in the chosen third; the grey elsewhere at the bottom is untouched, except under a strip.
        Assert.True(Light(expected) > 200, $"no text in column {expected}");
        foreach (var column in Enumerable.Range(0, 3).Where(x => x != expected))
        {
            Assert.True(Light(column) < 160, $"text in column {column}");
            if (style != WatermarkStyle.Strip)
            {
                Assert.True(Dark(column) > 110, $"background drawn in column {column}");
            }
        }
    }

    // ---- helpers ----

    private static ImagePost Post(LocalUser owner, PhotoLicense license) => new()
    {
        Owner = owner,
        OwnerId = owner.Id,
        License = license,
        Caption = "c",
        Media = [new PostMedia { ObjectKey = "orig.jpg", ContentType = "image/jpeg" }]
    };

    private static HttpRequest Request() => InteractionKit.Request();

    private static IFormFile File()
        => new FormFile(new MemoryStream([1, 2, 3]), 0, 3, "file", "a.jpg") { Headers = new HeaderDictionary(), ContentType = "image/jpeg" };

    private static async Task<string> Read(FileStreamResult file)
    {
        using var reader = new StreamReader(file.FileStream);
        return await reader.ReadToEndAsync();
    }

    private static T Save<T>(Studiofed.Web.Data.AppDbContext db, T entity) where T : class
    {
        db.Add(entity);
        db.SaveChanges();
        return entity;
    }

    private static MediaController Media(Studiofed.Web.Data.AppDbContext db, MemoryStorage storage, FakeImageProcessor processor)
    {
        var renditions = new MediaRenditionService(storage, processor, NullLogger<MediaRenditionService>.Instance);
        return new MediaController(new PostgresImageRepository(db), new PostgresUserRepository(db), storage, renditions, new InteractionKit.Viewers(null), new NoFollows())
        {
            ControllerContext = InteractionKit.Context()
        };
    }

    private static ApiProfileController Profile(Studiofed.Web.Data.AppDbContext db, LocalUser user)
        => new(new InteractionKit.Viewers(user), new PostgresUserRepository(db), new PostgresFollowRequestRepository(db), new MemoryStorage(),
            new ActivityPubService(), new PostgresActivityRepository(db), NullLogger<ApiProfileController>.Instance)
        {
            ControllerContext = InteractionKit.Context()
        };

    private static (ImagePostingService Service, RecordingRenditionQueue Queue, MemoryStorage Storage) Posting(Studiofed.Web.Data.AppDbContext db)
    {
        var queue = new RecordingRenditionQueue();
        var storage = new MemoryStorage();
        var service = new ImagePostingService(
            storage,
            new PostgresImageRepository(db),
            new PostgresActivityRepository(db),
            new ActivityPubService(),
            new PostgresUserRepository(db),
            new PostgresFollowRequestRepository(db),
            new NoRelays(),
            new FakeImageProcessor(),
            new FixedMetadataReader(PhotoExif.Empty),
            queue,
            NullLogger<ImagePostingService>.Instance,
            new PostgresAnnounceActivityRepository(db),
            new NoMentions());
        return (service, queue, storage);
    }

    internal sealed class NoRelays : IRelayService
    {
        public Task<IReadOnlyList<string>> ListRelayInboxesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public object BuildRelayActor(HttpRequest request, string? publicKeyPem) => throw new NotSupportedException();
        public Task ProcessRelayInboxAsync(HttpRequest request, string payloadJson, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<RelaySubscription>> ListSubscriptionsAsync(int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    internal sealed class MemoryStorage : IMediaStorage
    {
        public Dictionary<string, (byte[] Content, string ContentType)> Objects { get; } = [];

        public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([.. Objects.Keys.Where(x => x.StartsWith(prefix, StringComparison.Ordinal))]);
        public List<string> Deleted { get; } = [];

        public Task<string> SaveAsync(IFormFile file, CancellationToken cancellationToken = default)
        {
            var key = $"{Guid.NewGuid():N}.jpg";
            Objects[key] = ([1], file.ContentType);
            return Task.FromResult(key);
        }

        public Task SaveObjectAsync(string objectKey, byte[] content, string contentType, CancellationToken cancellationToken = default)
        {
            Objects[objectKey] = (content, contentType);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default)
        {
            Deleted.Add(objectKey);
            Objects.Remove(objectKey);
            return Task.CompletedTask;
        }

        /// <summary>Runs once, before the next read.</summary>
        public Func<Task>? BeforeRead { get; set; }

        public async Task<MediaObject?> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default)
        {
            if (BeforeRead is { } hook)
            {
                BeforeRead = null;
                await hook();
            }

            return Objects.TryGetValue(objectKey, out var stored)
                ? new MediaObject(new MemoryStream(stored.Content), stored.ContentType, stored.Content.Length, null, null)
                : null;
        }
    }
}
