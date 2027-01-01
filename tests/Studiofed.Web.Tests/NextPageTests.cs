using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

/// <summary>Following the Link header through each list of posts shows every post once and then stops.</summary>
public sealed class NextPageTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task Feed_WithAnOldPostBoostedToday_MissesNothing(int limit)
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var posts = Posts(db, alice, 6);
        // The oldest post is now the newest entry. Going on from when it was posted would skip the other five.
        Boost(db, alice, posts[^1], Start.AddDays(1));

        var (pages, _) = await WalkAsync(db, alice, (feed, before, _) => feed.Feed.Get(limit, before, CancellationToken.None));

        Assert.Equal([posts[^1].Id, .. posts.Take(5).Select(p => p.Id)], pages.SelectMany(x => x).Distinct());
    }

    [Fact]
    public async Task Feed_WhenOnePostIsBoostedByMany_MissesNothing()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var posts = Posts(db, alice, 6);
        for (var i = 0; i < 8; i++)
        {
            var friend = AddUser(db, $"friend{i}");
            db.FollowRequests.Add(new FollowRequest { LocalUserId = friend.Id, FollowerUserId = alice.Id, RemoteActorId = $"{Base}/users/alice", ActivityId = $"f{i}", Approved = true });
            Boost(db, friend, posts[0], Start.AddDays(2).AddMinutes(-i));
            // Older than those, and newer than every post: a page cut short by the boosts above must not go past it.
            Boost(db, friend, posts[3], Start.AddDays(1).AddMinutes(-i));
        }

        var (pages, _) = await WalkAsync(db, alice, (lists, before, _) => lists.Feed.Get(3, before, CancellationToken.None));

        var seen = pages.SelectMany(x => x).Distinct().ToList();
        Assert.Equal(posts.Select(p => p.Id).Order(), seen.Order());
        Assert.Equal([posts[0].Id, posts[3].Id], seen.Where(id => id == posts[0].Id || id == posts[3].Id));
    }

    [Theory]
    [InlineData(2, 3)]
    [InlineData(3, 2)]
    [InlineData(5, 1)]
    public async Task PublicLists_StopAtTheLastPage(int limit, int expectedPages)
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var posts = Posts(db, alice, 5).Select(p => p.Id).ToList();

        foreach (var list in new Func<Lists, DateTimeOffset?, int?, Task<IActionResult>>[]
        {
            (lists, before, _) => lists.Images.List(limit, "tag", before, CancellationToken.None),
            (lists, before, _) => lists.Images.ListForUser("alice", limit, before, false, CancellationToken.None),
            (lists, before, _) => lists.Images.ListForUser("alice", limit, before, true, CancellationToken.None),
            (lists, before, _) => lists.Timelines.Federated(limit, "tag", before, CancellationToken.None)
        })
        {
            var (pages, _) = await WalkAsync(db, alice, list);
            Assert.Equal(expectedPages, pages.Count);
            Assert.Equal(posts, pages.SelectMany(x => x));
        }
    }

    [Fact]
    public async Task UsersBoosts_ArePagedByWhenTheyWereBoosted()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var posts = Posts(db, alice, 5);
        Boost(db, alice, posts[4], Start.AddDays(1));

        var (pages, _) = await WalkAsync(db, alice, (lists, before, _) => lists.Images.ListForUser("alice", 1, before, true, CancellationToken.None));

        Assert.Equal([posts[4].Id, .. posts.Take(4).Select(p => p.Id)], pages.SelectMany(x => x).Distinct());
    }

    [Theory]
    [InlineData("manual", "after")]
    [InlineData("tags", "before")]
    public async Task Albums_GoOnByTheirOwnOrder(string kind, string cursor)
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var posts = Posts(db, alice, 5).Select(p => p.Id).ToList();
        var albums = new Albums(db, Microsoft.Extensions.Options.Options.Create(new AlbumOptions()));
        var (album, _) = await albums.CreateAsync(alice.Id, new AlbumInput("All", null, kind, kind == "tags" ? ["tag"] : null));
        if (kind == "manual")
        {
            posts.Reverse();
            foreach (var id in posts)
            {
                await albums.AddAsync(album!, id);
            }
        }

        var (pages, links) = await WalkAsync(db, alice, (lists, before, after) => lists.Albums.Posts(album!.Id, 2, before, after, CancellationToken.None));

        Assert.Equal(posts, pages.SelectMany(x => x));
        Assert.Equal(3, pages.Count);
        Assert.All(links, x => Assert.Contains($"{cursor}=", x));
    }

    [Fact]
    public void TheLink_KeepsTheRestOfTheQuery_AndReplacesTheCursor()
    {
        var request = Request();
        request.Path = "/api/images/user/zoë";
        request.QueryString = new("?limit=2&Before=2026-01-01&boosts=true&tag=a%26b");

        NextPage.SetLink(request, new DateTimeOffset(2026, 12, 1, 14, 0, 0, TimeSpan.FromHours(2)).AddTicks(1234560));

        Assert.Equal(
            "</api/images/user/zo%C3%AB?limit=2&boosts=true&tag=a%26b&before=2026-12-01T12%3A00%3A00.1234560Z>; rel=\"next\"",
            request.HttpContext.Response.Headers.Link.ToString());
    }

    // Newest first.
    private static List<ImagePost> Posts(AppDbContext db, LocalUser owner, int count)
        => [.. Enumerable.Range(0, count).Select(i =>
        {
            var post = AddPost(db, owner);
            post.CreatedUtc = Start.AddHours(-i);
            post.Tags = ["tag"];
            db.SaveChanges();
            return post;
        })];

    private static void Boost(AppDbContext db, LocalUser booster, ImagePost post, DateTimeOffset at)
    {
        db.AnnounceActivities.Add(new AnnounceActivity { PostId = post.Id, LocalUserId = booster.Id, ActivityId = $"{Guid.NewGuid():N}", CreatedUtc = at });
        db.SaveChanges();
    }

    private sealed record Lists(ApiFeedController Feed, ApiTimelinesController Timelines, ApiImagesController Images, ApiAlbumsController Albums);

    private static async Task<(List<List<Guid>> Pages, List<string> Links)> WalkAsync(
        AppDbContext db, LocalUser viewer, Func<Lists, DateTimeOffset?, int?, Task<IActionResult>> get)
    {
        List<List<Guid>> pages = [];
        List<string> links = [];
        DateTimeOffset? before = null;
        int? after = null;
        while (true)
        {
            Assert.True(pages.Count < 20, "The pages don't end.");
            var context = Context();
            var (auth, likes, boosts, images) = (new Viewers(viewer), TestLikes.For(db), TestBoosts.For(db), new PostgresImageRepository(db));
            var lists = new Lists(
                new(db, auth, likes, boosts) { ControllerContext = context },
                new(db, images, auth, likes, boosts, InteractionKit.Options()) { ControllerContext = context },
                new(images, null!, likes, new PostgresAnnounceActivityRepository(db), auth, FollowsFor(db), Microsoft.Extensions.Options.Options.Create(new PostOptions()), boosts, new SubmissionKeys(db)) { ControllerContext = context },
                new(new Albums(db, Microsoft.Extensions.Options.Options.Create(new AlbumOptions())), new PostgresUserRepository(db), FollowsFor(db), likes, auth, boosts) { ControllerContext = context });
            pages.Add([.. JsonArray(await get(lists, before, after)).Select(x => x.GetProperty("id").GetGuid())]);

            var link = context.HttpContext.Response.Headers.Link.ToString();
            if (link.Length == 0)
            {
                return (pages, links);
            }

            links.Add(link);
            var query = QueryHelpers.ParseQuery(link[link.IndexOf('?')..link.IndexOf('>')]);
            before = query.TryGetValue("before", out var b) ? DateTimeOffset.Parse(b!, CultureInfo.InvariantCulture) : null;
            after = query.TryGetValue("after", out var a) ? int.Parse(a!, CultureInfo.InvariantCulture) : null;
        }
    }
}
