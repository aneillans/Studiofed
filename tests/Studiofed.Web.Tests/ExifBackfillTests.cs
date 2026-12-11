using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Tests;

public sealed class ExifBackfillTests
{
    [Fact]
    public async Task Run_ReadsEveryUncheckedPost_AcrossBatches_ThenStops()
    {
        var db = NewDb();
        var storage = new InMemoryMediaStorage();
        var exif = new PhotoExif { CameraModel = "TestCam 9" };
        for (var i = 0; i < 25; i++)
        {
            var post = AddPost(db, $"k{i}.jpg");
            storage.Objects[post.Cover!.ObjectKey] = ([1, 2, 3], "image/jpeg");
        }

        var checkedPost = AddPost(db, "checked.jpg", PhotoExif.Empty);
        await db.SaveChangesAsync();
        var backfill = new ExifBackfill(new PostgresImageRepository(db), storage, new FixedMetadataReader(exif));

        Assert.Equal(25, await backfill.RunAsync());
        Assert.Equal(0, await backfill.RunAsync());

        db.ChangeTracker.Clear();
        Assert.All(await db.PostMedia.Where(x => x.PostId != checkedPost.Id).ToListAsync(), image => Assert.Equal(exif, image.Exif));
        Assert.Equal(PhotoExif.Empty, (await db.PostMedia.SingleAsync(x => x.PostId == checkedPost.Id)).Exif);
        Assert.DoesNotContain("checked.jpg", storage.Reads);
    }

    [Fact]
    public async Task Run_MarksPostsWithMissingOriginals_AsChecked()
    {
        var db = NewDb();
        var post = AddPost(db, "gone.jpg");
        await db.SaveChangesAsync();
        var backfill = new ExifBackfill(new PostgresImageRepository(db), new InMemoryMediaStorage(), new FixedMetadataReader(new PhotoExif { Iso = 1 }));

        Assert.Equal(1, await backfill.RunAsync());

        db.ChangeTracker.Clear();
        Assert.Equal(PhotoExif.Empty, (await db.PostMedia.SingleAsync(x => x.PostId == post.Id)).Exif);
    }

    private static AppDbContext NewDb()
        => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static ImagePost AddPost(AppDbContext db, string key, PhotoExif? exif = null)
    {
        var post = new ImagePost { OwnerId = Guid.NewGuid(), Caption = "c", Media = [new PostMedia { ObjectKey = key, Exif = exif }] };
        db.ImagePosts.Add(post);
        return post;
    }
}
