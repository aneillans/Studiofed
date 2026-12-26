using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

// What's queued for other servers is saved with the change it's about, reaches every follower, and goes to each inbox in
// order.
public sealed class DeliveryQueueingTests
{
    [Fact]
    public async Task ANewPost_GoesToEveryFollower()
    {
        var (db, alice, _) = New();
        for (var i = 0; i < 1201; i++)
        {
            Follow(db, alice, $"https://s{i}.example/users/bob");
        }

        await db.SaveChangesAsync();

        await CreateAsync(db);

        Assert.Equal(1201, await db.FederatedActivities.CountAsync(x => x.Type == "Create" && x.DestinationInbox != null));
        Assert.Equal(1, await db.FederatedActivities.CountAsync(x => x.DestinationInbox == null));
    }

    [Fact]
    public async Task FollowersOnOneServer_AreReachedThroughItsSharedInbox()
    {
        var (db, alice, _) = New();
        Follow(db, alice, "https://big.example/users/bob", "https://big.example/inbox");
        Follow(db, alice, "https://big.example/users/carol", "https://big.example/inbox");
        Follow(db, alice, "https://small.example/users/dave");
        // Not on the follower's own server, so it isn't used.
        Follow(db, alice, "https://odd.example/users/erin", "https://elsewhere.example/inbox");
        var rejected = Follow(db, alice, "https://gone.example/users/frank");
        (rejected.Approved, rejected.Rejected) = (false, true);
        await db.SaveChangesAsync();

        var post = await CreateAsync(db, PostVisibility.FollowersOnly);
        await InteractionKit.CommentsFor(db).AddAsync(Request(), Viewer(alice), post, "Hello");

        string[] expected = ["https://big.example/inbox", "https://odd.example/users/erin/inbox", "https://small.example/users/dave/inbox"];
        var sent = await db.FederatedActivities.Where(x => x.DestinationInbox != null).ToListAsync();
        Assert.Equal(expected, sent.Where(x => x.ObjectKey == post.Id.ToString()).Select(x => x.DestinationInbox).Order());
        Assert.Equal(expected, sent.Where(x => x.ObjectKey != post.Id.ToString()).Select(x => x.DestinationInbox).Order());
    }

    [Fact]
    public async Task WhenTheSaveFails_NothingIsStored_AndItCanBeDoneAgain()
    {
        var (db, alice, saves) = New();
        Follow(db, alice, InteractionKit.Carol);
        var remote = InteractionKit.AddCarol(db);
        var theirs = new RemotePost { Uri = "https://remote.example/p/1", RemoteActorId = remote.Id, Visibility = RemotePostVisibility.Public };
        db.RemotePosts.Add(theirs);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db);
        var stored = await CountsAsync(saves);

        (string Name, Func<AppDbContext, Task> Do)[] changes =
        [
            ("create", x => CreateAsync(x)),
            ("edit", async x => await Posting(x).UpdatePostAsync(Request(), (await new PostgresImageRepository(x).FindAsync(post.Id))!, new PostEdits(Caption: "New"))),
            ("comment", async x => await InteractionKit.CommentsFor(x).AddAsync(Request(), Viewer(alice), (await new PostgresImageRepository(x).FindAsync(post.Id))!, "Hello")),
            ("boost", async x => await TestBoosts.For(x).BoostAsync(Request(), Viewer(alice), (await new PostgresImageRepository(x).FindAsync(post.Id))!)),
            ("boost elsewhere", async x => await TestBoosts.For(x).BoostRemoteAsync(Request(), Viewer(alice), await TheirsAsync(x))),
            ("like elsewhere", async x => await TestLikes.For(x).LikeRemoteAsync(Request(), Viewer(alice), await TheirsAsync(x))),
            ("unboost", async x => await TestBoosts.For(x).UnboostAsync(Request(), Viewer(alice), (await new PostgresImageRepository(x).FindAsync(post.Id))!)),
            ("unlike elsewhere", async x => await TestLikes.For(x).UnlikeRemoteAsync(Request(), Viewer(alice), await TheirsAsync(x))),
            ("unboost elsewhere", async x => await TestBoosts.For(x).UnboostRemoteAsync(Request(), Viewer(alice), await TheirsAsync(x))),
            ("delete", async x => await Posting(x).DeletePostAsync(Request(), (await new PostgresImageRepository(x).FindAsync(post.Id))!))
        ];
        foreach (var (name, change) in changes)
        {
            saves.Fail = new DbUpdateException("No room.");
            await using (var failing = saves.NewContext())
            {
                await Assert.ThrowsAsync<DbUpdateException>(() => change(failing));
            }

            saves.Fail = null;
            Assert.True(stored == await CountsAsync(saves), name);

            saves.Queued.Clear();
            await using (var working = saves.NewContext())
            {
                await change(working);
            }

            // In the first save, the one that stores the change, and no other.
            Assert.True(saves.Queued[0] > 0 && saves.Queued.Skip(1).All(x => x == 0), name);

            var now = await CountsAsync(saves);
            Assert.True(now.Deliveries > stored.Deliveries, name);
            stored = now;
        }

        Task<RemotePost> TheirsAsync(AppDbContext x) => x.RemotePosts.Include(p => p.RemoteActor).SingleAsync(p => p.Id == theirs.Id);
    }

    [Fact]
    public async Task ALikeSavedTwiceAtOnce_IsSentOnce()
    {
        var (db, alice, saves) = New();
        var remote = InteractionKit.AddCarol(db);
        var theirs = new RemotePost { Uri = "https://remote.example/p/1", RemoteActorId = remote.Id, RemoteActor = remote, Visibility = RemotePostVisibility.Public };
        db.RemotePosts.Add(theirs);
        await db.SaveChangesAsync();
        saves.Fail = new DbUpdateException("Twice.", new PostgresException("duplicate key", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation));

        await TestLikes.For(db).LikeRemoteAsync(Request(), Viewer(alice), theirs);
        await TestBoosts.For(db).BoostRemoteAsync(Request(), Viewer(alice), theirs);

        saves.Fail = null;
        await db.SaveChangesAsync();
        Assert.Empty(await db.FederatedActivities.ToListAsync());
    }

    [Fact]
    public async Task DeletingAPost_CancelsWhatHasntGoneOut()
    {
        var (db, alice, saves) = New();
        Follow(db, alice, InteractionKit.Carol);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db);
        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Caption: "New"));

        await Posting(db).DeletePostAsync(Request(), post);

        await using var after = saves.NewContext();
        var rows = await after.FederatedActivities.OrderBy(x => x.CreatedUtc).ToListAsync();
        Assert.Equal([("Create", "cancelled"), ("Update", "cancelled"), ("Delete", "pending")], rows.Select(x => (x.Type, x.DeliveryStatus)));
        Assert.Equal(["Delete"], (await ClaimAsync(saves)).Select(x => x.Type));
    }

    [Fact]
    public async Task ADelete_WaitsForTheCreateBeingSent_WhichIsntTriedAgain()
    {
        var (db, alice, saves) = New();
        Follow(db, alice, InteractionKit.Carol);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db);
        var sending = Assert.Single(await ClaimAsync(saves));

        await Posting(db).DeletePostAsync(Request(), post);
        Assert.Empty(await ClaimAsync(saves));

        await using (var worker = saves.NewContext())
        {
            await new PostgresActivityRepository(worker).MarkDeliveredAsync(sending.Id, false, "503");
        }

        Assert.Equal(["Delete"], (await ClaimAsync(saves)).Select(x => x.Type));
        await using var after = saves.NewContext();
        Assert.Equal("cancelled", (await after.FederatedActivities.SingleAsync(x => x.Id == sending.Id)).DeliveryStatus);
    }

    [Fact]
    public async Task AnEdit_WaitsOnlyForItsOwnInbox()
    {
        var (db, alice, saves) = New();
        Follow(db, alice, InteractionKit.Carol);
        Follow(db, alice, InteractionKit.Dave);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db);
        var creates = await ClaimAsync(saves);
        Assert.Equal(2, creates.Count);
        await using (var worker = saves.NewContext())
        {
            var activities = new PostgresActivityRepository(worker);
            await activities.MarkDeliveredAsync(creates.Single(x => x.DestinationInbox == $"{InteractionKit.Carol}/inbox").Id, true, "202");
            await activities.MarkDeliveredAsync(creates.Single(x => x.DestinationInbox == $"{InteractionKit.Dave}/inbox").Id, false, "503");
        }

        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Caption: "New"));

        var claimed = Assert.Single(await ClaimAsync(saves));
        Assert.Equal(("Update", $"{InteractionKit.Carol}/inbox"), (claimed.Type, claimed.DestinationInbox));

        // Once the first is given up on, the edit goes.
        await using (var worker = saves.NewContext())
        {
            await new PostgresActivityRepository(worker).MarkAsDeadLetterAsync(creates.Single(x => x.DestinationInbox == $"{InteractionKit.Dave}/inbox").Id, "503");
        }

        Assert.Equal(("Update", $"{InteractionKit.Dave}/inbox"), (await ClaimAsync(saves)).Select(x => (x.Type, x.DestinationInbox)).Single());
    }

    [Fact]
    public async Task AProfileUpdate_GoesToEveryFollower_AndIsDoneAgainIfItFails()
    {
        var (db, alice, saves) = New();
        for (var i = 0; i < 601; i++)
        {
            Follow(db, alice, $"https://s{i}.example/users/bob");
        }

        db.FederatedActivities.Add(new FederatedActivity
        {
            ActivityId = "fanout-1",
            Username = "alice",
            Type = "ProfileUpdateFanout",
            Direction = ActivityDirection.Outbound,
            PayloadJson = System.Text.Json.JsonSerializer.Serialize(new { UserId = alice.Id, Username = "alice", Scheme = "https", Host = "studiofed.example" })
        });
        await db.SaveChangesAsync();
        var job = Assert.Single(await ClaimAsync(saves));

        // The save of the deliveries fails; the one after it, which records that, doesn't.
        saves.Fail = new DbUpdateException("No room.");
        saves.Times = 1;
        await using (var worker = saves.NewContext())
        {
            await Delivery(worker).DeliverClaimedAsync(job);
        }

        await using (var worker = saves.NewContext())
        {
            job = await worker.FederatedActivities.AsNoTracking().SingleAsync();
            Assert.StartsWith("failed:", job.DeliveryStatus);
            Assert.NotNull(job.NextRetryUtc);
            await Delivery(worker).DeliverClaimedAsync(job);
        }

        await using var after = saves.NewContext();
        Assert.Equal(601, await after.FederatedActivities.CountAsync(x => x.Type == "Update"));
        Assert.Equal("delivered", (await after.FederatedActivities.SingleAsync(x => x.Type == "ProfileUpdateFanout")).DeliveryStatus);
    }

    [Fact]
    public async Task DeletingAComment_CancelsWhatHasntGoneOut()
    {
        var (db, alice, saves) = New();
        Follow(db, alice, InteractionKit.Carol);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db, PostVisibility.Public);
        var comments = InteractionKit.CommentsFor(db);
        var added = await comments.AddAsync(Request(), Viewer(alice), post, "Hello");

        await comments.DeleteAsync(Request(), (await comments.FindAsync(added.Id))!);

        await using var after = saves.NewContext();
        var rows = await after.FederatedActivities.Where(x => x.ObjectKey != null && x.ObjectKey != post.Id.ToString()).OrderBy(x => x.CreatedUtc).ToListAsync();
        Assert.Equal([("Create", "cancelled"), ("Delete", "pending")], rows.Select(x => (x.Type, x.DeliveryStatus)));
    }

    [Fact]
    public async Task NarrowingAPost_CancelsWhatHasntGoneOut_ToThoseWhoLoseIt()
    {
        const string relay = "https://relay.example/inbox";
        var (db, alice, saves) = New();
        Follow(db, alice, InteractionKit.Carol);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db, relays: [relay]);
        // Mentioned, without following: one on a server of their own, one on a follower's server.
        string[] mentioned = [InteractionKit.Dave, "https://remote.example/users/erin"];
        post.Mentions = [.. mentioned.Select(x => new PostMention(x, x, x, x, $"{x}/inbox"))];
        db.FederatedActivities.AddRange(mentioned.Select(x => Waiting(post, $"{x}/inbox")));
        await db.SaveChangesAsync();

        await Posting(db, relay).UpdatePostAsync(Request(), post, new PostEdits(Visibility: PostVisibility.FollowersOnly));

        var claimed = await ClaimAsync(saves);
        Assert.Equal(
            [("Create", $"{InteractionKit.Carol}/inbox"), ("Delete", $"{InteractionKit.Dave}/inbox"), ("Delete", relay)],
            claimed.Select(x => (x.Type, x.DestinationInbox)).Order());
        await using var after = saves.NewContext();
        Assert.Equal([$"{InteractionKit.Carol}/inbox"], await after.FederatedActivities.Where(x => x.Type == "Update").Select(x => x.DestinationInbox).ToListAsync());
        Assert.Equal(
            [$"{InteractionKit.Dave}/inbox", relay, "https://remote.example/users/erin/inbox"],
            await after.FederatedActivities.Where(x => x.DeliveryStatus == "cancelled").Select(x => x.DestinationInbox).OrderBy(x => x).ToListAsync());
    }

    [Fact]
    public async Task WhenAServersInboxChanges_WhatFollowsStillWaits()
    {
        const string old = "https://big.example/users/bob/inbox";
        var (db, alice, saves) = New();
        var post = await CreateAsync(db);
        db.FederatedActivities.Add(Waiting(post, old));
        Follow(db, alice, "https://big.example/users/bob", "https://big.example/inbox");
        await db.SaveChangesAsync();

        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Caption: "New"));

        await using var after = saves.NewContext();
        Assert.Equal(["https://big.example/inbox", old], await after.FederatedActivities.Where(x => x.Type == "Update").Select(x => x.DestinationInbox).OrderBy(x => x).ToListAsync());
        Assert.Equal([("Create", old), ("Update", "https://big.example/inbox")], (await ClaimAsync(saves)).Select(x => (x.Type, x.DestinationInbox!)).Order());
    }

    [Fact]
    public async Task NarrowingAPost_WhileItsBeingSent_DoesntSendTheEditToThoseWhoLoseIt()
    {
        const string erin = "https://remote.example/users/erin", former = "https://remote.example/users/frank/inbox";
        var (db, alice, saves) = New();
        Follow(db, alice, InteractionKit.Carol);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db);
        post.Mentions = [new PostMention(erin, erin, erin, erin, $"{erin}/inbox")];
        // Frank followed when it was posted, but doesn't now.
        db.FederatedActivities.AddRange(Waiting(post, $"{erin}/inbox"), Waiting(post, former));
        await db.SaveChangesAsync();
        Assert.Equal(3, (await ClaimAsync(saves)).Count);
        db.ChangeTracker.Clear();

        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Visibility: PostVisibility.FollowersOnly));
        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Caption: "New"));

        await using var after = saves.NewContext();
        // Carol's server keeps its copy, so nobody there gets a Delete, and one Update has both edits.
        Assert.Equal(
            [("Update", $"{InteractionKit.Carol}/inbox")],
            (await after.FederatedActivities.Where(x => x.DestinationInbox != null && x.Type != "Create").ToListAsync()).Select(x => (x.Type, x.DestinationInbox!)));
        Assert.Equal(2, await after.FederatedActivities.CountAsync(x => x.DeliveryStatus == "cancelled"));
    }

    [Theory]
    [InlineData("https://big.example/inbox")]
    [InlineData("https://big.example/relay")]
    public async Task NarrowingAPost_LeavesItToFollowers_OnAServerThatsAlsoARelay(string relay)
    {
        const string shared = "https://big.example/inbox";
        var (db, alice, saves) = New();
        Follow(db, alice, "https://big.example/users/bob", shared);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db, relays: [relay]);

        await Posting(db, relay).UpdatePostAsync(Request(), post, new PostEdits(Visibility: PostVisibility.Unlisted));

        await using var after = saves.NewContext();
        var rows = (await after.FederatedActivities.Where(x => x.DestinationInbox != null).ToListAsync()).Select(x => (x.Type, x.DestinationInbox!, x.DeliveryStatus)).Order();
        Assert.Equal(relay == shared
            ? [("Create", shared, "pending"), ("Update", shared, "pending")]
            : [("Create", shared, "pending"), ("Create", shared, "pending"), ("Create", relay, "cancelled"), ("Delete", relay, "pending"), ("Update", shared, "pending")], rows);
    }

    [Fact]
    public async Task ARelayOnAFollowersServer_StillHearsWhenAPostIsNarrowedOrWidened()
    {
        const string relay = "https://big.example/relay", shared = "https://big.example/inbox";
        var (db, alice, saves) = New();
        Follow(db, alice, "https://big.example/users/bob", shared);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db, relays: [relay, shared]);
        await DeliveredAsync(saves);

        await Posting(db, relay, shared).UpdatePostAsync(Request(), post, new PostEdits(Visibility: PostVisibility.FollowersOnly));
        Assert.Equal([("Delete", relay), ("Update", shared)], await DeliveredAsync(saves));

        await Posting(db, relay, shared).UpdatePostAsync(Request(), post, new PostEdits(Visibility: PostVisibility.Public));
        // Servers behind the relay don't have it, though the follower at the same inbox does.
        Assert.Equal([("Create", shared), ("Create", relay), ("Update", shared)], await DeliveredAsync(saves));
    }

    [Fact]
    public async Task EditingAPost_TakesItFromAMentionWhoCanNoLongerSeeIt()
    {
        const string solo = "https://solo.example/users/erin", remote = "https://remote.example/users/frank";
        var (db, alice, saves) = New();
        Follow(db, alice, InteractionKit.Carol);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db, PostVisibility.FollowersOnly);
        // They followed when it was posted, but don't now.
        post.Mentions = [new PostMention(solo, solo, solo, solo, $"{solo}/inbox"), new PostMention(remote, remote, remote, remote, $"{remote}/inbox")];
        db.FederatedActivities.AddRange(Waiting(post, $"{solo}/inbox"), Waiting(post, $"{remote}/inbox"));
        await db.SaveChangesAsync();

        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Caption: "New"));

        await using var after = saves.NewContext();
        Assert.Equal(
            [("Create", $"{InteractionKit.Carol}/inbox", "pending"), ("Create", $"{InteractionKit.Carol}/inbox", "pending"), ("Create", $"{remote}/inbox", "cancelled"), ("Create", $"{solo}/inbox", "cancelled"),
                ("Delete", $"{solo}/inbox", "pending"), ("Update", $"{InteractionKit.Carol}/inbox", "pending")],
            (await after.FederatedActivities.Where(x => x.DestinationInbox != null).ToListAsync()).Select(x => (x.Type, x.DestinationInbox!, x.DeliveryStatus)).Order());
    }

    [Fact]
    public async Task NarrowingAPost_SendsItAgain_WhenAFollowersInboxHasChanged()
    {
        const string bob = "https://big.example/users/bob", shared = "https://big.example/inbox";
        var (db, alice, saves) = New();
        Follow(db, alice, bob);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db);
        var follow = await db.FollowRequests.SingleAsync();
        follow.RemoteInbox = shared;
        await db.SaveChangesAsync();

        // That an edit is on its way to the new one doesn't mean the post is.
        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Caption: "New"));
        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Visibility: PostVisibility.FollowersOnly));

        Assert.Equal([("Create", shared), ("Update", shared)], await DeliveredAsync(saves));
    }

    [Fact]
    public async Task NarrowingAPost_SendsItAgain_ToAMentionWhoWasReachedAsAFollower()
    {
        const string bob = "https://big.example/users/bob";
        var (db, alice, saves) = New();
        db.FollowRequests.Remove(Follow(db, alice, bob, "https://big.example/inbox"));
        await db.SaveChangesAsync();
        var post = await CreateAsync(db);
        post.Mentions = [new PostMention(bob, bob, bob, bob, $"{bob}/inbox")];
        db.FederatedActivities.AddRange(Waiting(post, "https://big.example/inbox"), Waiting(post, "https://relay.example/inbox"));
        await db.SaveChangesAsync();

        await Posting(db, "https://relay.example/inbox").UpdatePostAsync(Request(), post, new PostEdits(Visibility: PostVisibility.Unlisted));

        Assert.Equal([("Create", $"{bob}/inbox"), ("Delete", "https://relay.example/inbox"), ("Update", $"{bob}/inbox")], await DeliveredAsync(saves));
    }

    [Fact]
    public async Task EditingAFollowersPost_StopsItGoingToAServerWithoutFollowers()
    {
        const string shared = "https://solo.example/inbox";
        var (db, alice, saves) = New();
        var follow = Follow(db, alice, "https://solo.example/users/frank", shared);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db, PostVisibility.FollowersOnly);
        db.FollowRequests.Remove(follow);
        await db.SaveChangesAsync();

        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Caption: "New"));

        Assert.Equal([("Delete", shared)], await DeliveredAsync(saves));
    }

    [Fact]
    public async Task EditingAPost_SendsItAgain_WhenADroppedMentionIsAFollowerWithANewInbox()
    {
        const string bob = "https://big.example/users/bob", current = "https://big.example/bob/inbox";
        var (db, alice, saves) = New();
        Follow(db, alice, bob).RemoteInbox = current;
        await db.SaveChangesAsync();
        var post = await CreateAsync(db, PostVisibility.FollowersOnly);
        await DeliveredAsync(saves);
        db.ChangeTracker.Clear();
        post.Mentions = [new PostMention(bob, bob, bob, bob, $"{bob}/inbox")];
        db.FederatedActivities.Add(Waiting(post, $"{bob}/inbox"));
        await db.SaveChangesAsync();

        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Caption: "New"));

        Assert.Equal([("Create", current), ("Update", current)], await DeliveredAsync(saves));
    }

    [Fact]
    public async Task NarrowingAPost_TellsARelay_ThatAlsoFollowsThroughAnotherInbox()
    {
        const string relay = "https://relay.example/actor/inbox", shared = "https://relay.example/inbox";
        var (db, alice, saves) = New();
        Follow(db, alice, "https://relay.example/actor", shared);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db, relays: [relay]);
        await DeliveredAsync(saves);

        await Posting(db, relay).UpdatePostAsync(Request(), post, new PostEdits(Visibility: PostVisibility.FollowersOnly));

        Assert.Equal([("Delete", relay), ("Update", shared)], await DeliveredAsync(saves));
    }

    [Fact]
    public async Task NarrowingAPost_LeavesItToFollowers_WhenAMentionSharesTheirInbox()
    {
        const string shared = "https://big.example/inbox";
        var (db, alice, saves) = New();
        Follow(db, alice, "https://big.example/users/bob", shared);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db);
        post.Mentions = [new PostMention("erin", "erin", "https://big.example/users/erin", "https://big.example/@erin", shared)];

        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Visibility: PostVisibility.FollowersOnly));

        await using var after = saves.NewContext();
        Assert.Equal(
            [("Create", "pending"), ("Update", "pending")],
            (await after.FederatedActivities.Where(x => x.DestinationInbox != null).ToListAsync()).Select(x => (x.Type, x.DeliveryStatus)).Order());
    }

    [Fact]
    public async Task NarrowingAPost_StopsItGoingToAnOldRelay()
    {
        const string relay = "https://relay.example/inbox";
        var (db, _, saves) = New();
        var post = await CreateAsync(db, relays: [relay]);

        // No longer a relay by the time of the edit.
        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Visibility: PostVisibility.FollowersOnly));

        Assert.Equal([("Delete", relay)], (await ClaimAsync(saves)).Select(x => (x.Type, x.DestinationInbox!)));
    }

    [Theory]
    [InlineData(PostVisibility.Unlisted, false)]
    [InlineData(PostVisibility.FollowersOnly, true)]
    [InlineData(PostVisibility.Private, true)]
    [InlineData(null, true)]
    public async Task ServersHoldingAPostThroughABoostLikeOrComment_LoseItWithTheRest(PostVisibility? visibility, bool told)
    {
        var (db, alice, saves) = New();
        var bob = InteractionKit.AddUser(db, "bob");
        Follow(db, alice, "https://keeps.example/users/carol");
        Follow(db, bob, "https://viabob.example/users/dave", "https://viabob.example/inbox");
        Follow(db, bob, "https://keeps.example/users/erin");
        foreach (var name in new[] { "booster", "liker", "commenter" })
        {
            db.RemoteActors.Add(new RemoteActor { Uri = $"https://{name}.example/u", Username = name, Domain = $"{name}.example", Inbox = $"https://{name}.example/u/inbox" });
        }

        await db.SaveChangesAsync();
        var post = await CreateAsync(db);
        db.AddRange(
            new AnnounceActivity { PostId = post.Id, LocalUserId = bob.Id, ActivityId = "1" },
            new AnnounceActivity { PostId = post.Id, RemoteActorId = "https://booster.example/u", ActivityId = "2" },
            new LikeActivity { PostId = post.Id, RemoteActorId = "https://liker.example/u", ActivityId = "3" },
            new Comment { PostId = post.Id, RemoteActorId = "https://commenter.example/u", Uri = "https://commenter.example/c", Content = "Nice" });
        await db.SaveChangesAsync();

        if (visibility is { } to)
        {
            await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Visibility: to));
        }
        else
        {
            await Posting(db).DeletePostAsync(Request(), post);
        }

        string[] elsewhere = ["https://booster.example/u/inbox", "https://commenter.example/u/inbox", "https://liker.example/u/inbox", "https://viabob.example/inbox"];
        // Carol follows Alice, so a followers-only post stays on her server, which Erin is on too.
        string[] followers = visibility == PostVisibility.FollowersOnly ? [] : ["https://keeps.example/users/carol/inbox"];
        string[] erin = visibility == PostVisibility.FollowersOnly ? [] : ["https://keeps.example/users/erin/inbox"];
        await using var after = saves.NewContext();
        Assert.Equal(
            told ? [.. elsewhere.Concat(followers).Concat(erin).Order()] : [],
            (await after.FederatedActivities.Where(x => x.Type == "Delete" && x.DestinationInbox != null).ToListAsync()).Select(x => x.DestinationInbox).Order());
    }

    [Theory]
    [InlineData(PostVisibility.Unlisted, true)]
    [InlineData(null, true)]
    [InlineData(PostVisibility.Public, false)]
    public async Task ARelayThatGetsNoPostsNow_StillHearsWhenAnOlderOneGoes(PostVisibility? visibility, bool told)
    {
        const string relay = "https://relay.example/inbox";
        var (db, _, saves) = New();
        var post = await CreateAsync(db);
        var posting = Posting(db, new Relays { Unused = [relay] });

        await (visibility is { } to ? posting.UpdatePostAsync(Request(), post, new PostEdits(Caption: "New", Visibility: to)) : posting.DeletePostAsync(Request(), post));

        Assert.Equal(told ? [("Delete", relay)] : [], (await ClaimAsync(saves)).Select(x => (x.Type, x.DestinationInbox!)));
    }

    // What's kept from older versions as a relay may be any server someone followed us from.
    [Fact]
    public async Task ServersWhereSomeoneKeepsThePost_ArentToldItsGone_ForOnceHavingFollowedUs()
    {
        var (db, alice, saves) = New();
        Follow(db, alice, "https://far.example/users/bob");
        await db.SaveChangesAsync();
        var post = await CreateAsync(db);
        foreach (var sent in await ClaimAsync(saves))
        {
            await new PostgresActivityRepository(db).MarkDeliveredAsync(sent.Id, true, "202");
        }

        await Posting(db, new Relays { Unused = ["https://far.example/inbox"] }).UpdatePostAsync(Request(), post, new PostEdits(Caption: "New", Visibility: PostVisibility.Unlisted));

        Assert.DoesNotContain(await ClaimAsync(saves), x => x.Type == "Delete");
    }

    [Fact]
    public async Task DeletingAPrivatePost_ReachesServersThatHoldItFromBefore()
    {
        var (db, alice, saves) = New();
        db.RemoteActors.Add(new RemoteActor { Uri = InteractionKit.Dave, Username = "dave", Domain = "other.example", Inbox = $"{InteractionKit.Dave}/inbox" });
        await db.SaveChangesAsync();
        var post = await CreateAsync(db, PostVisibility.Private);
        db.LikeActivities.Add(new LikeActivity { PostId = post.Id, RemoteActorId = InteractionKit.Dave, ActivityId = "1" });
        await db.SaveChangesAsync();

        await Posting(db).DeletePostAsync(Request(), post);

        var sent = Assert.Single(await ClaimAsync(saves));
        Assert.Equal(("Delete", $"{InteractionKit.Dave}/inbox"), (sent.Type, sent.DestinationInbox));
    }

    // Some servers show a post to whoever's own inbox it came to, so a Create goes only to its audience.
    [Fact]
    public async Task ANewAudience_DoesntReachOthersOnItsServers()
    {
        const string erin = "https://remote.example/users/erin/inbox";
        var (db, alice, saves) = New();
        Follow(db, alice, InteractionKit.Carol);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db, PostVisibility.Private);
        foreach (var type in new[] { "Create", "Delete" })
        {
            var waiting = Waiting(post, erin);
            waiting.Type = type;
            db.FederatedActivities.Add(waiting);
        }

        await db.SaveChangesAsync();

        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Visibility: PostVisibility.FollowersOnly));

        await using var after = saves.NewContext();
        Assert.Equal(2, await after.FederatedActivities.CountAsync(x => x.DestinationInbox == erin));
        Assert.Equal(1, await after.FederatedActivities.CountAsync(x => x.DestinationInbox == $"{InteractionKit.Carol}/inbox"));
    }

    [Fact]
    public async Task UndoingABoostOrLike_CancelsWhatHasntGoneOut()
    {
        var (db, alice, saves) = New();
        Follow(db, alice, InteractionKit.Dave);
        var remote = InteractionKit.AddCarol(db);
        var theirs = new RemotePost { Uri = "https://remote.example/p/1", RemoteActorId = remote.Id, RemoteActor = remote, Visibility = RemotePostVisibility.Public };
        db.RemotePosts.Add(theirs);
        await db.SaveChangesAsync();
        var post = InteractionKit.AddPost(db, alice);
        post.Owner = alice;
        var (likes, boosts) = (TestLikes.For(db), TestBoosts.For(db));
        await likes.LikeRemoteAsync(Request(), Viewer(alice), theirs);
        await boosts.BoostRemoteAsync(Request(), Viewer(alice), theirs);
        await boosts.BoostAsync(Request(), Viewer(alice), post);

        await likes.UnlikeRemoteAsync(Request(), Viewer(alice), theirs);
        await boosts.UnboostAsync(Request(), Viewer(alice), post);
        await boosts.UnboostRemoteAsync(Request(), Viewer(alice), theirs);

        await using var after = saves.NewContext();
        Assert.Equal(["Announce", "Announce", "Announce", "Like"], await after.FederatedActivities.Where(x => x.DeliveryStatus == "cancelled").Select(x => x.Type).OrderBy(x => x).ToListAsync());
        Assert.Equal(["Undo", "Undo", "Undo", "Undo"], (await ClaimAsync(saves)).Select(x => x.Type));
    }

    // ---- helpers ----

    [Fact]
    public async Task EditingAPost_PutsTheNewContent_InWhatHasntGoneOutYet()
    {
        var (db, alice, saves) = New();
        Follow(db, alice, InteractionKit.Carol);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db);
        // Refused once, and to be tried again in a while.
        var retry = DateTimeOffset.UtcNow.AddHours(3);
        var create = await db.FederatedActivities.SingleAsync(x => x.DestinationInbox != null);
        (create.DeliveryStatus, create.DeliveryAttempts, create.NextRetryUtc) = ("failed:503", 9, retry);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Caption: "Second"));
        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Caption: "Third"));

        await using var after = saves.NewContext();
        var rows = await after.FederatedActivities.Where(x => x.DestinationInbox != null).OrderBy(x => x.CreatedUtc).ToListAsync();
        Assert.Equal(["Create", "Update"], rows.Select(x => x.Type));
        Assert.All(rows, x => Assert.Contains("Third", x.PayloadJson));
        // Not sooner, but with all its attempts again.
        Assert.Equal((0, retry), (rows[0].DeliveryAttempts, rows[0].NextRetryUtc!.Value));
    }

    [Fact]
    public async Task EditingAPost_StillSendsAnUpdate_AfterADeliveryThatsBeingMade()
    {
        var (db, alice, saves) = New();
        Follow(db, alice, InteractionKit.Carol);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db);
        Assert.Single(await ClaimAsync(saves));
        db.ChangeTracker.Clear();

        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Caption: "Second"));

        await using var after = saves.NewContext();
        var rows = await after.FederatedActivities.Where(x => x.DestinationInbox != null).OrderBy(x => x.CreatedUtc).ToListAsync();
        // The Create may be going out as it was, so an Update follows. If it fails, it goes out as the post is now.
        Assert.Equal(["Create", "Update"], rows.Select(x => x.Type));
        Assert.All(rows, x => Assert.Contains("Second", x.PayloadJson));
        Assert.True(rows[0].ClaimedUntilUtc > DateTimeOffset.UtcNow);
    }

    // Two edits that overlap: the later one was read before the earlier one was saved.
    [Fact]
    public async Task AnEditFromAnOldCopy_ChangesOnlyWhatItNames()
    {
        var (db, alice, saves) = New();
        Follow(db, alice, InteractionKit.Carol);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db);
        await DeliveredAsync(saves);
        await using var other = saves.NewContext();
        var old = await new PostgresImageRepository(other).FindAsync(post.Id);
        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Tags: ["sea"], Visibility: PostVisibility.FollowersOnly, License: PhotoLicense.CcBy, Sensitive: true, ContentWarning: "Spiders"));

        var saved = await Posting(other).UpdatePostAsync(Request(), old!, new PostEdits(Caption: "New"));

        Assert.Equal(("New", PostVisibility.FollowersOnly, PhotoLicense.CcBy, "Spiders"), (saved!.Caption, saved.Visibility, saved.License, saved.ContentWarning));
        Assert.Equal(["sea"], saved.Tags);
        await using var after = saves.NewContext();
        var stored = await after.ImagePosts.SingleAsync(x => x.Id == post.Id);
        Assert.Equal(("New", PostVisibility.FollowersOnly, PhotoLicense.CcBy), (stored.Caption, stored.Visibility, stored.License));
        var waiting = await after.FederatedActivities.Where(x => x.DeliveryStatus == "pending" && x.DestinationInbox != null && x.Type != "Delete").ToListAsync();
        Assert.NotEmpty(waiting);
        Assert.All(waiting, x => Assert.DoesNotContain("activitystreams#Public", x.PayloadJson));
    }

    [Fact]
    public async Task AnEditOfAPostThatsGone_SavesAndSendsNothing()
    {
        var (db, _, saves) = New();
        var post = await CreateAsync(db);
        await using var other = saves.NewContext();
        var old = await new PostgresImageRepository(other).FindAsync(post.Id);
        await Posting(db).DeletePostAsync(Request(), post);
        var before = await other.FederatedActivities.CountAsync();

        Assert.Null(await Posting(other).UpdatePostAsync(Request(), old!, new PostEdits(Caption: "New")));

        Assert.Equal(before, await other.FederatedActivities.CountAsync());
    }

    [Theory]
    [InlineData(PostVisibility.Public, true)]
    [InlineData(PostVisibility.FollowersOnly, false)]
    public async Task AnEdit_ReachesServersHoldingThePostThroughABoostLikeOrComment_WhileAnyoneCanSeeIt(PostVisibility visibility, bool told)
    {
        var (db, alice, saves) = New();
        var bob = InteractionKit.AddUser(db, "bob");
        Follow(db, alice, "https://keeps.example/users/carol");
        Follow(db, bob, "https://viabob.example/users/dave", "https://viabob.example/inbox");
        foreach (var (name, host) in new[] { ("booster", "booster"), ("liker", "liker"), ("commenter", "commenter"), ("blocked", "blocked"), ("suspended", "suspended"), ("erin", "keeps") })
        {
            db.RemoteActors.Add(new RemoteActor { Uri = $"https://{host}.example/{name}", Username = name, Domain = $"{host}.example", Inbox = $"https://{host}.example/{name}/inbox" });
        }

        await db.SaveChangesAsync();
        var post = await CreateAsync(db, visibility);
        await DeliveredAsync(saves);
        db.AddRange(
            new AnnounceActivity { PostId = post.Id, LocalUserId = bob.Id, ActivityId = "1" },
            new AnnounceActivity { PostId = post.Id, RemoteActorId = "https://booster.example/booster", ActivityId = "2" },
            new LikeActivity { PostId = post.Id, RemoteActorId = "https://liker.example/liker", ActivityId = "3" },
            new LikeActivity { PostId = post.Id, RemoteActorId = "https://keeps.example/erin", ActivityId = "4" },
            new LikeActivity { PostId = post.Id, RemoteActorId = "https://blocked.example/blocked", ActivityId = "5" },
            new LikeActivity { PostId = post.Id, RemoteActorId = "https://suspended.example/suspended", ActivityId = "6" },
            new Comment { PostId = post.Id, RemoteActorId = "https://commenter.example/commenter", Uri = "https://commenter.example/c", Content = "Nice" },
            new BlockedUser { RemoteActorId = "https://blocked.example/blocked" },
            new BlockedDomain { Domain = "suspended.example", Severity = DomainBlockSeverity.Suspend });
        await db.SaveChangesAsync();

        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Caption: "New"));

        // Erin's server has it through Carol, who follows Alice.
        string[] elsewhere = ["https://booster.example/booster/inbox", "https://commenter.example/commenter/inbox", "https://liker.example/liker/inbox", "https://viabob.example/inbox"];
        Assert.Equal(
            ((string[])["https://keeps.example/users/carol/inbox", .. told ? elsewhere : []]).Order().Select(x => ("Update", x)),
            await DeliveredAsync(saves));
    }

    [Theory]
    [InlineData(PostVisibility.FollowersOnly, true)]
    [InlineData(PostVisibility.Unlisted, false)]
    [InlineData(null, true)]
    public async Task ServersWhoseFollowersHaveLeft_HearWhenAPostIsRestrictedOrDeleted_Once(PostVisibility? visibility, bool told)
    {
        const string left = "https://left.example/users/dave/inbox";
        var (db, alice, saves) = New();
        Follow(db, alice, "https://keeps.example/users/carol");
        var dave = Follow(db, alice, "https://left.example/users/dave");
        // Their server has the post for Carol too.
        var erin = Follow(db, alice, "https://keeps.example/users/erin");
        await db.SaveChangesAsync();
        var post = await CreateAsync(db);
        await DeliveredAsync(saves);
        db.FollowRequests.RemoveRange(dave, erin);
        await db.SaveChangesAsync();

        await (visibility is { } to ? Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Visibility: to)) : Posting(db).DeletePostAsync(Request(), post));

        var sent = await DeliveredAsync(saves);
        Assert.Equal(told, sent.Contains(("Delete", left)));
        Assert.DoesNotContain(sent, x => x == ("Update", left));
        Assert.Equal(visibility is null, sent.Contains(("Delete", "https://keeps.example/users/erin/inbox")));
        if (visibility == PostVisibility.FollowersOnly)
        {
            // It knows by now.
            await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Visibility: PostVisibility.Private));
            Assert.DoesNotContain(("Delete", left), await DeliveredAsync(saves));
        }
    }

    [Fact]
    public async Task APost_IsFederated_OnceAnotherServerWasSentIt_EvenIfItsTakenBack()
    {
        var (db, alice, saves) = New();
        Follow(db, alice, InteractionKit.Carol);
        await db.SaveChangesAsync();
        var kept = await CreateAsync(db, PostVisibility.Private);
        var post = await CreateAsync(db, PostVisibility.FollowersOnly);
        // On its way, which the page of a post that's just been made already says.
        Assert.True(await Posting(db).IsFederatedAsync(post));

        await DeliveredAsync(saves);
        Assert.True(await Posting(db).IsFederatedAsync(post));
        Assert.False(await Posting(db).IsFederatedAsync(kept));

        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Visibility: PostVisibility.Private));
        Assert.True(await Posting(db).IsFederatedAsync(post));
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("cancelled:admin")]
    [InlineData("dead_letter:HTTP 410")]
    public async Task WhatADeletedPostSent_CantBeRequeued(string status)
    {
        var (db, alice, saves) = New();
        Follow(db, alice, InteractionKit.Carol);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db);
        var create = await db.FederatedActivities.AsNoTracking().Where(x => x.DestinationInbox != null).Select(x => x.Id).SingleAsync();
        await Posting(db).DeletePostAsync(Request(), post);
        await using var admin = saves.NewContext();
        (await admin.FederatedActivities.SingleAsync(x => x.Id == create)).DeliveryStatus = status;
        await admin.SaveChangesAsync();

        Assert.NotNull(await new PostgresFederationMonitor(admin).RetryNowAsync(create));
        Assert.False(await new PostgresActivityRepository(admin).RequeueDeadLetterAsync(create));

        await using var after = saves.NewContext();
        Assert.Equal(status, (await after.FederatedActivities.SingleAsync(x => x.Id == create)).DeliveryStatus);
    }

    [Theory]
    [InlineData(PostVisibility.Public, true)]
    [InlineData(PostVisibility.FollowersOnly, false)]
    [InlineData(PostVisibility.Private, false)]
    public async Task APublicCopy_CantBeRequeued_OnceThePostIsRestricted(PostVisibility now, bool allowed)
    {
        var (db, alice, saves) = New();
        Follow(db, alice, InteractionKit.Carol);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db);
        await using var admin = saves.NewContext();
        var row = await admin.FederatedActivities.SingleAsync(x => x.DestinationInbox != null);
        row.DeliveryStatus = "dead_letter:HTTP 410";
        // With nothing queued to say so.
        (await admin.ImagePosts.SingleAsync(x => x.Id == post.Id)).Visibility = now;
        await admin.SaveChangesAsync();

        Assert.Equal(allowed, await new PostgresFederationMonitor(admin).RetryNowAsync(row.Id) is null);
    }

    [Theory]
    [InlineData("Like", "Undo", false)]
    [InlineData("Announce", "Undo", false)]
    [InlineData("Follow", "Undo", false)]
    [InlineData("Accept", "Reject", false)]
    [InlineData("Undo", "Follow", false)]
    [InlineData("Delete", "Create", false)]
    [InlineData("Undo", "Undo", true)]
    public async Task WhatWasTakenBackSince_CantBeRequeued(string type, string later, bool allowed)
    {
        var (db, _, _) = New();
        var rows = new[] { type, later }.Select((x, i) => new FederatedActivity
        {
            ActivityId = $"{i}",
            Username = "alice",
            Type = x,
            PayloadJson = "{}",
            Direction = ActivityDirection.Outbound,
            DestinationInbox = "https://remote.example/inbox",
            ObjectKey = "https://studiofed.example/1",
            DeliveryStatus = "dead_letter:HTTP 410",
            CreatedUtc = DateTimeOffset.UtcNow.AddMinutes(i - 5)
        }).ToList();
        db.AddRange(rows);
        await db.SaveChangesAsync();

        Assert.Equal(allowed, await new PostgresFederationMonitor(db).RetryNowAsync(rows[0].Id) is null);
        // What came last can be. There's no such comment for the Create.
        Assert.Equal(later != "Create", await new PostgresFederationMonitor(db).RetryNowAsync(rows[1].Id) is null);
    }

    // An edit is on its way to a server that has the post through a boost when the post goes unlisted.
    [Fact]
    public async Task AServerHoldingAPostThroughABoost_KeepsIt_WhenItGoesUnlisted()
    {
        const string booster = "https://booster.example/u/inbox";
        var (db, _, saves) = New();
        db.RemoteActors.Add(new RemoteActor { Uri = "https://booster.example/u", Username = "u", Domain = "booster.example", Inbox = booster });
        await db.SaveChangesAsync();
        var post = await CreateAsync(db, PostVisibility.Public, "https://relay.example/inbox");
        await DeliveredAsync(saves);
        db.AnnounceActivities.Add(new AnnounceActivity { PostId = post.Id, RemoteActorId = "https://booster.example/u", ActivityId = "1" });
        await db.SaveChangesAsync();
        await Posting(db, "https://relay.example/inbox").UpdatePostAsync(Request(), post, new PostEdits(Caption: "New"));

        await Posting(db, "https://relay.example/inbox").UpdatePostAsync(Request(), post, new PostEdits(Visibility: PostVisibility.Unlisted));

        Assert.Equal([("Delete", "https://relay.example/inbox"), ("Update", booster)], await DeliveredAsync(saves));
    }

    [Fact]
    public async Task AStoppedDelivery_IsRequeuedAsThePostIsNow_OrNotAtAll()
    {
        var (db, alice, saves) = New();
        Follow(db, alice, InteractionKit.Carol);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db);
        await using var admin = saves.NewContext();
        var row = await admin.FederatedActivities.SingleAsync(x => x.DestinationInbox != null);
        var old = row.PayloadJson;
        row.DeliveryStatus = "dead_letter:HTTP 410";
        await admin.SaveChangesAsync();
        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Caption: "New"));

        // The server may never have had the post, so what stopped is kept as the post is now.
        admin.ChangeTracker.Clear();
        row = await admin.FederatedActivities.SingleAsync(x => x.Id == row.Id);
        Assert.Equal("dead_letter:HTTP 410", row.DeliveryStatus);
        Assert.Contains("New", row.PayloadJson);
        Assert.Null(await new PostgresFederationMonitor(admin).RetryNowAsync(row.Id));

        // One from before that was done.
        (row.PayloadJson, row.DeliveryStatus) = (old, "dead_letter:HTTP 410");
        await admin.SaveChangesAsync();
        Assert.Contains("edited since", await new PostgresFederationMonitor(admin).RetryNowAsync(row.Id));

        // The edit itself can be, though the database keeps its time less exactly.
        var update = await admin.FederatedActivities.SingleAsync(x => x.Type == "Update" && x.DestinationInbox != null);
        update.DeliveryStatus = "dead_letter:HTTP 410";
        var stored = await admin.ImagePosts.SingleAsync(x => x.Id == post.Id);
        stored.UpdatedUtc = stored.UpdatedUtc!.Value.AddMicroseconds(1);
        await admin.SaveChangesAsync();
        Assert.Null(await new PostgresFederationMonitor(admin).RetryNowAsync(update.Id));
    }

    [Theory]
    [InlineData("Delete", "Create", "https://S.example/inbox", "delivered", "{ }", false)]
    [InlineData("Delete", "Create", "https://other.example/inbox", "delivered", "{ }", true)]
    [InlineData("Delete", "Update", "https://s.example/inbox", "delivered", "{ }", false)]
    [InlineData("Update", "Update", "https://s.example/inbox", "delivered", "{ }", false)]
    // The same edit, sent to two inboxes there.
    [InlineData("Update", "Update", "https://s.example/inbox", "delivered", "{}", true)]
    [InlineData("Update", "Update", "https://s.example/inbox", "cancelled", "{ }", true)]
    [InlineData("Create", "Delete", "https://s.example/inbox", "delivered", "{ }", false)]
    [InlineData("Create", "Delete", "https://relay.example/inbox", "delivered", "{ }", true)]
    public async Task WhatAServerGotSinceAtAnotherInbox_CountsToo(string type, string later, string inbox, string status, string payload, bool allowed)
    {
        var (db, _, _) = New();
        var post = await CreateAsync(db, PostVisibility.Unlisted);
        var old = Waiting(post, "https://s.example/users/carol/inbox");
        (old.Type, old.DeliveryStatus, old.CreatedUtc) = (type, "dead_letter:HTTP 410", DateTimeOffset.UtcNow.AddMinutes(-5));
        var since = Waiting(post, inbox);
        (since.Type, since.DeliveryStatus, since.PayloadJson) = (later, status, payload);
        db.AddRange(old, since);
        await db.SaveChangesAsync();

        Assert.Equal(allowed, await new PostgresFederationMonitor(db).RetryNowAsync(old.Id) is null);
    }

    // The first try may have arrived all the same, and an edit starts the count again.
    [Fact]
    public async Task APostSentOnce_IsFederated_ThoughItsDeliveryFailedAndWasEdited()
    {
        var (db, alice, saves) = New();
        var follow = Follow(db, alice, InteractionKit.Carol);
        await db.SaveChangesAsync();
        var post = await CreateAsync(db);
        await using (var worker = saves.NewContext())
        {
            var row = await worker.FederatedActivities.SingleAsync(x => x.DestinationInbox != null);
            (row.DeliveryStatus, row.DeliveryAttempts) = ("failed:Timeout", 1);
            await new PostgresDeliveryRepository(worker).LogDeliveryAttemptAsync(row.Id, 1, row.DestinationInbox!, false, null, "Timeout", null);
        }

        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Caption: "New"));
        Assert.True(await Posting(db).IsFederatedAsync(post));

        db.FollowRequests.Remove(follow);
        await db.SaveChangesAsync();
        await Posting(db).UpdatePostAsync(Request(), post, new PostEdits(Visibility: PostVisibility.Private));
        Assert.Contains(("Delete", $"{InteractionKit.Carol}/inbox"), await DeliveredAsync(saves));
    }

    [Theory]
    [InlineData("https://remote.example/users/carol/inbox", true)]
    [InlineData("https://remote.example/inbox", true)]
    [InlineData("https://remote.example/users/former/inbox", false)]
    [InlineData("https://left.example/inbox", false)]
    public async Task AFollowersOnlyPost_CantBeRequeued_ToWhereNobodyFollowsItsAuthor(string inbox, bool allowed)
    {
        var (db, alice, _) = New();
        Follow(db, alice, InteractionKit.Carol, "https://remote.example/inbox");
        await db.SaveChangesAsync();
        var post = await CreateAsync(db, PostVisibility.FollowersOnly);
        var row = Waiting(post, inbox);
        row.DeliveryStatus = "dead_letter:HTTP 410";
        db.Add(row);
        await db.SaveChangesAsync();

        Assert.Equal(allowed, await new PostgresFederationMonitor(db).RetryNowAsync(row.Id) is null);
    }

    [Theory]
    [InlineData(PostVisibility.Public, false)]
    [InlineData(PostVisibility.Unlisted, true)]
    [InlineData(PostVisibility.FollowersOnly, true)]
    [InlineData(null, true)]
    public async Task ADelete_CantBeRequeued_OnceThePostIsPublicAgain(PostVisibility? now, bool allowed)
    {
        var (db, _, _) = New();
        var post = await CreateAsync(db, now ?? PostVisibility.Public);
        if (now is null)
        {
            await Posting(db).DeletePostAsync(Request(), post);
        }

        var row = Waiting(post, "https://s.example/inbox");
        (row.Type, row.DeliveryStatus) = ("Delete", "dead_letter:HTTP 410");
        db.Add(row);
        await db.SaveChangesAsync();

        Assert.Equal(allowed, await new PostgresFederationMonitor(db).RetryNowAsync(row.Id) is null);
    }

    private static FederatedActivity Waiting(ImagePost post, string inbox) => new()
    {
        ActivityId = $"{post.Id}:create:mention:{Guid.NewGuid():N}",
        Username = "alice",
        Type = "Create",
        PayloadJson = "{}",
        Direction = ActivityDirection.Outbound,
        DestinationInbox = inbox,
        ObjectKey = post.Id.ToString()
    };

    private sealed class Relays(params string[] inboxes) : IRelayService
    {
        public IReadOnlyList<string> Unused { get; init; } = [];
        public Task<IReadOnlyList<string>> ListRelayInboxesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>(inboxes);
        public Task<IReadOnlyList<string>> ListUnusedRelayInboxesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Unused);
        public object BuildRelayActor(HttpRequest request, string? publicKeyPem) => throw new NotSupportedException();
        public Task ProcessRelayInboxAsync(HttpRequest request, string payloadJson, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<RelaySubscription>> ListSubscriptionsAsync(int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static (AppDbContext Db, LocalUser Alice, Saves Saves) New()
    {
        var saves = new Saves();
        var db = saves.NewContext();
        return (db, InteractionKit.AddUser(db, "alice"), saves);
    }

    private static FollowRequest Follow(AppDbContext db, LocalUser user, string actor, string? sharedInbox = null)
    {
        var follow = new FollowRequest { LocalUserId = user.Id, RemoteActorId = actor, RemoteInbox = $"{actor}/inbox", ActivityId = $"{actor}#follow", Approved = true };
        db.FollowRequests.Add(follow);
        if (sharedInbox is not null)
        {
            db.RemoteActors.Add(new RemoteActor { Uri = actor, Username = actor.Split('/')[^1], Domain = new Uri(actor).Host, Inbox = $"{actor}/inbox", SharedInbox = sharedInbox });
        }

        return follow;
    }

    private static async Task<ImagePost> CreateAsync(AppDbContext db, PostVisibility visibility = PostVisibility.Public, params string[] relays)
    {
        var file = new FormFile(new MemoryStream([1, 2, 3]), 0, 3, "file", "a.png") { Headers = new HeaderDictionary(), ContentType = "image/png" };
        return await Posting(db, relays).CreatePostAsync(Request(), "alice", "A photo", [new NewMedia(file, null)], visibility);
    }

    private static async Task<IReadOnlyList<FederatedActivity>> ClaimAsync(Saves saves)
    {
        await using var db = saves.NewContext();
        return await new PostgresActivityRepository(db).ClaimOutboundAsync(50, TimeSpan.FromMinutes(20));
    }

    // Delivers everything that's waiting, and gives what it was.
    private static async Task<IEnumerable<(string Type, string Inbox)>> DeliveredAsync(Saves saves)
    {
        await using var db = saves.NewContext();
        var rows = await db.FederatedActivities.Where(x => x.DestinationInbox != null && x.DeliveryStatus == "pending").ToListAsync();
        rows.ForEach(x => x.DeliveryStatus = "delivered");
        await db.SaveChangesAsync();
        return rows.Select(x => (x.Type, x.DestinationInbox!)).Order();
    }

    private static async Task<(int Posts, int Comments, int Boosts, int Theirs, int Likes, int Deliveries, string? Caption)> CountsAsync(Saves saves)
    {
        await using var db = saves.NewContext();
        return (await db.ImagePosts.CountAsync(), await db.Comments.CountAsync(), await db.AnnounceActivities.CountAsync(), await db.RemotePostBoosts.CountAsync(),
            await db.RemotePostLikes.CountAsync(), await db.FederatedActivities.CountAsync(x => x.DestinationInbox != null), await db.ImagePosts.OrderBy(x => x.CreatedUtc).Select(x => x.Caption).FirstOrDefaultAsync());
    }

    private static HttpRequest Request() => InteractionKit.Context().HttpContext.Request;

    private static AuthUser Viewer(LocalUser user) => InteractionKit.Viewer(user);

    private static ImagePostingService Posting(AppDbContext db, params string[] relays) => Posting(db, new Relays(relays));

    private static ImagePostingService Posting(AppDbContext db, IRelayService relays) => new(
        new WatermarkTests.MemoryStorage(),
        new PostgresImageRepository(db),
        new PostgresActivityRepository(db),
        new ActivityPubService(InteractionKit.Options()),
        new PostgresUserRepository(db),
        new PostgresFollowRequestRepository(db),
        relays,
        new FakeImageProcessor(),
        new FixedMetadataReader(PhotoExif.Empty),
        new RecordingRenditionQueue(),
        NullLogger<ImagePostingService>.Instance,
        new PostgresAnnounceActivityRepository(db),
        new NoMentions());

    private static FederationDeliveryService Delivery(AppDbContext db) => new(
        new PostgresActivityRepository(db),
        new PostgresUserRepository(db),
        new PostgresFollowRequestRepository(db),
        new ActivityPubService(InteractionKit.Options()),
        new ActivityPubSignatureService(),
        new PostgresDeliveryRepository(db),
        new NoClients(),
        new PublicUrls(InteractionKit.Options()),
        NullLogger<FederationDeliveryService>.Instance,
        new InstanceActor(db));

    private sealed class NoClients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    // Contexts over one database whose saves can be made to fail.
    private sealed class Saves : SaveChangesInterceptor
    {
        private readonly DbContextOptions<AppDbContext> _options;

        public Saves() => _options = TestInbox.NewOptions(this);

        public Exception? Fail { get; set; }
        public int Times { get; set; } = int.MaxValue;

        /// <summary>How many deliveries each save so far added.</summary>
        public List<int> Queued { get; } = [];

        public AppDbContext NewContext() => new(_options);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Queued.Add(eventData.Context!.ChangeTracker.Entries<FederatedActivity>().Count(x => x.State == EntityState.Added && x.Entity.DestinationInbox is not null));
            return Fail is { } failure && Times-- > 0 ? throw failure : ValueTask.FromResult(result);
        }
    }
}
