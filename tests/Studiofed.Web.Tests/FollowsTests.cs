using System.Security.Cryptography;
using System.Text.Json;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Studiofed.Web.Tests;

public sealed class FollowsTests
{
    private const string Base = "https://studiofed.example";

    // ---- Local follows ----

    [Fact]
    public async Task LocalFollow_IsApprovedStraightAway_WhenTheyAcceptFollowers()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob", autoApprove: true);

        var state = await follows.FollowAsync(Request(), alice, new FollowTarget(bob, null));

        Assert.Equal(FollowState.Following, state);
        var row = Assert.Single(db.FollowRequests);
        Assert.Equal(bob.Id, row.LocalUserId);
        Assert.Equal(alice.Id, row.FollowerUserId);
        Assert.Equal($"{Base}/users/alice", row.RemoteActorId);
        Assert.Equal(string.Empty, row.RemoteInbox);
        Assert.True(await follows.IsApprovedFollowerAsync(bob.Id, alice.Id));
        Assert.Empty(db.FederatedActivities);
    }

    [Fact]
    public async Task LocalFollow_WaitsForApproval_WhenTheyApproveFollowers()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob", autoApprove: false);

        Assert.Equal(FollowState.Pending, await follows.FollowAsync(Request(), alice, new FollowTarget(bob, null)));
        Assert.Equal(FollowState.Pending, await follows.StateAsync(alice.Id, new FollowTarget(bob, null)));
        Assert.False(await follows.IsApprovedFollowerAsync(bob.Id, alice.Id));
    }

    [Fact]
    public async Task LocalFollow_CanAskAgain_AfterBeingDeclined()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob", autoApprove: false);
        await follows.FollowAsync(Request(), alice, new FollowTarget(bob, null));
        var row = db.FollowRequests.Single();
        row.Rejected = true;
        await db.SaveChangesAsync();

        Assert.Equal(FollowState.None, await follows.StateAsync(alice.Id, new FollowTarget(bob, null)));
        Assert.Equal(FollowState.Pending, await follows.FollowAsync(Request(), alice, new FollowTarget(bob, null)));
        Assert.False(db.FollowRequests.Single().Rejected);
    }

    [Fact]
    public async Task LocalFollow_OfYourself_IsRefused()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");

        await Assert.ThrowsAsync<InvalidOperationException>(() => follows.FollowAsync(Request(), alice, new FollowTarget(alice, null)));
    }

    [Fact]
    public async Task LocalUnfollow_RemovesTheFollow()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        await follows.FollowAsync(Request(), alice, new FollowTarget(bob, null));

        await follows.UnfollowAsync(Request(), alice, new FollowTarget(bob, null));

        Assert.Empty(db.FollowRequests);
        Assert.Equal(0, await follows.CountFollowingAsync(alice.Id));
    }

    // ---- Remote follows ----

    [Fact]
    public async Task RemoteFollow_SendsFollow_AndStaysPendingUntilAccepted()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var carol = AddRemote(db, "carol", "remote.example");

        var state = await follows.FollowAsync(Request(), alice, new FollowTarget(null, carol));

        Assert.Equal(FollowState.Pending, state);
        var follow = Assert.Single(db.RemoteFollows);
        var activity = Assert.Single(db.FederatedActivities);
        Assert.Equal("Follow", activity.Type);
        Assert.Equal("alice", activity.Username);
        Assert.Equal(carol.Inbox, activity.DestinationInbox);
        using var payload = JsonDocument.Parse(activity.PayloadJson);
        Assert.Equal(follow.FollowActivityId, payload.RootElement.GetProperty("id").GetString());
        Assert.Equal($"{Base}/users/alice", payload.RootElement.GetProperty("actor").GetString());
        Assert.Equal(carol.Uri, payload.RootElement.GetProperty("object").GetString());
        Assert.True(payload.RootElement.TryGetProperty("@context", out _));
    }

    [Fact]
    public async Task RemoteFollow_Twice_SendsOneFollow()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var carol = AddRemote(db, "carol", "remote.example");

        await follows.FollowAsync(Request(), alice, new FollowTarget(null, carol));
        await follows.FollowAsync(Request(), alice, new FollowTarget(null, carol));

        Assert.Single(db.RemoteFollows);
        Assert.Single(db.FederatedActivities);
    }

    [Fact]
    public async Task Accept_FromTheFollowedActor_CompletesTheFollow()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var carol = AddRemote(db, "carol", "remote.example");
        await follows.FollowAsync(Request(), alice, new FollowTarget(null, carol));
        var followId = db.RemoteFollows.Single().FollowActivityId;

        Assert.True(await follows.ApplyResponseAsync(alice.Id, carol.Uri, followId, accepted: true));

        Assert.Equal(FollowState.Following, await follows.StateAsync(alice.Id, new FollowTarget(null, carol)));
        Assert.Equal([carol.Uri], await follows.ListFollowingActorIdsAsync(Request(), alice.Id, 10));
        Assert.Equal(1, await follows.CountFollowingAsync(alice.Id));
    }

    [Fact]
    public async Task Accept_WithoutTheFollowId_MatchesByAccounts()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var carol = AddRemote(db, "carol", "remote.example");
        await follows.FollowAsync(Request(), alice, new FollowTarget(null, carol));

        Assert.True(await follows.ApplyResponseAsync(alice.Id, carol.Uri, followActivityId: null, accepted: true));
        Assert.Equal(RemoteFollowState.Accepted, db.RemoteFollows.Single().State);
    }

    [Fact]
    public async Task Accept_FromSomeoneElse_IsIgnored()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var carol = AddRemote(db, "carol", "remote.example");
        await follows.FollowAsync(Request(), alice, new FollowTarget(null, carol));
        var followId = db.RemoteFollows.Single().FollowActivityId;

        Assert.False(await follows.ApplyResponseAsync(alice.Id, "https://evil.example/users/mallory", followId, accepted: true));
        Assert.Equal(RemoteFollowState.Pending, db.RemoteFollows.Single().State);
    }

    [Fact]
    public async Task Reject_RemovesThePendingFollow()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var carol = AddRemote(db, "carol", "remote.example");
        await follows.FollowAsync(Request(), alice, new FollowTarget(null, carol));

        Assert.True(await follows.ApplyResponseAsync(alice.Id, carol.Uri, db.RemoteFollows.Single().FollowActivityId, accepted: false));
        Assert.Empty(db.RemoteFollows);
    }

    [Fact]
    public async Task RemoteUnfollow_SendsUndoOfTheOriginalFollow()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var carol = AddRemote(db, "carol", "remote.example");
        await follows.FollowAsync(Request(), alice, new FollowTarget(null, carol));
        var followId = db.RemoteFollows.Single().FollowActivityId;

        await follows.UnfollowAsync(Request(), alice, new FollowTarget(null, carol));

        Assert.Empty(db.RemoteFollows);
        var undo = db.FederatedActivities.Single(x => x.Type == "Undo");
        Assert.Equal(carol.Inbox, undo.DestinationInbox);
        using var payload = JsonDocument.Parse(undo.PayloadJson);
        var inner = payload.RootElement.GetProperty("object");
        Assert.Equal("Follow", inner.GetProperty("type").GetString());
        Assert.Equal(followId, inner.GetProperty("id").GetString());
        Assert.Equal(carol.Uri, inner.GetProperty("object").GetString());
    }

    [Fact]
    public async Task ListFollowing_ShowsLocalAndRemote_WithTheirState()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var carol = AddRemote(db, "carol", "remote.example");
        await follows.FollowAsync(Request(), alice, new FollowTarget(bob, null));
        await follows.FollowAsync(Request(), alice, new FollowTarget(null, carol));

        var list = await follows.ListFollowingAsync(alice.Id);

        Assert.Equal(2, list.Count);
        Assert.Contains(list, x => x.Target.Local?.Username == "bob" && x.State == FollowState.Following);
        Assert.Contains(list, x => x.Target.Remote?.Uri == carol.Uri && x.State == FollowState.Pending);
        Assert.Equal([$"{Base}/users/bob"], await follows.ListFollowingActorIdsAsync(Request(), alice.Id, 10));
    }

    // ---- Resolving handles ----

    [Theory]
    [InlineData("bob")]
    [InlineData("@bob")]
    [InlineData("@BOB")]
    [InlineData("@bob@studiofed.example")]
    [InlineData("https://studiofed.example/@bob")]
    [InlineData("https://studiofed.example/users/bob")]
    public async Task Resolve_FindsLocalUsers(string query)
    {
        var (db, follows) = New();
        AddUser(db, "bob");

        var target = await follows.ResolveAsync(query, Request());

        Assert.Equal("bob", target?.Local?.Username);
    }

    [Fact]
    public async Task Resolve_RemoteHandle_GoesThroughWebFinger()
    {
        var remote = new FakeRemoteActors();
        var (db, follows) = New(remote);
        var carol = AddRemote(db, "carol", "remote.example");
        remote.Handles["carol@remote.example"] = carol;

        var target = await follows.ResolveAsync("@carol@remote.example", Request());

        Assert.Same(carol, target?.Remote);
    }

    [Theory]
    [InlineData("")]
    [InlineData("@nobody")]
    [InlineData("@a@b@c")]
    [InlineData("https://studiofed.example/explore")]
    public async Task Resolve_ReturnsNull_ForUnknownOrMalformed(string query)
    {
        var (_, follows) = New();

        Assert.Null(await follows.ResolveAsync(query, Request()));
    }

    // ---- Federation inbox: Accept and Reject reach the follow service ----

    [Fact]
    public async Task InboundAccept_IsPassedToTheFollowService()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var carol = AddRemote(db, "carol", "remote.example");
        await follows.FollowAsync(Request(), alice, new FollowTarget(null, carol));
        var followId = db.RemoteFollows.Single().FollowActivityId;
        var inbox = Inbox(db, follows);

        await inbox.ProcessInboundAsync("alice", JsonSerializer.Serialize(new
        {
            id = "https://remote.example/accepts/1",
            type = "Accept",
            actor = carol.Uri,
            @object = new { id = followId, type = "Follow", actor = $"{Base}/users/alice", @object = carol.Uri }
        }));

        Assert.Equal(RemoteFollowState.Accepted, db.RemoteFollows.Single().State);
        Assert.Empty(db.FollowRequests);
    }

    // ---- Network guard ----

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("93.184.216.34", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("2606:4700::1111", true)]
    public void IsPublic_KeepsFederationOffPrivateNetworks(string address, bool expected)
        => Assert.Equal(expected, FederationNetwork.IsPublic(System.Net.IPAddress.Parse(address)));

    // ---- Actor documents ----

    [Fact]
    public void ParseActor_ReadsAMastodonActor()
    {
        var actor = RemoteActors.Parse(Json("""
        {
          "id": "https://remote.example/users/carol",
          "type": "Person",
          "preferredUsername": "carol",
          "name": "Carol &amp; Co",
          "summary": "<p>Photographer.</p><p>Cats &amp; light</p>",
          "url": "https://remote.example/@carol",
          "inbox": "https://remote.example/users/carol/inbox",
          "followers": "https://remote.example/users/carol/followers",
          "manuallyApprovesFollowers": true,
          "endpoints": { "sharedInbox": "https://remote.example/inbox" },
          "icon": { "type": "Image", "url": "https://files.remote.example/carol.png" },
          "image": { "type": "Image", "url": "https://files.remote.example/carol-header.jpg" },
          "publicKey": { "id": "https://remote.example/users/carol#main-key", "owner": "https://remote.example/users/carol", "publicKeyPem": "PEM" }
        }
        """), new Uri("https://remote.example/users/carol"))!;

        Assert.Equal("carol", actor.Username);
        Assert.Equal("remote.example", actor.Domain);
        Assert.Equal("@carol@remote.example", actor.Handle);
        Assert.Equal("Photographer.\n\nCats & light", actor.Summary);
        Assert.Equal("https://remote.example/@carol", actor.ProfileUrl);
        Assert.Equal("https://remote.example/inbox", actor.SharedInbox);
        Assert.Equal("https://files.remote.example/carol.png", actor.AvatarUrl);
        Assert.Equal("https://files.remote.example/carol-header.jpg", actor.HeaderUrl);
        Assert.Equal("https://remote.example/users/carol#main-key", actor.PublicKeyId);
        Assert.Equal("PEM", actor.PublicKeyPem);
        Assert.True(actor.ManuallyApprovesFollowers);
    }

    [Fact]
    public void ParseActor_KeepsOnlyAWebAddressForTheHeader()
    {
        var actor = RemoteActors.Parse(Json("""
        {"id":"https://remote.example/users/dan","type":"Person","inbox":"https://remote.example/users/dan/inbox","image":"javascript:alert(1)"}
        """), new Uri("https://remote.example/users/dan"))!;

        Assert.Null(actor.HeaderUrl);
    }

    [Fact]
    public void ParseActor_KeepsTheMentionsInItsBio_FromItsLinks()
    {
        // As Mastodon sends a bio: mention links, bare whoever's server they're on, and no Mention tags.
        var actor = RemoteActors.Parse(Json("""
        {"id":"https://remote.example/users/dan","type":"Person","inbox":"https://remote.example/users/dan/inbox",
         "summary":"<p>Partner of <span class=\"h-card\"><a href=\"https://remote.example/@ann\" class=\"u-url mention\">@<span>ann</span></a></span>, friend of <a href=\"https://other.example/@zed\" class=\"u-url mention\">@<span>zed</span></a>. <a href=\"https://remote.example/tags/cats\" class=\"mention hashtag\" rel=\"tag\">#<span>cats</span></a></p>",
         "tag":[{"type":"Emoji","name":":owo:"}]}
        """), new Uri("https://remote.example/users/dan"))!;

        Assert.Equal("Partner of @ann, friend of @zed. #cats", actor.Summary);
        Assert.Equal(
            [("ann", "@ann@remote.example", "https://remote.example/@ann"), ("zed", "@zed@other.example", "https://other.example/@zed")],
            actor.SummaryMentions.Select(x => (x.Written, x.Handle, x.Url)));
    }

    [Fact]
    public void ParseActor_RefusesAnActorFromAnotherHost()
        => Assert.Null(RemoteActors.Parse(Json("""{"id":"https://victim.example/users/bob","type":"Person","inbox":"https://evil.example/inbox"}"""), new Uri("https://evil.example/users/bob")));

    [Fact]
    public void ParseActor_DropsAKeyOwnedBySomeoneElse()
    {
        var actor = RemoteActors.Parse(Json("""
        {"id":"https://remote.example/users/carol","type":"Person","inbox":"https://remote.example/inbox",
         "publicKey":{"id":"https://remote.example/users/dave#main-key","owner":"https://remote.example/users/dave","publicKeyPem":"PEM"}}
        """), new Uri("https://remote.example/users/carol"))!;

        Assert.Null(actor.PublicKeyId);
        Assert.Null(actor.PublicKeyPem);
    }

    [Fact]
    public void ParseActor_RefusesNonActors_AndUnsafeLinks()
    {
        Assert.Null(RemoteActors.Parse(Json("""{"id":"https://remote.example/notes/1","type":"Note","inbox":"https://remote.example/inbox"}"""), new Uri("https://remote.example/notes/1")));

        var actor = RemoteActors.Parse(Json("""
        {"id":"https://remote.example/actor","type":"Application","inbox":"https://remote.example/inbox","icon":"javascript:alert(1)"}
        """), new Uri("https://remote.example/actor"))!;
        Assert.Null(actor.AvatarUrl);
        Assert.Equal("Application", actor.Type);
    }

    [Fact]
    public void WebFingerSelfLink_PicksTheActivityPubLink()
    {
        var link = RemoteActors.SelfLink(Json("""
        {"links":[
          {"rel":"http://webfinger.net/rel/profile-page","type":"text/html","href":"https://remote.example/@carol"},
          {"rel":"self","type":"application/activity+json","href":"https://remote.example/users/carol"}
        ]}
        """));

        Assert.Equal("https://remote.example/users/carol", link);
    }

    [Theory]
    [InlineData("<p>One</p><p>Two</p>", "One\n\nTwo")]
    [InlineData("Line<br>break<br />here", "Line\nbreak\nhere")]
    [InlineData("<a href=\"x\">@bob</a> &lt;3", "@bob <3")]
    [InlineData("", "")]
    public void FromHtml_KeepsPlainText(string html, string expected)
        => Assert.Equal(expected, ActivityPubText.FromHtml(html));

    // ---- Signatures ----

    [Fact]
    public void SignedGet_VerifiesAgainstItsHeaders()
    {
        var (publicPem, privatePem) = Keys();
        var service = new ActivityPubSignatureService();
        var date = DateTimeOffset.UtcNow.ToString("R");
        var header = service.SignGet(privatePem, "/users/carol", "remote.example", date, $"{Base}/actor#main-key");
        var headers = new Dictionary<string, string> { ["host"] = "remote.example", ["date"] = date };

        Assert.True(service.VerifySignedHeaders(publicPem, "GET", "/users/carol", n => headers.GetValueOrDefault(n), header));
        Assert.False(service.VerifySignedHeaders(publicPem, "GET", "/users/dave", n => headers.GetValueOrDefault(n), header));
    }

    [Fact]
    public void VerifySignedHeaders_FollowsTheSignersHeaderOrder()
    {
        var (publicPem, privatePem) = Keys();
        var service = new ActivityPubSignatureService();
        var headers = new Dictionary<string, string>
        {
            ["host"] = "studiofed.example",
            ["date"] = DateTimeOffset.UtcNow.ToString("R"),
            ["digest"] = service.CalculateDigest("{}")
        };
        var signed = $"date: {headers["date"]}\n(request-target): post /users/alice/inbox\ndigest: {headers["digest"]}\nhost: {headers["host"]}";
        var header = Header(privatePem, "date (request-target) digest host", signed);

        Assert.True(service.VerifySignedHeaders(publicPem, "POST", "/users/alice/inbox", n => headers.GetValueOrDefault(n), header));
    }

    [Fact]
    public void VerifySignedHeaders_RequiresTheRequestLine_AndADigestOnPosts()
    {
        var (publicPem, privatePem) = Keys();
        var service = new ActivityPubSignatureService();
        var headers = new Dictionary<string, string> { ["host"] = "studiofed.example", ["date"] = DateTimeOffset.UtcNow.ToString("R") };

        var noTarget = Header(privatePem, "host date", $"host: {headers["host"]}\ndate: {headers["date"]}");
        Assert.False(service.VerifySignedHeaders(publicPem, "GET", "/x", n => headers.GetValueOrDefault(n), noTarget));

        var noDigest = Header(privatePem, "(request-target) host date", $"(request-target): post /x\nhost: {headers["host"]}\ndate: {headers["date"]}");
        Assert.False(service.VerifySignedHeaders(publicPem, "POST", "/x", n => headers.GetValueOrDefault(n), noDigest));
    }

    [Fact]
    public async Task Middleware_SkipsChecks_WhenVerificationIsOff()
    {
        var called = false;
        var middleware = new SignatureVerificationMiddleware(
            _ => { called = true; return Task.CompletedTask; },
            NullLogger<SignatureVerificationMiddleware>.Instance,
            new ActivityPubSignatureService(),
            new NoReplay());
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/users/alice/inbox";

        await middleware.InvokeAsync(context, new FakeRemoteActors(),
            Microsoft.Extensions.Options.Options.Create(new FederationOptions { VerifyInboundSignatures = false }));

        Assert.True(called);
    }

    // ---- Who signed an inbox delivery ----

    [Fact]
    public async Task InboxTrust_SortsSenders()
    {
        var db = TestInbox.NewDb();
        db.RelaySubscriptions.Add(new RelaySubscription { RelayActorId = "https://relay.example/actor", RelayInbox = "https://relay.example/inbox", FollowActivityId = "relay-follow" });
        await db.SaveChangesAsync();
        var trust = TestInbox.Trust(db);
        var activity = Json("""{"type":"Create","actor":"https://remote.example/users/carol"}""");

        Assert.Equal(InboxSender.Mismatch, await trust.ClassifyAsync(new DefaultHttpContext(), activity));
        Assert.Equal(InboxSender.Actor, await trust.ClassifyAsync(Signed("https://remote.example/users/carol"), activity));
        Assert.Equal(InboxSender.Relay, await trust.ClassifyAsync(Signed("https://relay.example/actor"), activity));
        Assert.Equal(InboxSender.Forwarded, await trust.ClassifyAsync(Signed("https://evil.example/users/mallory"), activity));
        Assert.Equal(InboxSender.Unverified, await TestInbox.Trust(db, verify: false).ClassifyAsync(new DefaultHttpContext(), activity));
    }

    [Fact]
    public async Task SharedInbox_DoesntApplyUnconfirmedActivitiesSignedBySomeoneElse()
    {
        var db = TestInbox.NewDb();
        var inbox = new RecordingInbox();
        var controller = SharedInboxController(db, inbox, """{"type":"Follow","actor":"https://remote.example/users/carol","object":"https://studiofed.example/users/alice"}""");
        controller.HttpContext.SignedBy("https://evil.example/users/mallory");

        Assert.IsType<AcceptedResult>(await controller.SharedInbox(CancellationToken.None));
        Assert.Empty(inbox.Calls);
    }

    [Fact]
    public async Task SharedInbox_RoutesAFollowToTheAccountItFollows()
    {
        var db = TestInbox.NewDb();
        AddUser(db, "alice");
        AddUser(db, "bob");
        var inbox = new RecordingInbox();
        var controller = SharedInboxController(db, inbox, """
        {"type":"Follow","actor":"https://remote.example/users/carol","object":"https://studiofed.example/users/alice",
         "to":["https://www.w3.org/ns/activitystreams#Public","https://studiofed.example/users/bob/followers"]}
        """);
        controller.HttpContext.SignedBy("https://remote.example/users/carol");

        Assert.IsType<AcceptedResult>(await controller.SharedInbox(CancellationToken.None));
        Assert.Equal(["alice"], inbox.Calls);
    }

    [Fact]
    public async Task SharedInbox_RoutesAnAcceptByTheFollowInsideIt()
    {
        var db = TestInbox.NewDb();
        AddUser(db, "alice");
        var inbox = new RecordingInbox();
        var controller = SharedInboxController(db, inbox, """
        {"type":"Accept","actor":"https://remote.example/users/carol",
         "object":{"type":"Follow","actor":"https://studiofed.example/users/alice","object":"https://remote.example/users/carol"}}
        """);
        controller.HttpContext.SignedBy("https://remote.example/users/carol");

        await controller.SharedInbox(CancellationToken.None);

        Assert.Equal(["alice"], inbox.Calls);
    }

    [Fact]
    public async Task SharedInbox_TakesNoActionOnWhatARelayForwards()
    {
        var db = TestInbox.NewDb();
        AddUser(db, "alice");
        db.RelaySubscriptions.Add(new RelaySubscription { RelayActorId = "https://relay.example/actor", RelayInbox = "https://relay.example/inbox", FollowActivityId = "relay-follow" });
        await db.SaveChangesAsync();
        var inbox = new RecordingInbox();
        var controller = SharedInboxController(db, inbox, """{"type":"Follow","actor":"https://remote.example/users/carol","object":"https://studiofed.example/users/alice"}""");
        controller.HttpContext.SignedBy("https://relay.example/actor");

        Assert.IsType<AcceptedResult>(await controller.SharedInbox(CancellationToken.None));
        Assert.Empty(inbox.Calls);
    }

    // ---- The instance actor, which signs relay traffic ----

    [Fact]
    public async Task InstanceActor_IsAnApplicationNamedAfterTheDomain_WithItsOwnKey()
    {
        var db = TestInbox.NewDb();
        var admin = AddUser(db, "admin");
        var controller = RelayController(db);

        var actor = JsonSerializer.SerializeToElement(Assert.IsType<JsonResult>(await controller.RelayActor(CancellationToken.None)).Value);

        Assert.Equal("Application", actor.GetProperty("type").GetString());
        Assert.Equal("studiofed.example", actor.GetProperty("preferredUsername").GetString());
        var key = actor.GetProperty("publicKey");
        Assert.Equal($"{Base}/actor#main-key", key.GetProperty("id").GetString());
        Assert.Equal($"{Base}/actor", key.GetProperty("owner").GetString());
        var stored = await new InstanceActor(db).GetKeyAsync();
        Assert.Equal(stored.PublicKeyPem, key.GetProperty("publicKeyPem").GetString());
        Assert.NotEqual(admin.PublicKeyPem, stored.PublicKeyPem);
    }

    [Theory]
    [InlineData("[]", false)]
    [InlineData("""{"type":["Follow"],"actor":"https://remote.example/users/carol","object":7}""", true)]
    [InlineData("""{"type":"Follow","actor":{"id":"https://remote.example/users/carol"},"object":[1],"id":2}""", true)]
    public async Task InstanceInbox_ReadsFieldsOfAnyKind(string body, bool accepted)
    {
        var controller = RelayController(TestInbox.NewDb());
        controller.HttpContext.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(body));
        controller.HttpContext.SignedBy("https://remote.example/users/carol");

        var result = await controller.RelayInbox(CancellationToken.None);

        Assert.Equal(accepted, result is AcceptedResult);
        Assert.Equal(!accepted, result is BadRequestObjectResult);
    }

    [Fact]
    public async Task InstanceInbox_AnswersASuspendedServersActivity_With403_WhoeverSendsIt()
    {
        var db = TestInbox.NewDb();
        db.BlockedDomains.Add(new BlockedDomain { Domain = "remote.example", Severity = DomainBlockSeverity.Suspend });
        await db.SaveChangesAsync();
        var controller = RelayController(db);
        controller.HttpContext.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            $$"""{"id":"https://remote.example/follows/1","type":"Follow","actor":"https://remote.example/actor","object":"{{Base}}/actor"}"""));
        controller.HttpContext.SignedBy("https://third.example/users/frank");

        Assert.Equal(403, Assert.IsType<StatusCodeResult>(await controller.RelayInbox(CancellationToken.None)).StatusCode);
        Assert.Empty(db.FederatedActivities);
    }

    [Fact]
    public async Task InstanceKey_IsMadeOnce()
    {
        var db = TestInbox.NewDb();

        var first = await new InstanceActor(db).GetKeyAsync();
        var second = await new InstanceActor(db).GetKeyAsync();

        Assert.Equal(first.PrivateKeyPem, second.PrivateKeyPem);
        Assert.Single(db.InstanceKeys);
    }

    [Fact]
    public async Task RelayAnswer_IsSignedByTheInstanceActor()
    {
        var db = TestInbox.NewDb();
        AddUser(db, "admin");
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = Base, DefaultAdminUsername = "admin", RelayEnabled = true });
        var relay = new RelayService(options, new RelayParticipationStore(db, options), new PostgresRelaySubscriptionRepository(db), new PostgresActivityRepository(db), new StubRemoteActors());
        await relay.ProcessRelayInboxAsync(Request(), JsonSerializer.Serialize(new
        {
            id = "https://relay.example/follows/1",
            type = "Follow",
            actor = "https://relay.example/actor",
            @object = $"{Base}/actor"
        }));
        var http = new CapturingHttp();

        await Delivery(db, http).DeliverPendingAsync();

        var sent = Assert.Single(http.Requests);
        Assert.Equal("https://relay.example/actor/inbox", sent.Uri.ToString());
        Assert.Contains($"keyId=\"{Base}/actor#main-key\"", sent.Signature);
        var key = await new InstanceActor(db).GetKeyAsync();
        Assert.True(Verifies(key.PublicKeyPem, sent));
        Assert.Equal(InstanceActor.ActivityUsername, db.FederatedActivities.Single().Username);
    }

    [Fact]
    public async Task UserActivities_AreSignedWithTheUsersKey()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        UserKeys.EnsureFor(alice);
        await db.SaveChangesAsync();
        await follows.FollowAsync(Request(), alice, new FollowTarget(null, AddRemote(db, "carol", "remote.example")));
        var http = new CapturingHttp();

        await Delivery(db, http).DeliverPendingAsync();

        var sent = Assert.Single(http.Requests);
        Assert.Contains($"keyId=\"{Base}/users/alice#main-key\"", sent.Signature);
        Assert.True(Verifies(alice.PublicKeyPem!, sent));
    }

    [Fact]
    public async Task SignedFetch_UsesTheInstanceKey_AndCanBeTurnedOff()
    {
        var db = TestInbox.NewDb();
        var http = new CapturingHttp();

        await RemoteActorsWith(db, http, signedFetch: true).GetAsync("https://remote.example/users/carol");
        await RemoteActorsWith(db, http, signedFetch: false).GetAsync("https://remote.example/users/dave");

        Assert.Equal(2, http.Requests.Count);
        Assert.Contains($"keyId=\"{Base}/actor#main-key\"", http.Requests[0].Signature);
        Assert.True(Verifies((await new InstanceActor(db).GetKeyAsync()).PublicKeyPem, http.Requests[0]));
        Assert.Null(http.Requests[1].Signature);
    }

    [Fact]
    public async Task WebFinger_FindsTheInstanceActor_AndNotUnknownAccounts()
    {
        var db = TestInbox.NewDb();
        AddUser(db, "alice");
        var controller = SharedInboxController(db, new RecordingInbox(), "{}");

        var byAcct = JsonSerializer.SerializeToElement(Assert.IsType<JsonResult>(await controller.WebFinger("acct:studiofed.example@studiofed.example")).Value);
        var byUrl = JsonSerializer.SerializeToElement(Assert.IsType<JsonResult>(await controller.WebFinger($"{Base}/actor")).Value);

        Assert.Equal("acct:studiofed.example@studiofed.example", byAcct.GetProperty("subject").GetString());
        Assert.Equal($"{Base}/actor", byAcct.GetProperty("links")[0].GetProperty("href").GetString());
        Assert.Equal(byAcct.GetProperty("subject").GetString(), byUrl.GetProperty("subject").GetString());
        Assert.IsType<NotFoundResult>(await controller.WebFinger("acct:nobody@studiofed.example"));
        Assert.IsType<JsonResult>(await controller.WebFinger("acct:ALICE@studiofed.example"));
    }

    [Fact]
    public async Task RelayInbox_DoesntApplyAnUnconfirmedFollowSignedBySomeoneElse()
    {
        var db = TestInbox.NewDb();
        var controller = RelayController(db);
        controller.HttpContext.Request.Body = Body("""{"type":"Follow","actor":"https://relay.example/actor","object":"https://studiofed.example/actor"}""");
        controller.HttpContext.SignedBy("https://evil.example/actor");

        Assert.IsType<AcceptedResult>(await controller.RelayInbox(CancellationToken.None));
        Assert.Empty(db.FederatedActivities);
    }

    // ---- API ----

    [Fact]
    public async Task Api_FollowYourself_IsABadRequest()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var controller = FollowsController(db, follows, alice);

        Assert.IsType<BadRequestObjectResult>(await controller.Follow(new FollowRequestBody("@alice"), CancellationToken.None));
    }

    [Fact]
    public async Task Api_FollowAndList()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        AddUser(db, "bob", autoApprove: false);
        var controller = FollowsController(db, follows, alice);

        var followed = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await controller.Follow(new FollowRequestBody("bob"), CancellationToken.None)).Value);
        Assert.Equal("pending", followed.GetProperty("state").GetString());
        Assert.Equal("@bob@studiofed.example", followed.GetProperty("handle").GetString());
        Assert.Equal("/@bob", followed.GetProperty("profileUrl").GetString());
        Assert.True(followed.GetProperty("manuallyApprovesFollowers").GetBoolean());

        var list = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await controller.List(CancellationToken.None)).Value);
        Assert.Equal("bob", Assert.Single(list.EnumerateArray()).GetProperty("username").GetString());
    }

    [Fact]
    public async Task Api_SignedOut_IsUnauthorized()
    {
        var (db, follows) = New();
        var controller = FollowsController(db, follows, viewer: null);

        Assert.IsType<UnauthorizedResult>(await controller.List(CancellationToken.None));
        Assert.IsType<UnauthorizedResult>(await controller.Follow(new FollowRequestBody("bob"), CancellationToken.None));
    }

    // ---- Who sees what ----

    [Theory]
    [InlineData(PostVisibility.Public, PostAudience.Anyone, true)]
    [InlineData(PostVisibility.Unlisted, PostAudience.Anyone, true)]
    [InlineData(PostVisibility.FollowersOnly, PostAudience.Anyone, false)]
    [InlineData(PostVisibility.FollowersOnly, PostAudience.Follower, true)]
    [InlineData(PostVisibility.Private, PostAudience.Follower, false)]
    [InlineData(PostVisibility.Private, PostAudience.Owner, true)]
    public void CanOpen_FollowsTheVisibilityRules(PostVisibility visibility, PostAudience audience, bool expected)
        => Assert.Equal(expected, visibility.CanOpen(audience));

    [Fact]
    public async Task Audience_IsFollower_OnlyOnceTheFollowIsApproved()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob", autoApprove: false);

        Assert.Equal(PostAudience.Owner, await follows.AudienceAsync(bob.Id, bob.Id));
        Assert.Equal(PostAudience.Anyone, await follows.AudienceAsync(bob.Id, null));
        await follows.FollowAsync(Request(), alice, new FollowTarget(bob, null));
        Assert.Equal(PostAudience.Anyone, await follows.AudienceAsync(bob.Id, alice.Id));

        var row = db.FollowRequests.Single();
        row.Approved = true;
        await db.SaveChangesAsync();
        Assert.Equal(PostAudience.Follower, await follows.AudienceAsync(bob.Id, alice.Id));
    }

    [Fact]
    public async Task Profile_ListsFollowersOnlyPosts_ToApprovedFollowers()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        AddPosts(db, bob);
        await follows.FollowAsync(Request(), alice, new FollowTarget(bob, null));
        var repo = new PostgresImageRepository(db);

        var visitor = await repo.ListForUserAsync("bob", 50, PostAudience.Anyone);
        var follower = await repo.ListForUserAsync("bob", 50, await follows.AudienceAsync(bob.Id, alice.Id));

        Assert.Equal([PostVisibility.Public], visitor.Select(x => x.Visibility));
        Assert.Equal([PostVisibility.Public, PostVisibility.FollowersOnly], follower.Select(x => x.Visibility).Order());
    }

    [Fact]
    public async Task Feed_ShowsYourPosts_AndThoseOfPeopleYouFollow()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var carol = AddUser(db, "carol");
        var dave = AddUser(db, "dave", autoApprove: false);
        AddPosts(db, alice);
        AddPosts(db, bob);
        AddPosts(db, carol);
        AddPosts(db, dave);
        await follows.FollowAsync(Request(), alice, new FollowTarget(bob, null));
        await follows.FollowAsync(Request(), alice, new FollowTarget(dave, null)); // still pending

        var feed = await Feed(db, alice);

        var seen = feed.Select(x => (x.GetProperty("username").GetString(), x.GetProperty("visibility").GetString())).ToList();
        Assert.Equal(4, seen.Count(x => x.Item1 == "alice"));
        Assert.Equal(["FollowersOnly", "Public", "Unlisted"], seen.Where(x => x.Item1 == "bob").Select(x => x.Item2!).Order());
        Assert.DoesNotContain(seen, x => x.Item1 is "carol" or "dave");
    }

    [Fact]
    public async Task Feed_PagesWithBefore()
    {
        var (db, _) = New();
        var alice = AddUser(db, "alice");
        AddPosts(db, alice);

        var first = await Feed(db, alice, limit: 2);
        var cursor = DateTimeOffset.Parse(first[^1].GetProperty("createdUtc").GetString()!);
        var second = await Feed(db, alice, limit: 2, before: cursor);

        Assert.Equal(2, first.Count);
        Assert.Equal(2, second.Count);
        Assert.Empty(first.Select(x => x.GetProperty("id").GetString()).Intersect(second.Select(x => x.GetProperty("id").GetString())));
    }

    [Fact]
    public async Task Feed_SignedOut_IsUnauthorized()
    {
        var controller = new ApiFeedController(TestInbox.NewDb(), new ViewerAuth(null), new FakeLikes(), new NoBoosts()) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

        Assert.IsType<UnauthorizedResult>(await controller.Get());
    }

    [Fact]
    public async Task UserProfile_ShowsFollowingCount_AndTheViewersFollowState()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob", autoApprove: false);
        var carol = AddRemote(db, "carol", "remote.example");
        await follows.FollowAsync(Request(), alice, new FollowTarget(bob, null));
        await follows.FollowAsync(Request(), bob, new FollowTarget(null, carol));
        await follows.ApplyResponseAsync(bob.Id, carol.Uri, null, accepted: true);

        var asAlice = await UserProfile(db, follows, "bob", alice);
        var asBob = await UserProfile(db, follows, "bob", bob);
        var signedOut = await UserProfile(db, follows, "bob", null);

        Assert.Equal("pending", asAlice.GetProperty("viewerFollowState").GetString());
        Assert.Equal(1, asAlice.GetProperty("following").GetInt32());
        Assert.Equal(JsonValueKind.Null, asBob.GetProperty("viewerFollowState").ValueKind);
        Assert.Equal(JsonValueKind.Null, signedOut.GetProperty("viewerFollowState").ValueKind);
    }

    [Fact]
    public async Task FollowerLists_IncludeTheLocalFollower()
    {
        var (db, follows) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob", autoApprove: false);
        var carol = AddUser(db, "carol");
        await follows.FollowAsync(Request(), alice, new FollowTarget(bob, null));
        await follows.FollowAsync(Request(), alice, new FollowTarget(carol, null));
        var repo = new PostgresFollowRequestRepository(db);

        Assert.Equal("alice", Assert.Single(await repo.ListPendingForUserAsync(bob.Id, 10)).FollowerUser?.Username);
        Assert.Equal("alice", Assert.Single(await repo.ListApprovedForUserAsync(carol.Id, 10)).FollowerUser?.Username);
    }

    [Fact]
    public async Task NewAccounts_GetSigningKeys()
    {
        var db = TestInbox.NewDb();

        var user = await new PostgresUserRepository(db).CreateAsync(new LocalUser { Username = "erin" });

        Assert.StartsWith("-----BEGIN PUBLIC KEY-----", user.PublicKeyPem);
        Assert.StartsWith("-----BEGIN PRIVATE KEY-----", user.PrivateKeyPem);
        var service = new ActivityPubSignatureService();
        var date = DateTimeOffset.UtcNow.ToString("R");
        var header = service.SignGet(user.PrivateKeyPem!, "/x", "remote.example", date, "k");
        var headers = new Dictionary<string, string> { ["host"] = "remote.example", ["date"] = date };
        Assert.True(service.VerifySignedHeaders(user.PublicKeyPem!, "GET", "/x", n => headers.GetValueOrDefault(n), header));
    }

    [Fact]
    public void EnsureKeys_LeavesExistingKeysAlone()
    {
        var user = new LocalUser { Username = "erin", PublicKeyPem = "PUB", PrivateKeyPem = "PRIV" };

        Assert.False(UserKeys.EnsureFor(user));
        Assert.Equal(("PUB", "PRIV"), (user.PublicKeyPem, user.PrivateKeyPem));
    }

    // ---- Helpers ----

    private static (AppDbContext Db, Follows Follows) New(IRemoteActors? remoteActors = null)
    {
        var db = TestInbox.NewDb();
        var options = FederationOptions();
        return (db, new Follows(db, remoteActors ?? new FakeRemoteActors(), new ActivityPubService(options), new PostgresActivityRepository(db), new PublicUrls(options)));
    }

    private static Microsoft.Extensions.Options.IOptions<FederationOptions> FederationOptions()
        => Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = Base, DefaultAdminUsername = "admin" });

    private static HttpRequest Request()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("studiofed.example");
        return context.Request;
    }

    private static DefaultHttpContext Signed(string actor)
    {
        var context = new DefaultHttpContext();
        context.SignedBy(actor);
        return context;
    }

    private static LocalUser AddUser(AppDbContext db, string username, bool autoApprove = true)
    {
        var user = new LocalUser { Username = username, Email = $"{username}@example.com", AutoApproveFollows = autoApprove };
        db.LocalUsers.Add(user);
        db.SaveChanges();
        return user;
    }

    private static RemoteActor AddRemote(AppDbContext db, string username, string domain)
    {
        var actor = new RemoteActor
        {
            Uri = $"https://{domain}/users/{username}",
            Username = username,
            Domain = domain,
            DisplayName = username,
            Inbox = $"https://{domain}/users/{username}/inbox"
        };
        db.RemoteActors.Add(actor);
        db.SaveChanges();
        return actor;
    }

    private static void AddPosts(AppDbContext db, LocalUser owner)
    {
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        var i = 0;
        foreach (var visibility in Enum.GetValues<PostVisibility>())
        {
            db.ImagePosts.Add(new ImagePost { OwnerId = owner.Id, Visibility = visibility, CreatedUtc = start.AddMinutes(i++), Media = [new PostMedia { ObjectKey = $"{owner.Username}-{visibility}" }] });
        }

        db.SaveChanges();
    }

    private static async Task<List<JsonElement>> Feed(AppDbContext db, LocalUser viewer, int limit = 30, DateTimeOffset? before = null)
    {
        var controller = new ApiFeedController(db, new ViewerAuth(viewer), TestLikes.For(db), TestBoosts.For(db)) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        var result = Assert.IsType<OkObjectResult>(await controller.Get(limit, before, CancellationToken.None));
        return JsonSerializer.SerializeToElement(result.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web)).EnumerateArray().ToList();
    }

    private static async Task<JsonElement> UserProfile(AppDbContext db, IFollows follows, string username, LocalUser? viewer)
    {
        var controller = new ApiUsersController(new PostgresPublicProfiles(db), new ViewerAuth(viewer), new PostgresUserRepository(db), follows, new PublicUrls(FederationOptions()))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var result = Assert.IsType<OkObjectResult>(await controller.Get(username, CancellationToken.None));
        return JsonSerializer.SerializeToElement(result.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    private static FederationInboxService Inbox(AppDbContext db, IFollows follows)
    {
        var options = FederationOptions();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        accessor.HttpContext.Request.Scheme = "https";
        accessor.HttpContext.Request.Host = new HostString("studiofed.example");
        return new FederationInboxService(
            new PostgresUserRepository(db),
            new PostgresFollowRequestRepository(db),
            new PostgresBlockedDomainRepository(db),
            new PostgresBlockedUserRepository(db),
            new PostgresModerationRepository(db),
            new NoEmail(),
            new PostgresActivityRepository(db),
            new ActivityPubService(options),
            accessor,
            new PublicUrls(options),
            follows,
            new StubRemoteActors());
    }

    private static FederationController SharedInboxController(AppDbContext db, IFederationInboxService inbox, string body)
    {
        var options = FederationOptions();
        var controller = new FederationController(
            new ActivityPubService(options),
            new PostgresActivityRepository(db),
            new PostgresUserRepository(db),
            new PostgresFollowRequestRepository(db),
            inbox,
            new PostgresImageRepository(db),
            TestLikes.For(db),
            new PostgresAnnounceActivityRepository(db),
            new NoFollows(),
            TestInbox.Trust(db),
            options)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("studiofed.example");
        controller.HttpContext.Request.Body = Body(body);
        return controller;
    }

    private static RelayController RelayController(AppDbContext db)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = Base, DefaultAdminUsername = "admin", RelayEnabled = true });
        var relay = new RelayService(options, new RelayParticipationStore(db, options), new PostgresRelaySubscriptionRepository(db), new PostgresActivityRepository(db), new StubRemoteActors());
        var controller = new RelayController(relay, new PublicUrls(options), new InstanceActor(db), TestInbox.Trust(db))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("studiofed.example");
        return controller;
    }

    private static ApiFollowsController FollowsController(AppDbContext db, IFollows follows, LocalUser? viewer)
    {
        var controller = new ApiFollowsController(new ViewerAuth(viewer), new PostgresUserRepository(db), follows, new PublicUrls(FederationOptions()))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("studiofed.example");
        return controller;
    }

    private static FederationDeliveryService Delivery(AppDbContext db, CapturingHttp http)
    {
        var options = FederationOptions();
        return new FederationDeliveryService(
            new PostgresActivityRepository(db),
            new PostgresUserRepository(db),
            new PostgresFollowRequestRepository(db),
            new ActivityPubService(options),
            new ActivityPubSignatureService(),
            new PostgresDeliveryRepository(db),
            http,
            new PublicUrls(options),
            NullLogger<FederationDeliveryService>.Instance,
            new InstanceActor(db));
    }

    private static RemoteActors RemoteActorsWith(AppDbContext db, CapturingHttp http, bool signedFetch)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = Base, SignedFetch = signedFetch });
        return new RemoteActors(db, http, new InstanceActor(db), new ActivityPubSignatureService(), new HttpContextAccessor(), new PublicUrls(options), options, NullLogger<RemoteActors>.Instance);
    }

    // Checks a captured request's signature over the headers it lists.
    private static bool Verifies(string publicKeyPem, CapturedRequest request)
        => new ActivityPubSignatureService().VerifySignedHeaders(
            publicKeyPem,
            request.Method,
            request.Uri.PathAndQuery,
            name => name == "host" ? request.Uri.Authority : request.Headers.GetValueOrDefault(name),
            request.Signature!);

    private static MemoryStream Body(string json) => new(System.Text.Encoding.UTF8.GetBytes(json));

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static (string PublicPem, string PrivatePem) Keys()
    {
        using var rsa = RSA.Create(2048);
        return (rsa.ExportSubjectPublicKeyInfoPem(), rsa.ExportPkcs8PrivateKeyPem());
    }

    private static string Header(string privatePem, string headers, string signingString)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privatePem);
        var signature = Convert.ToBase64String(rsa.SignData(System.Text.Encoding.UTF8.GetBytes(signingString), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        return $"keyId=\"https://remote.example/users/carol#main-key\",algorithm=\"rsa-sha256\",headers=\"{headers}\",signature=\"{signature}\"";
    }

    private sealed class FakeRemoteActors : IRemoteActors
    {
        public Dictionary<string, RemoteActor> Handles { get; } = [];

        public Task<RemoteActor?> ResolveHandleAsync(string username, string domain, CancellationToken cancellationToken = default)
            => Task.FromResult(Handles.GetValueOrDefault($"{username}@{domain}"));

        public Task<RemoteActor?> GetAsync(string actorUri, bool refresh = false, CancellationToken cancellationToken = default)
            => Task.FromResult(Handles.Values.FirstOrDefault(x => x.Uri == actorUri));

        public Task<RemoteActor?> GetByKeyIdAsync(string keyId, bool refresh = false, CancellationToken cancellationToken = default)
            => Task.FromResult<RemoteActor?>(null);

        public Task<JsonDocument?> FetchObjectAsync(string uri, CancellationToken cancellationToken = default)
            => Task.FromResult<JsonDocument?>(null);
    }

    private sealed class NoEmail : IEmailNotificationService
    {
        public Task QueueEmailConfirmationAsync(string email, string username, string confirmLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueEmailChangeAsync(string newEmail, string username, string confirmLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueEmailChangeNoticeAsync(string currentEmail, string username, string newEmail, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueSignUpForReviewAsync(SignUp signUp, bool answered, string reviewLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueSignUpApprovedAsync(string email, string username, string signInLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueSignUpRejectedAsync(string email, string username, string? message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueSignUpQuestionAsync(string email, string username, string message, string replyLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> QueuePolicyChangeAsync(string email, string username, string title, DateOnly? effectiveDate, string? changelog, string pageLink, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task QueuePasswordResetAsync(LocalUser user, string resetToken, DateTimeOffset expiresUtc, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueRemoteModerationReportAsync(ModerationReport report, string remoteActorId, string? remoteTargetId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoReplay : IReplayProtectionService
    {
        public Task<bool> TryRegisterAsync(string key, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class RecordingInbox : IFederationInboxService
    {
        public List<string> Calls { get; } = [];

        public Task ProcessInboundAsync(string username, string payloadJson, CancellationToken cancellationToken = default)
        {
            Calls.Add(username);
            return Task.CompletedTask;
        }
    }

    private sealed class ViewerAuth(LocalUser? viewer) : IAuthService
    {
        public Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default)
            => Task.FromResult(viewer is null ? null : new AuthUser(viewer.Id, viewer.Username, viewer.Email, UserRole.User, null));

        public Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
