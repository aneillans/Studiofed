using System.Text.Json;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

public sealed class LocalBoostsTests
{
    private const string Public = "https://www.w3.org/ns/activitystreams#Public";

    // ---- boosting posts here ----

    [Fact]
    public async Task Boost_StoresOneBoost_AndSendsAnAnnounceToEachFollowerElsewhere()
    {
        var (db, boosts) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        AddRemoteFollower(db, bob, Carol);
        AddRemoteFollower(db, bob, Dave);
        AddRemoteFollower(db, bob, "https://pending.example/users/eve", approved: false);
        AddLocalFollower(db, bob, AddUser(db, "frank"));
        var post = await PostWithOwnerAsync(db, alice);

        Assert.Equal(new BoostStats(1, true), await boosts.BoostAsync(Request(), Viewer(bob), post));
        Assert.Equal(new BoostStats(1, true), await boosts.BoostAsync(Request(), Viewer(bob), post));

        var boost = await db.AnnounceActivities.SingleAsync();
        Assert.Equal(bob.Id, boost.LocalUserId);
        Assert.Null(boost.RemoteActorId);
        Assert.StartsWith($"{Base}/users/bob#boosts/", boost.ActivityId);

        var sent = await db.FederatedActivities.ToListAsync();
        Assert.Equal([$"{Dave}/inbox", $"{Carol}/inbox"], sent.Select(x => x.DestinationInbox).Order());
        Assert.All(sent, x => Assert.Equal("Announce", x.Type));
        Assert.All(sent, x => Assert.Equal("bob", x.Username));

        var announce = JsonDocument.Parse(sent[0].PayloadJson).RootElement;
        Assert.Equal("Announce", announce.GetProperty("type").GetString());
        Assert.Equal(boost.ActivityId, announce.GetProperty("id").GetString());
        Assert.Equal($"{Base}/users/bob", announce.GetProperty("actor").GetString());
        Assert.Equal(PostUri(post), announce.GetProperty("object").GetString());
        Assert.Equal([Public], Strings(announce, "to"));
        Assert.Equal([$"{Base}/users/bob/followers", $"{Base}/users/alice"], Strings(announce, "cc"));
        Assert.True(announce.TryGetProperty("@context", out _));
    }

    [Fact]
    public async Task BoostingYourOwnPost_LeavesYouOutOfCc()
    {
        var (db, boosts) = New();
        var alice = AddUser(db, "alice");
        AddRemoteFollower(db, alice, Carol);
        var post = await PostWithOwnerAsync(db, alice);

        Assert.Equal(new BoostStats(1, true), await boosts.BoostAsync(Request(), Viewer(alice), post));

        var announce = JsonDocument.Parse((await db.FederatedActivities.SingleAsync()).PayloadJson).RootElement;
        Assert.Equal([$"{Base}/users/alice/followers"], Strings(announce, "cc"));
    }

    [Fact]
    public async Task BoostOfAnUnlistedPost_IsAddressedToFollowers_WithThePublicInCc()
    {
        var (db, boosts) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        AddRemoteFollower(db, bob, Carol);
        var post = await PostWithOwnerAsync(db, alice, PostVisibility.Unlisted);

        await boosts.BoostAsync(Request(), Viewer(bob), post);

        var announce = JsonDocument.Parse((await db.FederatedActivities.SingleAsync()).PayloadJson).RootElement;
        Assert.Equal([$"{Base}/users/bob/followers"], Strings(announce, "to"));
        Assert.Equal([Public, $"{Base}/users/alice"], Strings(announce, "cc"));
    }

    [Fact]
    public async Task Unboost_SendsAnUndoOfTheAnnounce_AndBoostingAgainSendsANewOne()
    {
        var (db, boosts) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        AddRemoteFollower(db, bob, Carol);
        var post = await PostWithOwnerAsync(db, alice);
        await boosts.BoostAsync(Request(), Viewer(bob), post);
        var first = (await db.AnnounceActivities.SingleAsync()).ActivityId;

        Assert.Equal(new BoostStats(0, false), await boosts.UnboostAsync(Request(), Viewer(bob), post));
        Assert.Equal(new BoostStats(0, false), await boosts.UnboostAsync(Request(), Viewer(bob), post));

        Assert.Empty(db.AnnounceActivities);
        var undo = await db.FederatedActivities.SingleAsync(x => x.Type == "Undo");
        Assert.Equal($"{Carol}/inbox", undo.DestinationInbox);
        var undone = JsonDocument.Parse(undo.PayloadJson).RootElement.GetProperty("object");
        Assert.Equal(first, undone.GetProperty("id").GetString());
        Assert.Equal("Announce", undone.GetProperty("type").GetString());
        Assert.Equal($"{Base}/users/bob", undone.GetProperty("actor").GetString());
        Assert.Equal(PostUri(post), undone.GetProperty("object").GetString());

        Assert.Equal(new BoostStats(1, true), await boosts.BoostAsync(Request(), Viewer(bob), post));
        var second = (await db.AnnounceActivities.SingleAsync()).ActivityId;
        Assert.NotEqual(first, second);
        Assert.Equal(2, await db.FederatedActivities.CountAsync(x => x.Type == "Announce"));
    }

    [Fact]
    public async Task ForPosts_CountsBoostsFromHereAndElsewhere_AndMarksTheViewersOwn()
    {
        var (db, boosts) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var boosted = await PostWithOwnerAsync(db, alice);
        var other = await PostWithOwnerAsync(db, alice);
        await boosts.BoostAsync(Request(), Viewer(bob), boosted);
        db.AnnounceActivities.Add(new AnnounceActivity { PostId = boosted.Id, RemoteActorId = Carol, ActivityId = "c1" });
        await db.SaveChangesAsync();

        var forBob = await boosts.ForPostsAsync([boosted.Id, other.Id], bob.Id);

        Assert.Equal(new BoostStats(2, true), forBob[boosted.Id]);
        Assert.Equal(new BoostStats(0, false), forBob[other.Id]);
        Assert.Equal(new BoostStats(2, false), (await boosts.ForPostsAsync([boosted.Id], null))[boosted.Id]);
    }

    // ---- boosting remote posts ----

    [Fact]
    public async Task BoostRemote_SendsTheAnnounceToFollowersAndTheAuthor_Once()
    {
        var (db, boosts) = New();
        var bob = AddUser(db, "bob");
        AddRemoteFollower(db, bob, Carol);
        AddRemoteFollower(db, bob, Dave);
        var post = AddRemotePost(db);

        Assert.Equal(new BoostStats(1, true), await boosts.BoostRemoteAsync(Request(), Viewer(bob), post));
        Assert.Equal(new BoostStats(1, true), await boosts.BoostRemoteAsync(Request(), Viewer(bob), post));

        // Carol wrote the post and follows bob: her inbox gets it once.
        var sent = await db.FederatedActivities.ToListAsync();
        Assert.Equal([$"{Dave}/inbox", $"{Carol}/inbox"], sent.Select(x => x.DestinationInbox).Order());
        var announce = JsonDocument.Parse(sent[0].PayloadJson).RootElement;
        Assert.Equal(post.Uri, announce.GetProperty("object").GetString());
        Assert.Equal([$"{Base}/users/bob/followers", Carol], Strings(announce, "cc"));
        Assert.Equal((await db.RemotePostBoosts.SingleAsync()).ActivityId, announce.GetProperty("id").GetString());
    }

    [Fact]
    public async Task ABoostedRemotePost_IsKeptUntilTheBoostIsUndone()
    {
        var (db, boosts) = New();
        var bob = AddUser(db, "bob");
        var post = AddRemotePost(db);
        await boosts.BoostRemoteAsync(Request(), Viewer(bob), post);

        Assert.Equal(0, await RemotePosts.DropUnkeptAsync(db, [post.Id]));

        Assert.Equal(new BoostStats(0, false), await boosts.UnboostRemoteAsync(Request(), Viewer(bob), post));

        Assert.Empty(db.RemotePosts);
        var undo = await db.FederatedActivities.SingleAsync(x => x.Type == "Undo");
        Assert.Equal($"{Carol}/inbox", undo.DestinationInbox);
    }

    // ---- the API ----

    [Fact]
    public async Task Api_BoostsAPost_ButRefusesFollowersOnlyAndHidesPrivateOnes()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var open = AddPost(db, alice);
        var followersOnly = AddPost(db, alice, PostVisibility.FollowersOnly);
        var hidden = AddPost(db, alice, PostVisibility.Private);
        var api = ImagesApi(db, bob);

        var boosted = Json(await api.Boost(open.Id, CancellationToken.None));
        Assert.Equal(1, boosted.GetProperty("boostCount").GetInt32());
        Assert.True(boosted.GetProperty("boostedByMe").GetBoolean());

        var refused = Assert.IsType<UnprocessableEntityObjectResult>(await ImagesApi(db, alice).Boost(followersOnly.Id, CancellationToken.None));
        Assert.NotNull(refused.Value);
        Assert.IsType<NotFoundResult>(await api.Boost(hidden.Id, CancellationToken.None));
        Assert.IsType<UnauthorizedObjectResult>(await ImagesApi(db, null).Boost(open.Id, CancellationToken.None));

        var shown = Json(await ImagesApi(db, bob).GetById(open.Id, CancellationToken.None));
        Assert.Equal(1, shown.GetProperty("boostCount").GetInt32());
        Assert.True(shown.GetProperty("boostedByMe").GetBoolean());

        var unboosted = Json(await ImagesApi(db, bob).Unboost(open.Id, CancellationToken.None));
        Assert.False(unboosted.GetProperty("boostedByMe").GetBoolean());
    }

    [Fact]
    public async Task Api_BoostsARemotePost_ButNotAFollowersOnlyOne()
    {
        var db = TestInbox.NewDb();
        var bob = AddUser(db, "bob");
        var post = AddRemotePost(db);
        var followersOnly = AddRemotePost(db, RemotePostVisibility.FollowersOnly);
        db.RemoteFollows.Add(new RemoteFollow { LocalUserId = bob.Id, RemoteActorId = post.RemoteActorId, State = RemoteFollowState.Accepted });
        await db.SaveChangesAsync();

        var boosted = Json(await RemoteApi(db, bob).Boost(post.Id, CancellationToken.None));
        Assert.True(boosted.GetProperty("boostedByMe").GetBoolean());
        Assert.IsType<UnprocessableEntityObjectResult>(await RemoteApi(db, bob).Boost(followersOnly.Id, CancellationToken.None));

        var shown = Json(await RemoteApi(db, bob).Get(post.Id, CancellationToken.None));
        Assert.Equal(1, shown.GetProperty("boostCount").GetInt32());
    }

    [Fact]
    public async Task Feed_ShowsBoostsByPeopleHereYouFollow_AndYourOwn()
    {
        var (db, boosts) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var viewer = AddUser(db, "viewer");
        AddLocalFollower(db, bob, viewer);
        var post = await PostWithOwnerAsync(db, alice);
        var remote = AddRemotePost(db);
        var stranger = AddUser(db, "stranger");
        await boosts.BoostAsync(Request(), Viewer(bob), post);
        await boosts.BoostRemoteAsync(Request(), Viewer(viewer), remote);
        await boosts.BoostAsync(Request(), Viewer(stranger), await PostWithOwnerAsync(db, alice));

        var feed = JsonArray(await Feed(db, viewer).Get(30, null, CancellationToken.None));

        Assert.Equal(2, feed.Count);
        Assert.Equal(remote.Id, feed[0].GetProperty("id").GetGuid());
        Assert.Equal("viewer", feed[0].GetProperty("boostedBy").GetProperty("handle").GetString());
        Assert.True(feed[0].GetProperty("boostedByMe").GetBoolean());
        Assert.Equal(post.Id, feed[1].GetProperty("id").GetGuid());
        Assert.Equal("bob", feed[1].GetProperty("boostedBy").GetProperty("handle").GetString());
        Assert.Equal("/@bob", feed[1].GetProperty("boostedBy").GetProperty("profileUrl").GetString());
        Assert.Equal(1, feed[1].GetProperty("boostCount").GetInt32());
        Assert.False(feed[1].GetProperty("boostedByMe").GetBoolean());
    }

    [Fact]
    public async Task Profile_MixesBoostsIn_OnlyWhenAsked()
    {
        var (db, boosts) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var theirs = await PostWithOwnerAsync(db, alice);
        var own = await PostWithOwnerAsync(db, bob);
        own.CreatedUtc = DateTimeOffset.UtcNow.AddHours(-2);
        await db.SaveChangesAsync();
        await boosts.BoostAsync(Request(), Viewer(bob), theirs);
        await boosts.BoostAsync(Request(), Viewer(bob), own);

        var plain = JsonArray(await ImagesApi(db, null).ListForUser("bob", 50, null, false, CancellationToken.None));
        var mixed = JsonArray(await ImagesApi(db, null).ListForUser("bob", 50, null, true, CancellationToken.None));

        Assert.Equal([own.Id], plain.Select(x => x.GetProperty("id").GetGuid()));
        // bob's own post shows once, where he boosted it.
        Assert.Equal([own.Id, theirs.Id], mixed.Select(x => x.GetProperty("id").GetGuid()));
        Assert.All(mixed, x => Assert.Equal("bob", x.GetProperty("boostedBy").GetProperty("handle").GetString()));
        Assert.Equal("alice", mixed[1].GetProperty("username").GetString());
    }

    [Fact]
    public async Task ABoostOfAPostSinceMadeFollowersOnly_DropsOutOfLists()
    {
        var (db, boosts) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var post = await PostWithOwnerAsync(db, alice);
        await boosts.BoostAsync(Request(), Viewer(bob), post);
        post.Visibility = PostVisibility.FollowersOnly;
        await db.SaveChangesAsync();

        Assert.Empty(await boosts.ListForUserAsync("bob", null, 10));
    }

    // ---- federation ----

    [Fact]
    public async Task Outbox_ListsBoostsAsAnnounces_AndSharesListsLocalBoosters()
    {
        var (db, boosts) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var post = await PostWithOwnerAsync(db, alice);
        var remote = AddRemotePost(db);
        await boosts.BoostAsync(Request(), Viewer(bob), post);
        await boosts.BoostRemoteAsync(Request(), Viewer(bob), remote);

        var outbox = Json(await Federation(db).Outbox("bob", 20, CancellationToken.None));
        var items = outbox.GetProperty("orderedItems").EnumerateArray().ToList();
        Assert.Equal(2, outbox.GetProperty("totalItems").GetInt32());
        Assert.All(items, x => Assert.Equal("Announce", x.GetProperty("type").GetString()));
        Assert.All(items, x => Assert.False(x.TryGetProperty("@context", out _)));
        Assert.Equal([remote.Uri, PostUri(post)], items.Select(x => x.GetProperty("object").GetString()));

        var shares = Json(await Federation(db).SharesCollection(post.Id, 100, CancellationToken.None));
        Assert.Equal(1, shares.GetProperty("totalItems").GetInt32());
        Assert.Equal($"{Base}/users/bob", shares.GetProperty("orderedItems")[0].GetString());
    }

    [Fact]
    public async Task DeletingABoostedPost_AlsoTellsTheBoostersFollowers()
    {
        var (db, boosts) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        AddRemoteFollower(db, alice, Carol);
        AddRemoteFollower(db, bob, Carol);
        AddRemoteFollower(db, bob, Dave);
        var post = await PostWithOwnerAsync(db, alice);
        await boosts.BoostAsync(Request(), Viewer(bob), post);
        var posting = new ImagePostingService(
            new WatermarkTests.MemoryStorage(),
            new PostgresImageRepository(db),
            new PostgresActivityRepository(db),
            new ActivityPubService(InteractionKit.Options()),
            new PostgresUserRepository(db),
            new PostgresFollowRequestRepository(db),
            new WatermarkTests.NoRelays(),
            new FakeImageProcessor(),
            new FixedMetadataReader(PhotoExif.Empty),
            new RecordingRenditionQueue(),
            NullLogger<ImagePostingService>.Instance,
            new PostgresAnnounceActivityRepository(db),
            new NoMentions());

        await posting.DeletePostAsync(Request(), post);

        var deletes = await db.FederatedActivities.Where(x => x.Type == "Delete").Select(x => x.DestinationInbox).ToListAsync();
        Assert.Equal([$"{Dave}/inbox", $"{Carol}/inbox"], deletes.Order());
    }

    // ---- helpers ----

    private static (AppDbContext, LocalBoosts) New()
    {
        var db = TestInbox.NewDb();
        return (db, TestBoosts.For(db));
    }

    private static async Task<ImagePost> PostWithOwnerAsync(AppDbContext db, LocalUser owner, PostVisibility visibility = PostVisibility.Public)
    {
        var post = AddPost(db, owner, visibility);
        await db.Entry(post).Reference(x => x.Owner).LoadAsync();
        return post;
    }

    private static void AddLocalFollower(AppDbContext db, LocalUser followed, LocalUser follower)
    {
        db.FollowRequests.Add(new FollowRequest { LocalUserId = followed.Id, FollowerUserId = follower.Id, ActivityId = $"local:{Guid.NewGuid():N}", Approved = true });
        db.SaveChanges();
    }

    private static string[] Strings(JsonElement element, string property) => [.. element.GetProperty(property).EnumerateArray().Select(x => x.GetString()!)];

    private static ApiImagesController ImagesApi(AppDbContext db, LocalUser? viewer) => new(
        new PostgresImageRepository(db),
        new NoPosting(),
        TestLikes.For(db),
        new PostgresAnnounceActivityRepository(db),
        new Viewers(viewer),
        FollowsFor(db),
        Microsoft.Extensions.Options.Options.Create(new PostOptions()),
        TestBoosts.For(db), new SubmissionKeys(db))
    {
        ControllerContext = Context()
    };

    private static ApiRemotePostsController RemoteApi(AppDbContext db, LocalUser? viewer)
        => new(db, new Viewers(viewer), TestLikes.For(db), TestBoosts.For(db)) { ControllerContext = Context() };

    private static ApiFeedController Feed(AppDbContext db, LocalUser viewer)
        => new(db, new Viewers(viewer), TestLikes.For(db), TestBoosts.For(db)) { ControllerContext = Context() };
}
