using System.Text.Json;
using System.Text.Json.Nodes;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

public sealed class LikesTests
{
    // ---- local users liking local posts ----

    [Fact]
    public async Task Like_StoresOneLikePerUser_AndUnlikeRemovesIt()
    {
        var (db, likes) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var post = AddPost(db, alice);

        Assert.Equal(new LikeStats(1, true), await likes.LikeAsync(post.Id, bob.Id));
        Assert.Equal(new LikeStats(1, true), await likes.LikeAsync(post.Id, bob.Id));

        var stored = await db.LikeActivities.SingleAsync();
        Assert.Equal(bob.Id, stored.LocalUserId);
        Assert.Null(stored.RemoteActorId);

        Assert.Equal(new LikeStats(0, false), await likes.UnlikeAsync(post.Id, bob.Id));
        Assert.Equal(new LikeStats(0, false), await likes.UnlikeAsync(post.Id, bob.Id));
        Assert.Empty(db.LikeActivities);
    }

    [Fact]
    public async Task LikingALocalPost_SendsNothing()
    {
        var (db, likes) = New();
        var alice = AddUser(db, "alice");
        var post = AddPost(db, alice);

        await likes.LikeAsync(post.Id, AddUser(db, "bob").Id);

        Assert.Empty(db.FederatedActivities);
    }

    [Fact]
    public async Task ForPosts_CountsLikesFromHereAndElsewhere_AndMarksTheViewersOwn()
    {
        var (db, likes) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var liked = AddPost(db, alice);
        var unliked = AddPost(db, alice);
        await likes.LikeAsync(liked.Id, bob.Id);
        db.LikeActivities.Add(new LikeActivity { PostId = liked.Id, RemoteActorId = Carol, ActivityId = "c1" });
        await db.SaveChangesAsync();

        var forBob = await likes.ForPostsAsync([liked.Id, unliked.Id], bob.Id);
        var forAnyone = await likes.ForPostsAsync([liked.Id], null);

        Assert.Equal(new LikeStats(2, true), forBob[liked.Id]);
        Assert.Equal(new LikeStats(0, false), forBob[unliked.Id]);
        Assert.Equal(new LikeStats(2, false), forAnyone[liked.Id]);
        Assert.Empty(await likes.ForPostsAsync([], bob.Id));
    }

    // ---- local users liking remote posts ----

    [Fact]
    public async Task LikeRemote_QueuesALikeToTheAuthorsInbox_Once()
    {
        var (db, likes) = New();
        var alice = AddUser(db, "alice");
        var post = AddRemotePost(db);

        Assert.Equal(new LikeStats(1, true), await likes.LikeRemoteAsync(Request(), Viewer(alice), post));
        Assert.Equal(new LikeStats(1, true), await likes.LikeRemoteAsync(Request(), Viewer(alice), post));

        var like = await db.RemotePostLikes.SingleAsync();
        var sent = await db.FederatedActivities.SingleAsync();
        Assert.Equal("Like", sent.Type);
        Assert.Equal("alice", sent.Username);
        Assert.Equal($"{Carol}/inbox", sent.DestinationInbox);
        Assert.Equal(like.ActivityId, sent.ActivityId);
        Assert.StartsWith($"{Base}/users/alice#likes/", like.ActivityId);

        var payload = JsonDocument.Parse(sent.PayloadJson).RootElement;
        Assert.Equal("Like", payload.GetProperty("type").GetString());
        Assert.Equal(like.ActivityId, payload.GetProperty("id").GetString());
        Assert.Equal($"{Base}/users/alice", payload.GetProperty("actor").GetString());
        Assert.Equal(post.Uri, payload.GetProperty("object").GetString());
        Assert.True(payload.TryGetProperty("@context", out _));
    }

    [Fact]
    public async Task UnlikeRemote_QueuesAnUndoOfTheLikeThatWasSent()
    {
        var (db, likes) = New();
        var alice = AddUser(db, "alice");
        var post = AddRemotePost(db);
        await likes.LikeRemoteAsync(Request(), Viewer(alice), post);
        var likeId = (await db.RemotePostLikes.SingleAsync()).ActivityId;

        Assert.Equal(new LikeStats(0, false), await likes.UnlikeRemoteAsync(Request(), Viewer(alice), post));

        Assert.Empty(db.RemotePostLikes);
        var undo = await db.FederatedActivities.SingleAsync(x => x.Type == "Undo");
        Assert.Equal($"{Carol}/inbox", undo.DestinationInbox);
        Assert.Equal($"{likeId}/undo", undo.ActivityId);
        var obj = JsonDocument.Parse(undo.PayloadJson).RootElement.GetProperty("object");
        Assert.Equal(likeId, obj.GetProperty("id").GetString());
        Assert.Equal("Like", obj.GetProperty("type").GetString());
        Assert.Equal($"{Base}/users/alice", obj.GetProperty("actor").GetString());
        Assert.Equal(post.Uri, obj.GetProperty("object").GetString());
    }

    [Fact]
    public async Task UnlikeRemote_WithoutALike_SendsNothing()
    {
        var (db, likes) = New();
        var alice = AddUser(db, "alice");

        Assert.Equal(new LikeStats(0, false), await likes.UnlikeRemoteAsync(Request(), Viewer(alice), AddRemotePost(db)));

        Assert.Empty(db.FederatedActivities);
    }

    [Fact]
    public async Task LikeAgainAfterUnlike_SendsANewLike()
    {
        var (db, likes) = New();
        var alice = AddUser(db, "alice");
        var post = AddRemotePost(db);

        await likes.LikeRemoteAsync(Request(), Viewer(alice), post);
        await likes.UnlikeRemoteAsync(Request(), Viewer(alice), post);
        await likes.LikeRemoteAsync(Request(), Viewer(alice), post);

        Assert.Equal(["Like", "Like", "Undo"], (await db.FederatedActivities.Select(x => x.Type).ToListAsync()).Order());
        Assert.Equal(2, await db.FederatedActivities.Where(x => x.Type == "Like").Select(x => x.ActivityId).Distinct().CountAsync());
    }

    [Fact]
    public async Task ForRemotePosts_CountsLikesFromHere()
    {
        var (db, likes) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var post = AddRemotePost(db);
        await likes.LikeRemoteAsync(Request(), Viewer(alice), post);
        await likes.LikeRemoteAsync(Request(), Viewer(bob), post);

        Assert.Equal(new LikeStats(2, true), (await likes.ForRemotePostsAsync([post.Id], alice.Id))[post.Id]);
        Assert.Equal(new LikeStats(2, false), (await likes.ForRemotePostsAsync([post.Id], null))[post.Id]);
    }

    // ---- Likes arriving from other servers ----

    [Fact]
    public async Task InboundLike_OfAPublicPost_IsStoredOnce()
    {
        var (db, likes) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        var like = LikeOf(Carol, PostUri(post), "https://remote.example/likes/1");

        await likes.HandleAsync(Request(), like);
        await likes.HandleAsync(Request(), like);

        var stored = await db.LikeActivities.SingleAsync();
        Assert.Equal(Carol, stored.RemoteActorId);
        Assert.Equal("https://remote.example/likes/1", stored.ActivityId);
        Assert.Null(stored.LocalUserId);
    }

    [Fact]
    public async Task InboundLike_AcceptsTheObjectEmbedded_AndAnUnlistedPost()
    {
        var (db, likes) = New();
        var post = AddPost(db, AddUser(db, "alice"), PostVisibility.Unlisted);

        await likes.HandleAsync(Request(), Activity("Like", Carol, new JsonObject { ["id"] = PostUri(post), ["type"] = "Note" }));

        Assert.Single(db.LikeActivities);
    }

    [Theory]
    [InlineData(PostVisibility.Private)]
    [InlineData(PostVisibility.FollowersOnly)]
    public async Task InboundLike_OfAPostTheActorCantSee_IsIgnored(PostVisibility visibility)
    {
        var (db, likes) = New();
        var post = AddPost(db, AddUser(db, "alice"), visibility);

        await likes.HandleAsync(Request(), LikeOf(Carol, PostUri(post)));

        Assert.Empty(db.LikeActivities);
    }

    [Fact]
    public async Task InboundLike_OfAFollowersOnlyPost_IsStoredFromAnApprovedFollower()
    {
        var (db, likes) = New();
        var alice = AddUser(db, "alice");
        var post = AddPost(db, alice, PostVisibility.FollowersOnly);
        db.FollowRequests.Add(new FollowRequest { LocalUserId = alice.Id, RemoteActorId = Carol, RemoteInbox = $"{Carol}/inbox", ActivityId = "f1", Approved = true });
        db.FollowRequests.Add(new FollowRequest { LocalUserId = alice.Id, RemoteActorId = Dave, RemoteInbox = $"{Dave}/inbox", ActivityId = "f2", Approved = false });
        await db.SaveChangesAsync();

        await likes.HandleAsync(Request(), LikeOf(Carol, PostUri(post)));
        await likes.HandleAsync(Request(), LikeOf(Dave, PostUri(post)));

        Assert.Equal([Carol], await db.LikeActivities.Select(x => x.RemoteActorId).ToListAsync());
    }

    [Fact]
    public async Task InboundLike_OfSomethingNotALocalPost_IsIgnored()
    {
        var (db, likes) = New();
        AddPost(db, AddUser(db, "alice"));

        await likes.HandleAsync(Request(), LikeOf(Carol, $"{Base}/posts/{Guid.NewGuid()}"));
        await likes.HandleAsync(Request(), LikeOf(Carol, "https://remote.example/notes/1"));
        await likes.HandleAsync(Request(), LikeOf(Carol, $"{Base}/users/alice"));
        await likes.HandleAsync(Request(), Activity("Like", Carol, null));

        Assert.Empty(db.LikeActivities);
    }

    [Fact]
    public async Task InboundLike_FromABlockedAccountOrServer_IsIgnored()
    {
        var (db, likes) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        db.BlockedUsers.Add(new BlockedUser { RemoteActorId = Carol });
        db.BlockedDomains.Add(new BlockedDomain { Domain = "OTHER.example" });
        await db.SaveChangesAsync();

        await likes.HandleAsync(Request(), LikeOf(Carol, PostUri(post)));
        await likes.HandleAsync(Request(), LikeOf(Dave, PostUri(post)));

        Assert.Empty(db.LikeActivities);
    }

    [Fact]
    public async Task InboundLike_FromALimitedAccount_StillCounts()
    {
        var (db, likes) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        db.BlockedUsers.Add(new BlockedUser { RemoteActorId = Carol, ShadowSilence = true });
        await db.SaveChangesAsync();

        await likes.HandleAsync(Request(), LikeOf(Carol, PostUri(post)));

        Assert.Equal(Carol, Assert.Single(db.LikeActivities).RemoteActorId);
    }

    [Fact]
    public async Task InboundUndo_ByLikeId_RemovesTheLike()
    {
        var (db, likes) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        await likes.HandleAsync(Request(), LikeOf(Carol, PostUri(post), "https://remote.example/likes/1"));

        await likes.HandleAsync(Request(), Activity("Undo", Carol, JsonValue.Create("https://remote.example/likes/1")));

        Assert.Empty(db.LikeActivities);
    }

    [Fact]
    public async Task InboundUndo_WithTheLikeEmbedded_RemovesIt_EvenWithoutAnId()
    {
        var (db, likes) = New();
        var alice = AddUser(db, "alice");
        var first = AddPost(db, alice);
        var second = AddPost(db, alice);
        await likes.HandleAsync(Request(), LikeOf(Carol, PostUri(first), "https://remote.example/likes/1"));
        await likes.HandleAsync(Request(), LikeOf(Carol, PostUri(second), "https://remote.example/likes/2"));

        await likes.HandleAsync(Request(), Activity("Undo", Carol, new JsonObject { ["id"] = "https://remote.example/likes/1", ["type"] = "Like", ["actor"] = Carol, ["object"] = PostUri(first) }));
        await likes.HandleAsync(Request(), Activity("Undo", Carol, new JsonObject { ["type"] = "Like", ["actor"] = Carol, ["object"] = PostUri(second) }));

        Assert.Empty(db.LikeActivities);
    }

    [Fact]
    public async Task InboundUndo_BySomeoneElse_LeavesTheLike()
    {
        var (db, likes) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        await likes.HandleAsync(Request(), LikeOf(Carol, PostUri(post), "https://remote.example/likes/1"));

        await likes.HandleAsync(Request(), Activity("Undo", Dave, JsonValue.Create("https://remote.example/likes/1")));
        await likes.HandleAsync(Request(), Activity("Undo", Dave, new JsonObject { ["type"] = "Like", ["actor"] = Carol, ["object"] = PostUri(post) }));

        Assert.Single(db.LikeActivities);
    }

    [Fact]
    public async Task InboundUndo_OfAFollow_LeavesLikes()
    {
        var (db, likes) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        await likes.HandleAsync(Request(), LikeOf(Carol, PostUri(post), "https://remote.example/likes/1"));

        await likes.HandleAsync(Request(), Activity("Undo", Carol, new JsonObject { ["id"] = "https://remote.example/follows/1", ["type"] = "Follow", ["actor"] = Carol, ["object"] = PostUri(post) }));

        Assert.Single(db.LikeActivities);
    }

    [Fact]
    public async Task InboundDelete_OfTheActor_RemovesTheirLikesOnly()
    {
        var (db, likes) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        await likes.HandleAsync(Request(), LikeOf(Carol, PostUri(post)));
        await likes.HandleAsync(Request(), LikeOf(Dave, PostUri(post)));

        await likes.HandleAsync(Request(), Activity("Delete", Carol, JsonValue.Create("https://remote.example/notes/1")));
        Assert.Equal(2, await db.LikeActivities.CountAsync());

        await likes.HandleAsync(Request(), Activity("Delete", Carol, JsonValue.Create(Carol)));
        Assert.Equal([Dave], await db.LikeActivities.Select(x => x.RemoteActorId).ToListAsync());
    }

    // ---- who liked ----

    [Fact]
    public async Task ListActorIds_GivesRemoteUrisAndLocalActorUrls_NewestFirst()
    {
        var (db, likes) = New();
        var alice = AddUser(db, "alice");
        var post = AddPost(db, alice);
        db.LikeActivities.Add(new LikeActivity { PostId = post.Id, RemoteActorId = Carol, ActivityId = "c", CreatedUtc = DateTimeOffset.UtcNow.AddMinutes(-5) });
        db.LikeActivities.Add(new LikeActivity { PostId = post.Id, LocalUserId = AddUser(db, "bob").Id, ActivityId = "b", CreatedUtc = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        Assert.Equal([$"{Base}/users/bob", Carol], await likes.ListActorIdsAsync(Request(), post.Id, 10));
        Assert.Equal([$"{Base}/users/bob"], await likes.ListActorIdsAsync(Request(), post.Id, 1));
    }

    [Fact]
    public async Task ListLikers_NamesLocalAndRemoteLikers()
    {
        var (db, likes) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        bob.DisplayName = "Bob B";
        var post = AddPost(db, alice);
        AddCarol(db);
        var now = DateTimeOffset.UtcNow;
        db.LikeActivities.AddRange(
            new LikeActivity { PostId = post.Id, LocalUserId = bob.Id, ActivityId = "b", CreatedUtc = now },
            new LikeActivity { PostId = post.Id, RemoteActorId = Carol, ActivityId = "c", CreatedUtc = now.AddMinutes(-1) },
            new LikeActivity { PostId = post.Id, RemoteActorId = Dave, ActivityId = "d", CreatedUtc = now.AddMinutes(-2) });
        await db.SaveChangesAsync();

        var likers = await likes.ListLikersAsync(Request(), post.Id, 10);

        Assert.Equal(
            [
                new Liker(new AccountSummary(false, "@bob@studiofed.example", "bob", "Bob B", null, "/@bob"), now),
                new Liker(new AccountSummary(true, "@carol@remote.example", "carol", "Carol", "https://media.remote.example/carol.png", "https://remote.example/@carol"), now.AddMinutes(-1)),
                new Liker(new AccountSummary(true, "@dave@other.example", "dave", "dave", null, Dave), now.AddMinutes(-2))
            ],
            likers);
    }

    // ---- the API ----

    [Fact]
    public async Task Api_Like_NeedsSignIn_AndAPostTheViewerCanSee()
    {
        var (db, _) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var followersOnly = AddPost(db, alice, PostVisibility.FollowersOnly);
        var open = AddPost(db, alice);

        Assert.IsType<UnauthorizedObjectResult>(await ImagesApi(db, null).Like(open.Id, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await ImagesApi(db, bob).Like(followersOnly.Id, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await ImagesApi(db, bob).Like(Guid.NewGuid(), CancellationToken.None));
        Assert.Empty(db.LikeActivities);
    }

    [Fact]
    public async Task Api_LikeAndUnlike_ReturnTheNewStats()
    {
        var (db, _) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var post = AddPost(db, alice, PostVisibility.FollowersOnly);
        db.FollowRequests.Add(new FollowRequest { LocalUserId = alice.Id, FollowerUserId = bob.Id, RemoteActorId = $"{Base}/users/bob", ActivityId = "lf", Approved = true });
        await db.SaveChangesAsync();

        var liked = Json(await ImagesApi(db, bob).Like(post.Id, CancellationToken.None));
        Assert.Equal(1, liked.GetProperty("likeCount").GetInt32());
        Assert.True(liked.GetProperty("likedByMe").GetBoolean());

        var shown = Json(await ImagesApi(db, bob).GetById(post.Id, CancellationToken.None));
        Assert.Equal(1, shown.GetProperty("likeCount").GetInt32());
        Assert.True(shown.GetProperty("likedByMe").GetBoolean());

        var unliked = Json(await ImagesApi(db, bob).Unlike(post.Id, CancellationToken.None));
        Assert.Equal(0, unliked.GetProperty("likeCount").GetInt32());
        Assert.False(unliked.GetProperty("likedByMe").GetBoolean());
    }

    [Fact]
    public async Task Api_Lists_CarryLikeCounts_AndOnlyTheViewersOwnLikedByMe()
    {
        var (db, likes) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var post = AddPost(db, alice);
        await likes.LikeAsync(post.Id, bob.Id);

        var forAnyone = JsonArray(await ImagesApi(db, null).List(50, null, cancellationToken: CancellationToken.None));
        var forBob = JsonArray(await ImagesApi(db, bob).ListForUser("alice", 50, cancellationToken: CancellationToken.None));

        Assert.Equal(1, forAnyone.Single().GetProperty("likeCount").GetInt32());
        Assert.False(forAnyone.Single().GetProperty("likedByMe").GetBoolean());
        Assert.True(forBob.Single().GetProperty("likedByMe").GetBoolean());
    }

    [Fact]
    public async Task Api_LikedBy_IsOnlyForThePostsOwner()
    {
        var (db, likes) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var post = AddPost(db, alice);
        await likes.LikeAsync(post.Id, bob.Id);

        Assert.IsType<UnauthorizedObjectResult>(await ImagesApi(db, null).PostLikes(post.Id, 100, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await ImagesApi(db, bob).PostLikes(post.Id, 100, CancellationToken.None));

        var likers = JsonArray(await ImagesApi(db, alice).PostLikes(post.Id, 100, CancellationToken.None));
        var liker = Assert.Single(likers);
        Assert.Equal("local", liker.GetProperty("kind").GetString());
        Assert.Equal("bob", liker.GetProperty("username").GetString());
        Assert.Equal("/@bob", liker.GetProperty("profileUrl").GetString());
    }

    [Fact]
    public async Task Api_RemoteLike_SendsALike_OnlyForPostsTheViewerCanSee()
    {
        var (db, _) = New();
        var alice = AddUser(db, "alice");
        var open = AddRemotePost(db);
        var followersOnly = AddRemotePost(db, RemotePostVisibility.FollowersOnly);

        Assert.IsType<UnauthorizedResult>(await RemoteApi(db, null).Like(open.Id, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await RemoteApi(db, alice).Like(followersOnly.Id, CancellationToken.None));
        Assert.Empty(db.FederatedActivities);

        var liked = Json(await RemoteApi(db, alice).Like(open.Id, CancellationToken.None));
        Assert.True(liked.GetProperty("likedByMe").GetBoolean());
        Assert.Equal("Like", (await db.FederatedActivities.SingleAsync()).Type);

        var shown = Json(await RemoteApi(db, alice).Get(open.Id, CancellationToken.None));
        Assert.Equal(1, shown.GetProperty("likeCount").GetInt32());

        var unliked = Json(await RemoteApi(db, alice).Unlike(open.Id, CancellationToken.None));
        Assert.False(unliked.GetProperty("likedByMe").GetBoolean());
        Assert.Equal(["Like", "Undo"], (await db.FederatedActivities.Select(x => x.Type).ToListAsync()).Order());
    }

    [Fact]
    public async Task Feed_CarriesLikeStats_ForLocalAndRemotePosts()
    {
        var (db, likes) = New();
        var alice = AddUser(db, "alice");
        var local = AddPost(db, alice);
        var carol = AddCarol(db);
        db.RemoteFollows.Add(new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = carol.Id, FollowActivityId = "f", State = RemoteFollowState.Accepted });
        await db.SaveChangesAsync();
        var remote = AddRemotePost(db);
        await likes.LikeAsync(local.Id, alice.Id);
        await likes.LikeRemoteAsync(Request(), Viewer(alice), remote);

        var controller = new ApiFeedController(db, new Viewers(alice), TestLikes.For(db), TestBoosts.For(db)) { ControllerContext = Context() };
        var feed = JsonArray(await controller.Get(30, null, CancellationToken.None));

        Assert.Equal(2, feed.Count);
        Assert.All(feed, post =>
        {
            Assert.Equal(1, post.GetProperty("likeCount").GetInt32());
            Assert.True(post.GetProperty("likedByMe").GetBoolean());
        });
    }

    // ---- federation endpoints ----

    [Fact]
    public async Task SharedInbox_StoresALikeSignedByItsActor()
    {
        var (db, _) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        var controller = Inbox(db, LikeOf(Carol, PostUri(post)).GetRawText());
        controller.HttpContext.SignedBy(Carol);

        Assert.IsType<AcceptedResult>(await controller.SharedInbox(CancellationToken.None));
        Assert.Single(db.LikeActivities);
    }

    [Fact]
    public async Task PersonalInbox_StoresALikeSignedByItsActor()
    {
        var (db, _) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        var controller = Inbox(db, LikeOf(Carol, PostUri(post)).GetRawText());
        controller.HttpContext.SignedBy(Carol);

        Assert.IsType<AcceptedResult>(await controller.Inbox("alice", CancellationToken.None));
        Assert.Single(db.LikeActivities);
    }

    [Fact]
    public async Task Inbox_IgnoresLikesForwardedByARelay_AndUnconfirmedOnesSignedBySomeoneElse()
    {
        var (db, _) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        db.RelaySubscriptions.Add(new RelaySubscription { RelayActorId = "https://relay.example/actor", RelayInbox = "https://relay.example/inbox", FollowActivityId = "relay-follow" });
        await db.SaveChangesAsync();

        var relayed = Inbox(db, LikeOf(Carol, PostUri(post)).GetRawText());
        relayed.HttpContext.SignedBy("https://relay.example/actor");
        Assert.IsType<AcceptedResult>(await relayed.SharedInbox(CancellationToken.None));

        var forged = Inbox(db, LikeOf(Carol, PostUri(post)).GetRawText());
        forged.HttpContext.SignedBy(Dave);
        // Forwarded, and Carol's server doesn't confirm it: accepted so it isn't retried, but not applied.
        Assert.IsType<AcceptedResult>(await forged.SharedInbox(CancellationToken.None));

        Assert.Empty(db.LikeActivities);
    }

    [Fact]
    public async Task LikesCollection_CountsEveryLike_AndHidesRestrictedPosts()
    {
        var (db, likes) = New();
        var alice = AddUser(db, "alice");
        var post = AddPost(db, alice);
        var restricted = AddPost(db, alice, PostVisibility.FollowersOnly);
        await likes.LikeAsync(post.Id, AddUser(db, "bob").Id);
        await likes.HandleAsync(Request(), LikeOf(Carol, PostUri(post)));

        var collection = Json(await Inbox(db, "{}").LikesCollection(post.Id, 1, CancellationToken.None));
        Assert.Equal(2, collection.GetProperty("totalItems").GetInt32());
        Assert.Single(collection.GetProperty("orderedItems").EnumerateArray());

        Assert.IsType<NotFoundResult>(await Inbox(db, "{}").LikesCollection(restricted.Id, 100, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await Inbox(db, "{}").LikesCollection(Guid.NewGuid(), 100, CancellationToken.None));
    }

    [Fact]
    public async Task PostObject_CarriesTheLikeCount()
    {
        var (db, likes) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        await likes.LikeAsync(post.Id, AddUser(db, "bob").Id);
        await likes.HandleAsync(Request(), LikeOf(Carol, PostUri(post)));

        var obj = Json(await Inbox(db, "{}").Post(post.Id, CancellationToken.None));

        Assert.Equal(2, obj.GetProperty("likesCount").GetInt32());
        Assert.Equal($"{PostUri(post)}/likes", obj.GetProperty("likes").GetString());
    }

    // ---- helpers ----

    private static (AppDbContext, Likes) New()
    {
        var db = TestInbox.NewDb();
        return (db, TestLikes.For(db));
    }

    private static JsonElement LikeOf(string actor, string objectUri, string? id = null)
        => Activity("Like", actor, JsonValue.Create(objectUri), id);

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

    private static FederationController Inbox(AppDbContext db, string body) => Federation(db, body);
}
