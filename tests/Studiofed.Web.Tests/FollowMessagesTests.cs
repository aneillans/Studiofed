using System.Text.Json;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

/// <summary>Follows and their answers are saved with what tells the other server, and what arrives is applied whole or not at all.</summary>
public sealed class FollowMessagesTests
{
    private const string FollowId = "https://remote.example/follows/1";

    // ---- sending ----

    [Theory]
    [InlineData("follow")]
    [InlineData("unfollow")]
    [InlineData("approve")]
    [InlineData("reject")]
    [InlineData("remove")]
    [InlineData("subscribe")]
    [InlineData("unsubscribe")]
    [InlineData("receive")]
    public async Task AChange_AndItsMessage_AreSavedTogether(string change)
    {
        // Whichever save fails, there's never one without the other.
        for (var failing = 0; failing < 4; failing++)
        {
            var (changed, sent) = await TryAsync(change, failing);
            Assert.Equal(changed, sent is not null);
            Assert.False(failing == 0 && changed);
        }

        var (done, message) = await TryAsync(change, null);
        Assert.True(done);
        Assert.Equal(change switch { "follow" or "subscribe" => "Follow", "unfollow" or "unsubscribe" => "Undo", "approve" or "receive" => "Accept", _ => "Reject" }, message!.Type);
        Assert.NotNull(message.ObjectKey);
    }

    // Makes one change with a given save failing: whether it was stored, and what was queued for the other server.
    private static async Task<(bool Changed, FederatedActivity? Sent)> TryAsync(string change, int? failing)
    {
        var (db, saves) = New();
        var alice = AddUser(db, "alice");
        var carol = AddCarol(db);
        var row = new FollowRequest { LocalUserId = alice.Id, RemoteActorId = Dave, RemoteInbox = $"{Dave}/inbox", ActivityId = "https://other.example/follows/1", Approved = change == "remove" };
        var relay = new RelaySubscription { RelayActorId = "https://relay.example/actor", RelayInbox = "https://relay.example/inbox", FollowActivityId = $"{Base}/actor#relay-follows/1" };
        db.AddRange(row, relay);
        if (change == "unfollow")
        {
            db.RemoteFollows.Add(new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = carol.Id, FollowActivityId = "f" });
        }

        await db.SaveChangesAsync();
        var before = await StateAsync(saves);

        if (failing is { } skip)
        {
            (saves.Fail, saves.After, saves.Times) = (new DbUpdateException("No room."), skip, 1);
        }

        await using (var context = saves.NewContext())
        {
            try
            {
                await ApplyAsync(context);
            }
            catch (DbUpdateException) when (failing is not null)
            {
            }
        }

        saves.Fail = null;
        await using var after = saves.NewContext();
        return (before != await StateAsync(saves), await after.FederatedActivities.SingleOrDefaultAsync(x => x.Direction == ActivityDirection.Outbound));

        Task ApplyAsync(AppDbContext context) => change switch
        {
            "follow" => FollowsFor(context).FollowAsync(Request(), alice, new FollowTarget(null, carol)),
            "unfollow" => FollowsFor(context).UnfollowAsync(Request(), alice, new FollowTarget(null, carol)),
            "approve" => DecideAsync(context, row.Id, approve: true),
            "reject" => DecideAsync(context, row.Id, approve: false),
            "remove" => new PostgresFollowRequestRepository(context).RemoveAsync(ActivityPub, new PostgresActivityRepository(context), Request(), row, alice),
            "subscribe" => Relays(context).SubscribeAsync(Request(), "https://second.example/inbox"),
            "unsubscribe" => Relays(context).UnsubscribeAsync(Request(), relay.Id),
            _ => Receive(context, "alice", Follow(FollowId))
        };
    }

    [Fact]
    public async Task Unfollowing_CancelsAFollowThatHasntGone_AndTheNextOneWaitsForTheUndo()
    {
        var (db, saves) = New();
        var alice = AddUser(db, "alice");
        var carol = new FollowTarget(null, AddCarol(db));

        await FollowsFor(db).FollowAsync(Request(), alice, carol);
        await Task.Delay(2);
        await FollowsFor(db).UnfollowAsync(Request(), alice, carol);
        await Task.Delay(2);
        await FollowsFor(db).FollowAsync(Request(), alice, carol);

        Assert.Equal(["Follow cancelled", "Undo pending", "Follow pending"], await SentAsync(saves));
        await using var worker = saves.NewContext();
        Assert.Equal("Undo", Assert.Single(await new PostgresActivityRepository(worker).ClaimOutboundAsync(10, TimeSpan.FromMinutes(1))).Type);
    }

    [Fact]
    public async Task ChangingADecision_SendsEachAnswer_AndRepeatingOneDoesnt()
    {
        var (db, saves) = New();
        var alice = AddUser(db, "alice");
        var row = new FollowRequest { LocalUserId = alice.Id, RemoteActorId = Carol, RemoteInbox = $"{Carol}/inbox", ActivityId = FollowId };
        db.Add(row);
        await db.SaveChangesAsync();

        foreach (var approve in new[] { true, true, false, false, true })
        {
            Assert.NotNull(await DecideAsync(db, row.Id, approve));
            await Task.Delay(2);
        }

        Assert.Equal(["Accept cancelled", "Reject cancelled", "Accept pending"], await SentAsync(saves));
        Assert.True(row.Approved && !row.Rejected);
    }

    [Fact]
    public async Task ADecision_IsOnlyTheirs_WhenAnOwnerIsGiven()
    {
        var (db, _) = New();
        var (alice, bob) = (AddUser(db, "alice"), AddUser(db, "bob"));
        var row = new FollowRequest { LocalUserId = alice.Id, RemoteActorId = Carol, RemoteInbox = $"{Carol}/inbox", ActivityId = FollowId };
        db.Add(row);
        await db.SaveChangesAsync();

        Assert.Null(await new PostgresFollowRequestRepository(db).DecideAsync(ActivityPub, new PostgresActivityRepository(db), Request(), row.Id, bob.Id, approve: true));
        Assert.False(row.Approved);
        Assert.Empty(db.FederatedActivities);
    }

    [Fact]
    public async Task RemovingAFollower_RejectsTheirFollow()
    {
        var (db, _) = New();
        var alice = AddUser(db, "alice");
        var row = new FollowRequest { LocalUserId = alice.Id, RemoteActorId = Carol, RemoteInbox = $"{Carol}/inbox", ActivityId = FollowId, Approved = true };
        db.Add(row);
        await db.SaveChangesAsync();

        Assert.True(await new PostgresFollowRequestRepository(db).RemoveAsync(ActivityPub, new PostgresActivityRepository(db), Request(), row, alice));

        Assert.Empty(db.FollowRequests);
        var reject = Assert.Single(db.FederatedActivities);
        Assert.Equal(("Reject", $"{Carol}/inbox"), (reject.Type, reject.DestinationInbox));
        using var payload = JsonDocument.Parse(reject.PayloadJson);
        Assert.StartsWith(Base, payload.RootElement.GetProperty("id").GetString());
        var follow = payload.RootElement.GetProperty("object");
        Assert.Equal((FollowId, Carol, $"{Base}/users/alice"),
            (follow.GetProperty("id").GetString(), follow.GetProperty("actor").GetString(), follow.GetProperty("object").GetString()));
    }

    [Fact]
    public async Task APendingFollowWithNoFollowQueued_GetsOne_UnderItsOwnId()
    {
        var (db, _) = New();
        var (alice, bob, gone) = (AddUser(db, "alice"), AddUser(db, "bob"), AddUser(db, "gone"));
        var carol = AddCarol(db);
        gone.SuspendedUtc = DateTimeOffset.UtcNow;
        var old = DateTimeOffset.UtcNow.AddDays(-3);
        db.RemoteFollows.AddRange(
            new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = carol.Id, FollowActivityId = $"{Base}/users/alice#follows/1", CreatedUtc = old },
            new RemoteFollow { LocalUserId = gone.Id, RemoteActorId = carol.Id, FollowActivityId = $"{Base}/users/gone#follows/1", CreatedUtc = old });
        await db.SaveChangesAsync();
        // Sent in the ordinary way, but as old.
        await FollowsFor(db).FollowAsync(Request(), bob, new FollowTarget(null, carol));
        (await db.RemoteFollows.SingleAsync(x => x.LocalUserId == bob.Id)).CreatedUtc = old;
        await db.SaveChangesAsync();

        Assert.Equal(0, await FollowsFor(db).AskUnsentAsync(old.AddMinutes(-1)));
        Assert.Equal(1, await FollowsFor(db).AskUnsentAsync(DateTimeOffset.UtcNow));
        Assert.Equal(0, await FollowsFor(db).AskUnsentAsync(DateTimeOffset.UtcNow));

        var sent = Assert.Single(db.FederatedActivities, x => x.Username == "alice");
        Assert.Equal(($"{Base}/users/alice#follows/1", "Follow", carol.Inbox), (sent.ActivityId, sent.Type, sent.DestinationInbox));
        using var payload = JsonDocument.Parse(sent.PayloadJson);
        Assert.Equal(sent.ActivityId, payload.RootElement.GetProperty("id").GetString());
        Assert.DoesNotContain(db.FederatedActivities, x => x.Username == "gone");
    }

    // ---- receiving ----

    [Fact]
    public async Task AFollowThatArrivesTwice_IsRecordedAndAnsweredOnce()
    {
        var (db, saves) = New();
        AddUser(db, "alice");
        AddCarol(db);

        await Receive(db, "alice", Follow(FollowId));
        await Receive(db, "alice", Follow(FollowId));

        Assert.True(Assert.Single(db.FollowRequests).Approved);
        Assert.Single(db.FederatedActivities, x => x.Direction == ActivityDirection.Inbound);
        Assert.Equal(["Accept pending"], await SentAsync(saves));
    }

    [Fact]
    public async Task FollowingAgainWithTheSameId_AfterAnUndo_WorksAndIsAnswered()
    {
        var (db, saves) = New();
        AddUser(db, "alice");
        AddCarol(db);
        var undo = Json(new { id = $"{FollowId}/undo", type = "Undo", actor = Carol, @object = new { id = FollowId, type = "Follow", actor = Carol, @object = $"{Base}/users/alice" } });

        for (var i = 0; i < 2; i++)
        {
            await Receive(db, "alice", Follow(FollowId));
            Assert.Single(db.FollowRequests);
            await Receive(db, "alice", undo);
            Assert.Empty(db.FollowRequests);
        }

        Assert.Equal(2, (await SentAsync(saves)).Count(x => x.StartsWith("Accept")));
    }

    [Fact]
    public async Task AnActivityThatNamesSeveralPeople_IsRecordedOnce_AndAFollowIsOnlyOfWhoItsAbout()
    {
        var (db, _) = New();
        var (alice, _) = (AddUser(db, "alice"), AddUser(db, "bob"));
        AddCarol(db);
        var note = Json(new { id = "https://remote.example/creates/1", type = "Create", actor = Carol, @object = new { type = "Note" } });

        foreach (var name in new[] { "bob", "alice" })
        {
            await Receive(db, name, note);
            await Receive(db, name, Follow(FollowId));
        }

        Assert.Equal(alice.Id, Assert.Single(db.FollowRequests).LocalUserId);
        Assert.Equal(2, db.FederatedActivities.Count(x => x.Direction == ActivityDirection.Inbound));
    }

    [Fact]
    public async Task AFlagThatArrivesTwice_IsOneReport_AndSomeoneElsesIdDoesntCount()
    {
        var (db, _) = New();
        AddUser(db, "alice");
        var flag = Json(new { id = "https://remote.example/flags/1", type = "Flag", actor = Carol, @object = $"{Base}/users/alice", content = "spam" });
        // The id is on another server than its actor's, so it isn't taken as given.
        await Receive(db, "alice", Json(new { id = "https://remote.example/flags/1", type = "Create", actor = Dave }));

        await Receive(db, "alice", flag);
        await Receive(db, "alice", flag);

        Assert.Single(db.ModerationReports);
    }

    [Fact]
    public async Task WhatWasSavedAtTheSameMomentByAnotherRequest_IsAppliedAgain()
    {
        var (db, saves) = New();
        AddUser(db, "alice");
        AddCarol(db);
        (saves.Fail, saves.Times) = (Refused(PostgresErrorCodes.UniqueViolation), 1);

        await Receive(db, "alice", Follow(FollowId));

        Assert.True(Assert.Single(db.FollowRequests).Approved);
        Assert.Equal(["Accept pending"], await SentAsync(saves));
    }

    [Theory]
    [InlineData("boost of a post here")]
    [InlineData("boost of a remote post")]
    [InlineData("comment")]
    [InlineData("post")]
    public async Task WhatArrives_IsReportedWhenItCantBeSaved_UnlessItsHereAlready(string kind)
    {
        var (db, saves) = New();
        var alice = AddUser(db, "alice");
        var post = AddPost(db, alice);
        var carol = AddCarol(db);
        db.RemoteFollows.Add(new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = carol.Id, State = RemoteFollowState.Accepted, FollowActivityId = "f" });
        await db.SaveChangesAsync();
        var remote = AddRemotePost(db);
        var at = DateTimeOffset.UtcNow.ToString("O");
        const string Public = "https://www.w3.org/ns/activitystreams#Public";
        var activity = JsonSerializer.SerializeToElement<object>(kind switch
        {
            "boost of a post here" => new { id = "https://remote.example/boosts/1", type = "Announce", actor = Carol, published = at, @object = $"{Base}/posts/{post.Id}" },
            "boost of a remote post" => new { id = "https://remote.example/boosts/1", type = "Announce", actor = Carol, published = at, @object = remote.Uri },
            "comment" => new { id = "https://remote.example/creates/1", type = "Create", actor = Carol, @object = new { id = "https://remote.example/notes/1", type = "Note", attributedTo = Carol, inReplyTo = $"{Base}/posts/{post.Id}", content = "Nice", to = new[] { Public } } },
            _ => new { id = "https://remote.example/creates/2", type = "Create", actor = Carol, @object = new { id = "https://remote.example/notes/2", type = "Note", attributedTo = Carol, content = "Mine", published = at, to = new[] { Public }, attachment = new[] { new { type = "Document", mediaType = "image/jpeg", url = "https://media.remote.example/0.jpg" } } } }
        });
        var before = await StoredAsync();

        foreach (var code in new[] { PostgresErrorCodes.DeadlockDetected, PostgresErrorCodes.ForeignKeyViolation })
        {
            saves.Fail = Refused(code);
            await Assert.ThrowsAsync<DbUpdateException>(HandleAsync);
        }

        foreach (var code in new[] { PostgresErrorCodes.UniqueViolation, PostgresErrorCodes.CharacterNotInRepertoire })
        {
            saves.Fail = Refused(code);
            await HandleAsync();
        }

        Assert.Equal(before, await StoredAsync());
        saves.Fail = null;
        await HandleAsync();
        await HandleAsync();
        Assert.Equal(before + 1, await StoredAsync());

        async Task HandleAsync()
        {
            await using var context = saves.NewContext();
            var posts = RemotePostsFor(context);
            await (kind switch
            {
                "post" => posts.HandleAsync(activity, forwardedByRelay: false),
                "comment" => CommentsFor(context).HandleAsync(Request(), activity),
                _ => BoostsFor(context).HandleAsync(Request(), activity)
            });
        }

        async Task<int> StoredAsync()
        {
            await using var context = saves.NewContext();
            return await context.AnnounceActivities.CountAsync() + await context.RemoteBoosts.CountAsync() + await context.Comments.CountAsync() + await context.RemotePosts.CountAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatsStillToGo_KeepsItsOrder_WhenTheActorGetsANewId(bool bothRows)
    {
        const string Old = "https://remote.example/users/1";
        var (db, _) = New();
        var alice = AddUser(db, "alice");
        var old = new RemoteActor { Uri = Old, Username = "carol", Domain = "remote.example", Inbox = $"{Old}/inbox" };
        db.Add(old);
        var known = bothRows ? AddCarol(db) : old;
        var row = new FollowRequest { LocalUserId = alice.Id, RemoteActorId = Old, RemoteInbox = old.Inbox, ActivityId = FollowId };
        var relay = new RelaySubscription { RelayActorId = Old, RelayInbox = $"{Old}/relay", FollowActivityId = "r" };
        db.AddRange(row, relay);
        await db.SaveChangesAsync();
        await FollowsFor(db).FollowAsync(Request(), alice, new FollowTarget(null, known));
        await DecideAsync(db, row.Id, approve: true);
        db.Add(new FederatedActivity { ActivityId = "r", Type = "Follow", Direction = ActivityDirection.Outbound, DestinationInbox = relay.RelayInbox, ObjectKey = RelayFollows.KeyOf(relay.RelayInbox) });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var now = new RemoteActor { Uri = Carol, Username = "carol", Domain = "remote.example", Inbox = $"{Carol}/inbox" };
        await RemoteActorIds.MoveAsync(db, Old, now, ActivityPub, Request(), []);

        var actor = await db.RemoteActors.SingleAsync();
        await FollowsFor(db).UnfollowAsync(Request(), alice, new FollowTarget(null, actor));
        await DecideAsync(db, row.Id, approve: false);
        await Relays(db).UnsubscribeAsync(Request(), relay.Id);

        var sent = await db.FederatedActivities.ToListAsync();
        Assert.All(sent.Where(x => x.Type is "Follow" or "Accept"), x => Assert.Equal(DeliveryStates.Cancelled, x.DeliveryStatus));
        foreach (var pair in new[] { ("Follow", "Undo", "follow:"), ("Accept", "Reject", "follower:"), ("Follow", "Undo", "relay-follow:") })
        {
            Assert.Single(sent.Where(x => x.ObjectKey!.StartsWith(pair.Item3) && (x.Type == pair.Item1 || x.Type == pair.Item2)).Select(x => x.ObjectKey).Distinct());
        }
    }

    [Fact]
    public async Task AskingAgain_CancelsAnAnswerThatHasntGone()
    {
        var (db, saves) = New();
        var alice = AddUser(db, "alice");
        alice.AutoApproveFollows = false;
        AddCarol(db);
        var row = new FollowRequest { LocalUserId = alice.Id, RemoteActorId = Carol, RemoteInbox = $"{Carol}/inbox", ActivityId = FollowId, Approved = true };
        db.Add(row);
        await db.SaveChangesAsync();
        await new PostgresFollowRequestRepository(db).RemoveAsync(ActivityPub, new PostgresActivityRepository(db), Request(), row, alice);

        await Receive(db, "alice", Follow($"{FollowId}/again"));

        Assert.False(Assert.Single(db.FollowRequests).Approved);
        Assert.Equal(["Reject cancelled"], await SentAsync(saves));
    }

    [Theory]
    [InlineData("#follows/pixelfed-1", true)]
    [InlineData("#follows/1", false)]
    public async Task APendingFollow_IsLeftAlone_WhenItWasBroughtOverOrCantBeSent(string id, bool inbox)
    {
        var (db, _) = New();
        var alice = AddUser(db, "alice");
        var carol = AddCarol(db);
        carol.Inbox = inbox ? carol.Inbox : string.Empty;
        db.Add(new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = carol.Id, FollowActivityId = $"{Base}/users/alice{id}", CreatedUtc = DateTimeOffset.UtcNow.AddDays(-1) });
        await db.SaveChangesAsync();

        Assert.Equal(0, await FollowsFor(db).AskUnsentAsync(DateTimeOffset.UtcNow));
        Assert.Empty(db.FederatedActivities);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAnswerThatArrivesAgain_IsOnlyAboutTheFollowItNames(bool embedded)
    {
        var (db, _) = New();
        var alice = AddUser(db, "alice");
        var carol = new FollowTarget(null, AddCarol(db));
        await FollowsFor(db).FollowAsync(Request(), alice, carol);
        var first = db.RemoteFollows.Single().FollowActivityId;
        var reject = Json(new
        {
            id = "https://remote.example/rejects/1",
            type = "Reject",
            actor = Carol,
            @object = embedded ? new { id = first, type = "Follow", actor = $"{Base}/users/alice", @object = Carol } : (object)first
        });

        await Receive(db, "alice", reject);
        Assert.Empty(db.RemoteFollows);
        await FollowsFor(db).FollowAsync(Request(), alice, carol);
        await Receive(db, "alice", reject);

        Assert.NotEqual(first, Assert.Single(db.RemoteFollows).FollowActivityId);
    }

    [Fact]
    public async Task SuspendingAServer_AnswersEveryFollow_EvenOnesThatShareAnId()
    {
        var (db, _) = New();
        AddUser(db, "alice");
        AddUser(db, "bob");
        AddCarol(db);
        await Receive(db, "alice", Follow(FollowId));
        await Receive(db, "bob", Json(new { id = FollowId, type = "Follow", actor = Carol, @object = $"{Base}/users/bob" }));
        var block = new BlockedDomain { Domain = "remote.example", Severity = DomainBlockSeverity.Suspend };
        db.Add(block);
        await db.SaveChangesAsync();

        await TestDomainBlocks.For(db).PurgeAsync(block.Id);

        var rejects = await db.FederatedActivities.Where(x => x.Type == "Reject").Select(x => x.ActivityId).ToListAsync();
        Assert.Equal(2, rejects.Distinct().Count());
        Assert.NotNull(block.PurgedUtc);
    }

    [Fact]
    public async Task WhatsBeingSent_AndWhatsLeftForAnUnsubscribedRelay_KeepTheirOrderToo()
    {
        const string Old = "https://remote.example/users/1";
        var (db, _) = New();
        var alice = AddUser(db, "alice");
        var (old, carol) = (new RemoteActor { Uri = Old, Username = "carol", Domain = "remote.example", Inbox = $"{Old}/inbox" }, AddCarol(db));
        var relay = new RelaySubscription { RelayActorId = Old, RelayInbox = old.Inbox, FollowActivityId = "r" };
        db.AddRange(old, relay);
        await db.SaveChangesAsync();
        await FollowsFor(db).FollowAsync(Request(), alice, new FollowTarget(null, carol));
        db.FederatedActivities.Single().ClaimedUntilUtc = DateTimeOffset.UtcNow.AddMinutes(5);
        await FollowsFor(db).UnfollowAsync(Request(), alice, new FollowTarget(null, carol));
        await Relays(db).UnsubscribeAsync(Request(), relay.Id);
        db.ChangeTracker.Clear();

        var now = new RemoteActor { Uri = Carol, Username = "carol", Domain = "remote.example", Inbox = $"{Carol}/inbox" };
        await RemoteActorIds.MoveAsync(db, Old, now, ActivityPub, Request(), []);

        var sent = await db.FederatedActivities.ToListAsync();
        Assert.Single(sent.Where(x => x.Username == "alice").Select(x => x.ObjectKey).Distinct());
        Assert.EndsWith(old.Id.ToString("N"), sent.First(x => x.Username == "alice").ObjectKey);
        var undo = sent.Single(x => x.Username != "alice");
        Assert.Equal((now.Inbox, RelayFollows.KeyOf(now.Inbox)), (undo.DestinationInbox, undo.ObjectKey));
    }

    [Fact]
    public async Task AFollowBroughtOverTwice_CanBeUndoneTwice()
    {
        var (db, _) = New();
        var alice = AddUser(db, "alice");
        var carol = AddCarol(db);
        for (var i = 0; i < 2; i++)
        {
            db.Add(new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = carol.Id, State = RemoteFollowState.Accepted, FollowActivityId = $"{Base}/users/alice{RemoteFollow.ImportedId}5" });
            await db.SaveChangesAsync();
            await FollowsFor(db).UnfollowAsync(Request(), alice, new FollowTarget(null, carol));
        }

        Assert.Empty(db.RemoteFollows);
        Assert.Equal(2, db.FederatedActivities.Select(x => x.ActivityId).Distinct().Count());
    }

    [Fact]
    public async Task AnAnswerWithAnIdSeenBefore_StillAnswersAFollowBroughtOver()
    {
        var (db, _) = New();
        var carol = AddCarol(db);
        foreach (var name in new[] { "alice", "bob" })
        {
            db.Add(new RemoteFollow { LocalUserId = AddUser(db, name).Id, RemoteActorId = carol.Id, State = RemoteFollowState.Accepted, FollowActivityId = $"{Base}/users/{name}{RemoteFollow.ImportedId}{name.Length}" });
            await db.SaveChangesAsync();
            await Receive(db, name, Json(new { id = "https://remote.example/reject", type = "Reject", actor = Carol, @object = new { id = $"https://pixelfed.example/{name}", type = "Follow", actor = $"{Base}/users/{name}", @object = Carol } }));
        }

        Assert.Empty(db.RemoteFollows);
    }

    // ---- helpers ----

    private static IActivityPubService ActivityPub => new ActivityPubService(InteractionKit.Options());

    private static (AppDbContext Db, Saves Saves) New()
    {
        var saves = new Saves();
        return (saves.NewContext(), saves);
    }

    private static DbUpdateException Refused(string code) => new("Refused.", new PostgresException("refused", "ERROR", "ERROR", code));

    private static RelayFollows Relays(AppDbContext db) => new(db, new PostgresActivityRepository(db), new PublicUrls(InteractionKit.Options()), InteractionKit.Options());

    private static Task<FollowRequest?> DecideAsync(AppDbContext db, Guid id, bool approve)
        => new PostgresFollowRequestRepository(db).DecideAsync(ActivityPub, new PostgresActivityRepository(db), Request(), id, null, approve);

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private static string Follow(string id) => Json(new { id, type = "Follow", actor = Carol, @object = $"{Base}/users/alice" });

    private static Task Receive(AppDbContext db, string username, string payload)
        => new FederationInboxService(
            new PostgresUserRepository(db),
            new PostgresFollowRequestRepository(db),
            new PostgresBlockedDomainRepository(db),
            new PostgresBlockedUserRepository(db),
            new PostgresModerationRepository(db),
            new NoEmail(),
            new PostgresActivityRepository(db),
            ActivityPub,
            new HttpContextAccessor { HttpContext = Request().HttpContext },
            new PublicUrls(InteractionKit.Options()),
            FollowsFor(db),
            new StubRemoteActors()).ProcessInboundAsync(username, payload);

    // What was sent, oldest first.
    private static async Task<List<string>> SentAsync(Saves saves)
    {
        await using var db = saves.NewContext();
        return [.. (await db.FederatedActivities.Where(x => x.Direction == ActivityDirection.Outbound).ToListAsync()).OrderBy(x => x.CreatedUtc).Select(x => $"{x.Type} {x.DeliveryStatus}")];
    }

    private static async Task<string> StateAsync(Saves saves)
    {
        await using var db = saves.NewContext();
        return Json(new
        {
            follows = await db.RemoteFollows.CountAsync(),
            requests = (await db.FollowRequests.ToListAsync()).Select(x => new { x.RemoteActorId, x.Approved, x.Rejected }),
            relays = await db.RelaySubscriptions.CountAsync()
        });
    }

    // Contexts over one database whose saves can be made to fail.
    private sealed class Saves : SaveChangesInterceptor
    {
        private readonly DbContextOptions<AppDbContext> _options;

        public Saves() => _options = TestInbox.NewOptions(this);

        public Exception? Fail { get; set; }
        public int Times { get; set; } = int.MaxValue;

        /// <summary>How many saves go through before the failing ones.</summary>
        public int After { get; set; }


        public AppDbContext NewContext() => new(_options);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            return Fail is { } failure && After-- <= 0 && Times-- > 0 ? throw failure : ValueTask.FromResult(result);
        }
    }
}
