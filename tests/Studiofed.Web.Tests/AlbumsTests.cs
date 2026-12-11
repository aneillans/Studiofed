using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

public sealed class AlbumsTests
{
    [Fact]
    public async Task ManualAlbums_HoldOnlyTheOwnersPosts_InTheOwnersOrder()
    {
        var h = new Harness();
        var alice = h.User("alice");
        var bob = h.User("bob");
        var first = h.Post(alice);
        var second = h.Post(alice);
        var bobs = h.Post(bob);
        var (album, _) = await h.Albums.CreateAsync(alice.Id, new AlbumInput("Trips", "Places", "manual", null));

        Assert.Null(await h.Albums.AddAsync(album!, first.Id));
        Assert.Null(await h.Albums.AddAsync(album!, second.Id));
        Assert.Null(await h.Albums.AddAsync(album!, first.Id));
        Assert.Equal("Only your own posts can go in your albums.", await h.Albums.AddAsync(album!, bobs.Id));

        Assert.Equal([first.Id, second.Id], await IdsAsync(h, album!, PostAudience.Owner));

        Assert.NotNull(await h.Albums.ReorderAsync(album!, [second.Id]));
        Assert.Null(await h.Albums.ReorderAsync(album!, [second.Id, first.Id]));
        Assert.Equal([second.Id, first.Id], await IdsAsync(h, album!, PostAudience.Owner));

        await h.Albums.RemoveAsync(album!, second.Id);
        Assert.Equal([first.Id], await IdsAsync(h, album!, PostAudience.Owner));
    }

    [Fact]
    public async Task ManualAlbums_PageByPosition_AndStopAtTheLimit()
    {
        var h = new Harness(new AlbumOptions { MaxPosts = 3 });
        var alice = h.User("alice");
        var posts = Enumerable.Range(0, 4).Select(_ => h.Post(alice)).ToList();
        var (album, _) = await h.Albums.CreateAsync(alice.Id, new AlbumInput("All", null, null, null));
        foreach (var post in posts.Take(3))
        {
            Assert.Null(await h.Albums.AddAsync(album!, post.Id));
        }

        Assert.Equal("An album can hold at most 3 posts.", await h.Albums.AddAsync(album!, posts[3].Id));

        var (page, positions) = await h.Albums.PostsAsync(album!, PostAudience.Owner, 2, null, null);
        Assert.Equal([posts[0].Id, posts[1].Id], page.Select(x => x.Id));
        var (rest, _) = await h.Albums.PostsAsync(album!, PostAudience.Owner, 2, null, positions[posts[1].Id]);
        Assert.Equal([posts[2].Id], rest.Select(x => x.Id));
    }

    [Fact]
    public async Task TagAlbums_GatherEveryOwnPostWithAllTheTags_NewestFirst()
    {
        var h = new Harness();
        var alice = h.User("alice");
        var bob = h.User("bob");
        var older = h.Post(alice, ["street", "night"], DateTimeOffset.UtcNow.AddDays(-2));
        var newer = h.Post(alice, ["night", "street", "rain"], DateTimeOffset.UtcNow.AddDays(-1));
        h.Post(alice, ["street"]);
        h.Post(bob, ["street", "night"]);

        Assert.Equal((null, "A tag album needs at least one tag."), await h.Albums.CreateAsync(alice.Id, new AlbumInput("Nights", null, "tags", ["#", " "])));
        var (album, _) = await h.Albums.CreateAsync(alice.Id, new AlbumInput("Nights", null, "tags", ["#Street", "night"]));

        Assert.Equal(["street", "night"], album!.Tags);
        Assert.Equal([newer.Id, older.Id], await IdsAsync(h, album, PostAudience.Anyone));
        var (page, _) = await h.Albums.PostsAsync(album, PostAudience.Anyone, 10, newer.CreatedUtc, null);
        Assert.Equal([older.Id], page.Select(x => x.Id));
        Assert.Equal("Posts join a tag album by carrying its tags.", await h.Albums.AddAsync(album, older.Id));
        Assert.Equal("An album's kind can't be changed.", await h.Albums.UpdateAsync(album, new AlbumInput(null, null, "manual", null)));
    }

    [Fact]
    public async Task Albums_ShowEachViewerOnlyThePostsTheyMaySee()
    {
        var h = new Harness();
        var alice = h.User("alice");
        var open = h.Post(alice, ["x"], DateTimeOffset.UtcNow.AddMinutes(-2));
        var closed = h.Post(alice, ["x"], DateTimeOffset.UtcNow.AddMinutes(-1), PostVisibility.FollowersOnly);
        var (tagged, _) = await h.Albums.CreateAsync(alice.Id, new AlbumInput("Tagged", null, "tags", ["x"]));
        var (hidden, _) = await h.Albums.CreateAsync(alice.Id, new AlbumInput("Followers only", null, "manual", null));
        await h.Albums.AddAsync(hidden!, closed.Id);

        var anyone = await h.Albums.ViewAsync(tagged!, PostAudience.Anyone);
        var follower = await h.Albums.ViewAsync(tagged!, PostAudience.Follower);
        Assert.Equal((1, open.Id), (anyone.PostCount, anyone.Cover!.Id));
        Assert.Equal((2, closed.Id), (follower.PostCount, follower.Cover!.Id));

        Assert.Equal(["Tagged"], (await h.Albums.ListAsync(alice.Id, PostAudience.Anyone, includeEmpty: false)).Select(x => x.Album.Title));
        Assert.Equal(2, (await h.Albums.ListAsync(alice.Id, PostAudience.Owner, includeEmpty: true)).Count);
    }

    [Fact]
    public async Task Albums_CheckTheirTitleAndDescription()
    {
        var h = new Harness();
        var alice = h.User("alice");

        Assert.Equal("title is required.", (await h.Albums.CreateAsync(alice.Id, new AlbumInput("  ", null, null, null))).Error);
        Assert.Equal("title must be at most 50 characters.", (await h.Albums.CreateAsync(alice.Id, new AlbumInput(new string('a', 51), null, null, null))).Error);
        Assert.Equal("description must be at most 500 characters.", (await h.Albums.CreateAsync(alice.Id, new AlbumInput("A", new string('a', 501), null, null))).Error);
        Assert.Equal("kind must be manual or tags.", (await h.Albums.CreateAsync(alice.Id, new AlbumInput("A", null, "smart", null))).Error);
    }

    private static async Task<List<Guid>> IdsAsync(Harness h, Album album, PostAudience audience)
        => [.. (await h.Albums.PostsAsync(album, audience, 50, null, null)).Posts.Select(x => x.Id)];

    private sealed class Harness
    {
        public Harness(AlbumOptions? options = null)
        {
            Db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            Albums = new Albums(Db, Microsoft.Extensions.Options.Options.Create(options ?? new AlbumOptions()));
        }

        public AppDbContext Db { get; }
        public Albums Albums { get; }

        public LocalUser User(string username)
        {
            var user = new LocalUser { Username = username };
            Db.LocalUsers.Add(user);
            Db.SaveChanges();
            return user;
        }

        public ImagePost Post(LocalUser owner, List<string>? tags = null, DateTimeOffset? created = null, PostVisibility visibility = PostVisibility.Public)
        {
            var post = new ImagePost
            {
                OwnerId = owner.Id,
                Caption = "A photo",
                Tags = tags ?? [],
                Visibility = visibility,
                CreatedUtc = created ?? DateTimeOffset.UtcNow,
                Media = [new PostMedia { ObjectKey = $"{Guid.NewGuid():N}.jpg", ContentType = "image/jpeg" }]
            };
            Db.ImagePosts.Add(post);
            Db.SaveChanges();
            return post;
        }
    }
}
