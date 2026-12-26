using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

/// <summary>What blocking one account on another server does to its follows of people here.</summary>
public sealed class AccountBlocksTests
{
    [Fact]
    public async Task Blocking_RejectsItsFollows_AndDropsItsRequests()
    {
        var db = TestInbox.NewDb();
        var (alice, bob, erin) = (AddUser(db, "alice"), AddUser(db, "bob"), AddUser(db, "erin"));
        AddRemoteFollower(db, alice, Carol);
        AddRemoteFollower(db, bob, Carol, approved: false);
        AddRemoteFollower(db, erin, Carol);
        AddRemoteFollower(db, alice, Dave);
        var follow = await db.FollowRequests.SingleAsync(x => x.LocalUserId == alice.Id && x.RemoteActorId == Carol);
        // A suspended account's followers are there again once it's back.
        erin.SuspendedUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await Block(db, Carol);

        db.ChangeTracker.Clear();
        Assert.Equal([Dave], db.FollowRequests.IgnoreQueryFilters().Select(x => x.RemoteActorId));
        var rejects = await db.FederatedActivities.ToListAsync();
        Assert.Equal(["alice", "erin"], rejects.Select(x => x.Username).Order());
        Assert.All(rejects, x => Assert.Equal(("Reject", $"{Carol}/inbox"), (x.Type, x.DestinationInbox)));
        Assert.Contains(follow.ActivityId, rejects.Single(x => x.Username == "alice").PayloadJson);

        // Again, only to change the reason: there's nothing left to reject.
        await Block(db, Carol);
        Assert.Equal(2, await db.FederatedActivities.CountAsync());
    }

    [Fact]
    public async Task Limiting_LeavesItsFollows_UntilItsBlocked()
    {
        var db = TestInbox.NewDb();
        AddRemoteFollower(db, AddUser(db, "alice"), Carol);

        await Block(db, Carol, onlyLimit: true);
        Assert.Equal(0, await TestAccountBlocks.For(db).EndLeftFollowsAsync());
        Assert.Single(db.FollowRequests);
        Assert.Empty(db.FederatedActivities);

        await Block(db, Carol);
        Assert.Empty(db.FollowRequests);
        Assert.Equal("Reject", Assert.Single(db.FederatedActivities).Type);
    }

    [Fact]
    public async Task Blocking_StopsAnAcceptThatHasntGoneOut()
    {
        var db = TestInbox.NewDb();
        AddRemoteFollower(db, AddUser(db, "alice"), Carol);
        var follow = await db.FollowRequests.SingleAsync();
        db.FederatedActivities.Add(new FederatedActivity { ActivityId = "accept", Username = "alice", Type = "Accept", PayloadJson = "{}", Direction = ActivityDirection.Outbound, DestinationInbox = follow.RemoteInbox, ObjectKey = follow.ObjectKey(), DeliveryStatus = "failed:503" });
        await db.SaveChangesAsync();

        await Block(db, Carol);

        Assert.Equal(DeliveryStates.Cancelled, (await db.FederatedActivities.SingleAsync(x => x.Type == "Accept")).DeliveryStatus);
        Assert.Equal("pending", (await db.FederatedActivities.SingleAsync(x => x.Type == "Reject")).DeliveryStatus);
    }

    [Fact]
    public async Task FollowsLeftFromBefore_AreEnded_AndGetNothingMeanwhile()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        AddRemoteFollower(db, alice, Carol);
        AddRemoteFollower(db, alice, Dave);
        db.BlockedUsers.AddRange(new BlockedUser { RemoteActorId = Carol }, new BlockedUser { RemoteActorId = Dave, ShadowSilence = true });
        await db.SaveChangesAsync();

        Assert.Equal([$"{Dave}/inbox"], (await new PostgresFollowRequestRepository(db).ListFollowerInboxesAsync([alice.Id])).Select(x => x.Inbox));

        // Without a configured address there's no telling which one was followed.
        Assert.Equal(0, await TestAccountBlocks.For(db, baseUrl: null).EndLeftFollowsAsync());
        Assert.Equal(1, await TestAccountBlocks.For(db).EndLeftFollowsAsync());
        Assert.Equal(0, await TestAccountBlocks.For(db).EndLeftFollowsAsync());

        Assert.Equal([Dave], db.FollowRequests.Select(x => x.RemoteActorId));
        var reject = Assert.Single(db.FederatedActivities);
        Assert.Equal(("Reject", $"{Carol}/inbox"), (reject.Type, reject.DestinationInbox));
        Assert.Contains($"{Base}/users/alice", reject.PayloadJson);
    }

    [Fact]
    public async Task EndingFollowsLeft_SkipsABlockLiftedMeanwhile_AndGoesOnPastAFailure()
    {
        var saves = new FailingSaves();
        var options = TestInbox.NewOptions(saves);
        var db = new AppDbContext(options);
        var alice = AddUser(db, "alice");
        foreach (var actor in new[] { Carol, Dave })
        {
            AddRemoteFollower(db, alice, actor);
            db.BlockedUsers.Add(new BlockedUser { RemoteActorId = actor });
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // Whichever comes first, the other's block is lifted while it's being saved, and it fails.
        var kept = string.Empty;
        saves.Refuse = x =>
        {
            if (x is not FollowRequest first)
            {
                return false;
            }

            saves.Refuse = null;
            using var staff = new AppDbContext(options);
            var other = staff.BlockedUsers.Single(b => b.RemoteActorId != first.RemoteActorId);
            kept = other.RemoteActorId;
            staff.BlockedUsers.Remove(other);
            staff.SaveChanges();
            return true;
        };
        Assert.Equal(0, await TestAccountBlocks.For(db).EndLeftFollowsAsync());
        Assert.Equal(2, await db.FollowRequests.CountAsync());
        Assert.Empty(db.FederatedActivities);

        Assert.Equal(1, await TestAccountBlocks.For(db).EndLeftFollowsAsync());
        Assert.Equal([kept], db.FollowRequests.AsNoTracking().Select(x => x.RemoteActorId));
    }

    [Fact]
    public async Task OnASharedInbox_TheOthersThereStillGetPosts()
    {
        const string shared = "https://remote.example/inbox";
        const string frank = "https://remote.example/users/frank";
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        AddCarol(db).SharedInbox = shared;
        db.RemoteActors.Add(new RemoteActor { Uri = frank, Username = "frank", Domain = "remote.example", Inbox = $"{frank}/inbox", SharedInbox = shared });
        AddRemoteFollower(db, alice, Carol);
        AddRemoteFollower(db, alice, frank);

        await Block(db, Carol);

        Assert.Equal([new FollowerInbox($"{frank}/inbox", shared)], await new PostgresFollowRequestRepository(db).ListFollowerInboxesAsync([alice.Id]));
        Assert.Equal($"{Carol}/inbox", Assert.Single(db.FederatedActivities).DestinationInbox);
    }

    // As Mastodon does: the server still holds the post, so it's told all the same.
    [Fact]
    public async Task ItsServer_IsStillAmongThoseToldAPostIsDeleted()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var post = AddPost(db, alice);
        AddCarol(db);
        db.LikeActivities.Add(new LikeActivity { PostId = post.Id, RemoteActorId = Carol, ActivityId = "https://remote.example/likes/1" });
        await db.SaveChangesAsync();

        await Block(db, Carol);

        Assert.Equal([$"{Carol}/inbox"], (await new PostgresAnnounceActivityRepository(db).ListInteractingInboxesAsync(post.Id)).Select(x => x.Inbox));
    }

    private static Task<BlockedUser> Block(AppDbContext db, string actor, bool onlyLimit = false)
        => TestAccountBlocks.For(db).AddAsync(Request(), actor, "abuse", onlyLimit);
}
