using System.Text.Json;
using System.Text.Json.Nodes;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

public sealed class RelayFollowsTests
{
    private const string Inbox = "https://relay.example/inbox";
    private const string RelayActor = "https://relay.example/actor";

    [Fact]
    public async Task Subscribe_QueuesAFollowOfPublic_FromTheInstanceActor_Once()
    {
        var (db, follows) = New();

        var first = await follows.SubscribeAsync(Request(), Inbox);
        var again = await follows.SubscribeAsync(Request(), $" {Inbox} ");

        Assert.Equal(first.Id, again.Id);
        Assert.False(first.Approved);
        var sent = await db.FederatedActivities.SingleAsync();
        Assert.Equal(("Follow", InstanceActor.ActivityUsername, Inbox), (sent.Type, sent.Username, sent.DestinationInbox));
        var follow = JsonDocument.Parse(sent.PayloadJson).RootElement;
        Assert.Equal(first.FollowActivityId, follow.GetProperty("id").GetString());
        Assert.Equal($"{Base}/actor", follow.GetProperty("actor").GetString());
        Assert.Equal("https://www.w3.org/ns/activitystreams#Public", follow.GetProperty("object").GetString());
        Assert.True(follow.TryGetProperty("@context", out _));
    }

    [Theory]
    [InlineData("relay.example/inbox")]
    [InlineData("http://relay.example/inbox")]
    [InlineData("https://studiofed.example/inbox")]
    public async Task Subscribe_RefusesAnInboxItCantUse(string inbox)
    {
        var (db, follows) = New();

        await Assert.ThrowsAsync<ArgumentException>(() => follows.SubscribeAsync(Request(), inbox));

        Assert.Empty(db.RelaySubscriptions);
    }

    [Fact]
    public async Task TheRelaysAccept_AtTheInstanceInbox_TurnsTheSubscriptionOn()
    {
        var (db, follows) = New();
        var pending = await follows.SubscribeAsync(Request(), Inbox);
        var relay = Relay(db);

        Assert.Empty(await relay.ListRelayInboxesAsync());

        var controller = RelayInbox(db, follows, Answer("Accept", RelayActor, pending.FollowActivityId!));
        controller.HttpContext.SignedBy(RelayActor);
        Assert.IsType<AcceptedResult>(await controller.RelayInbox(CancellationToken.None));

        var active = await db.RelaySubscriptions.SingleAsync();
        Assert.True(active.Approved);
        Assert.Equal(RelayActor, active.RelayActorId);
        Assert.Equal([Inbox], await relay.ListRelayInboxesAsync());
        // What the relay forwards from now on is treated as relayed, not as its authors' own.
        var forwarded = Activity("Create", Carol, new JsonObject { ["id"] = "https://remote.example/notes/1" });
        var context = Context().HttpContext;
        context.SignedBy(RelayActor);
        Assert.Equal(InboxSender.Relay, await TestInbox.Trust(db).ClassifyAsync(context, forwarded));
    }

    [Fact]
    public async Task TheRelaysAccept_AtTheSharedInbox_TurnsTheSubscriptionOn()
    {
        // AodeRelay answers at the sharedInbox the instance actor advertises (/users/inbox), not /actor/inbox.
        var (db, follows) = New();
        var pending = await follows.SubscribeAsync(Request(), Inbox);

        var controller = Federation(db, Answer("Accept", RelayActor, pending.FollowActivityId!).GetRawText(), relayFollows: follows);
        controller.HttpContext.SignedBy(RelayActor);
        Assert.IsType<AcceptedResult>(await controller.SharedInbox(CancellationToken.None));

        var active = await db.RelaySubscriptions.SingleAsync();
        Assert.True(active.Approved);
        Assert.Equal(RelayActor, active.RelayActorId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARelaysAnnounce_AtTheSharedInbox_KeepsThePost_WhileTheInstanceTakesPart(bool participating)
    {
        var db = TestInbox.NewDb();
        db.RelaySubscriptions.Add(new RelaySubscription { RelayActorId = RelayActor, RelayInbox = Inbox, Approved = true });
        await db.SaveChangesAsync();
        var remote = new StubRemoteActors();
        remote.Objects["https://remote.example/notes/1"] = PublicNote("https://remote.example/notes/1");
        var participation = new RelayParticipationStore(db, InteractionKit.Options());
        await participation.SetEnabledAsync(participating);

        var announce = Activity("Announce", RelayActor, JsonValue.Create("https://remote.example/notes/1"));
        var controller = Federation(db, announce.GetRawText(), remote, relayParticipation: participation);
        controller.HttpContext.SignedBy(RelayActor);
        Assert.IsType<AcceptedResult>(await controller.SharedInbox(CancellationToken.None));

        if (participating)
        {
            Assert.NotNull((await db.RemotePosts.SingleAsync()).RelayedUtc);
        }
        else
        {
            Assert.Empty(db.RemotePosts);
        }
    }

    [Fact]
    public async Task AnAnnounceFromSomeoneWhoIsntARelay_IsAnOrdinaryBoost()
    {
        var db = TestInbox.NewDb();
        // Subscribed, but the relay hasn't accepted yet: its Announces aren't taken as relayed.
        db.RelaySubscriptions.Add(new RelaySubscription { RelayActorId = RelayActor, RelayInbox = Inbox, Approved = false });
        await db.SaveChangesAsync();
        var remote = new StubRemoteActors();
        remote.Objects["https://remote.example/notes/1"] = PublicNote("https://remote.example/notes/1");

        var announce = Activity("Announce", RelayActor, JsonValue.Create("https://remote.example/notes/1"));
        var controller = Federation(db, announce.GetRawText(), remote);
        controller.HttpContext.SignedBy(RelayActor);
        Assert.IsType<AcceptedResult>(await controller.SharedInbox(CancellationToken.None));

        Assert.Empty(db.RemotePosts);
    }

    [Fact]
    public async Task Participation_IsSharedThroughTheDatabase_AndDefaultsToTheSetting()
    {
        var db = TestInbox.NewDb();
        var on = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = Base });
        var off = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = Base, RelayEnabled = false });

        Assert.True(await new RelayParticipationStore(db, on).IsEnabledAsync());
        Assert.False(await new RelayParticipationStore(db, off).IsEnabledAsync());

        // Set through one replica, seen by another, whatever its own setting says.
        await new RelayParticipationStore(db, on).SetEnabledAsync(false);
        Assert.False(await new RelayParticipationStore(db, on).IsEnabledAsync());
        await new RelayParticipationStore(db, off).SetEnabledAsync(true);
        Assert.True(await new RelayParticipationStore(db, off).IsEnabledAsync());
        Assert.Single(db.InstanceSettings);
    }

    [Fact]
    public async Task AnAcceptAtTheSharedInbox_SignedBySomeoneElse_LeavesItPending()
    {
        var (db, follows) = New();
        var pending = await follows.SubscribeAsync(Request(), Inbox);

        var controller = Federation(db, Answer("Accept", RelayActor, pending.FollowActivityId!).GetRawText(), relayFollows: follows);
        controller.HttpContext.SignedBy("https://evil.example/actor");
        // Forwarded, and the relay's server doesn't confirm it: accepted so it isn't retried, but not applied.
        Assert.IsType<AcceptedResult>(await controller.SharedInbox(CancellationToken.None));

        Assert.False((await db.RelaySubscriptions.SingleAsync()).Approved);
    }

    [Fact]
    public async Task AnAnswerFromAnotherServer_IsIgnored_AndARejectEndsTheSubscription()
    {
        var (db, follows) = New();
        var pending = await follows.SubscribeAsync(Request(), Inbox);

        await follows.HandleResponseAsync(Answer("Accept", "https://evil.example/actor", pending.FollowActivityId!));
        Assert.False((await db.RelaySubscriptions.SingleAsync()).Approved);

        await follows.HandleResponseAsync(Answer("Reject", RelayActor, pending.FollowActivityId!));
        Assert.Empty(db.RelaySubscriptions);
    }

    [Fact]
    public async Task AcceptFromARelayThatAlreadyFollowsUs_KeepsOneSubscription()
    {
        var (db, follows) = New();
        db.RelaySubscriptions.Add(new RelaySubscription { RelayActorId = RelayActor, RelayInbox = "https://relay.example/shared", Approved = true });
        await db.SaveChangesAsync();
        var pending = await follows.SubscribeAsync(Request(), Inbox);

        await follows.HandleResponseAsync(Answer("Accept", RelayActor, pending.FollowActivityId!));

        var only = await db.RelaySubscriptions.SingleAsync();
        Assert.Equal((RelayActor, pending.FollowActivityId), (only.RelayActorId, only.FollowActivityId));
    }

    [Fact]
    public async Task Unsubscribe_SendsAnUndoOfOurFollow()
    {
        var (db, follows) = New();
        var subscription = await follows.SubscribeAsync(Request(), Inbox);

        Assert.True(await follows.UnsubscribeAsync(Request(), subscription.Id));
        Assert.False(await follows.UnsubscribeAsync(Request(), subscription.Id));

        Assert.Empty(db.RelaySubscriptions);
        var undo = await db.FederatedActivities.SingleAsync(x => x.Type == "Undo");
        Assert.Equal(Inbox, undo.DestinationInbox);
        var payload = JsonDocument.Parse(undo.PayloadJson).RootElement;
        Assert.Equal(subscription.FollowActivityId, payload.GetProperty("object").GetProperty("id").GetString());
        Assert.Equal("Follow", payload.GetProperty("object").GetProperty("type").GetString());
    }

    private static (AppDbContext, RelayFollows) New()
    {
        var db = TestInbox.NewDb();
        return (db, new RelayFollows(db, new PostgresActivityRepository(db), new PublicUrls(InteractionKit.Options()), InteractionKit.Options()));
    }

    private static RelayService Relay(AppDbContext db)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = Base, RelayEnabled = true });
        return new RelayService(options, new RelayParticipationStore(db, options), new PostgresRelaySubscriptionRepository(db), new PostgresActivityRepository(db));
    }

    private static RelayController RelayInbox(AppDbContext db, RelayFollows follows, JsonElement body)
    {
        var controller = new RelayController(Relay(db), new PublicUrls(InteractionKit.Options()), new InstanceActor(db), TestInbox.Trust(db), follows)
        {
            ControllerContext = Context()
        };
        controller.HttpContext.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(body.GetRawText()));
        return controller;
    }

    private static string PublicNote(string id) => new JsonObject
    {
        ["id"] = id,
        ["type"] = "Note",
        ["attributedTo"] = Carol,
        ["content"] = "<p>From the relay</p>",
        ["published"] = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"),
        ["to"] = new JsonArray("https://www.w3.org/ns/activitystreams#Public"),
        ["attachment"] = new JsonArray(new JsonObject { ["type"] = "Document", ["mediaType"] = "image/jpeg", ["url"] = "https://media.remote.example/0.jpg" })
    }.ToJsonString();

    private static JsonElement Answer(string type, string actor, string followId)
        => Activity(type, actor, new JsonObject { ["id"] = followId, ["type"] = "Follow", ["actor"] = $"{Base}/actor", ["object"] = "https://www.w3.org/ns/activitystreams#Public" });
}
