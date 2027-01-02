using System.Globalization;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Net;
using System.Text;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Studiofed.Web.Tests;

/// <summary>What the federation HTTP clients accept from other servers, and how deliveries are judged.</summary>
public sealed class FederationHttpTests
{
    private const string Carol = "https://remote.example/users/carol";
    private const string ActivityJson = "application/activity+json";
    private const string Profile = "application/ld+json; profile=\"https://www.w3.org/ns/activitystreams\"";

    // ---- Reading actors ----

    [Theory]
    [InlineData(ActivityJson, true)]
    [InlineData("application/activity+json; charset=utf-8", true)]
    [InlineData(Profile, true)]
    [InlineData("application/ld+json; profile=\"https://www.w3.org/ns/activitystreams https://other.example/ns\"", true)]
    [InlineData("application/ld+json", false)]
    [InlineData("application/json", false)]
    [InlineData("text/plain", false)]
    public async Task Actor_IsReadFromActivityPubTypes(string contentType, bool read)
    {
        var db = TestInbox.NewDb();
        var web = new Web().Page(Carol, Actor(Carol, "KEY"), contentType);

        var actor = await Actors(db, web).GetAsync(Carol);

        Assert.Equal(read, actor is not null);
        Assert.Equal(read ? 1 : 0, db.RemoteActors.Count());
    }

    [Fact]
    public async Task Actor_IsReadFromItsOwnId()
    {
        const string other = "https://remote.example/files/1";
        var db = TestInbox.NewDb();
        var web = new Web()
            .Page(Carol, Actor(Carol, "KEY"), ActivityJson)
            .Page(other, Actor(Carol, "OTHER", $"{other}#main-key"), ActivityJson);
        var actors = Actors(db, web);
        await actors.GetAsync(Carol);

        Assert.Null(await actors.GetByKeyIdAsync($"{other}#main-key"));

        var stored = Assert.Single(db.RemoteActors);
        Assert.Equal("KEY", stored.PublicKeyPem);
        Assert.Equal($"{Carol}#main-key", stored.PublicKeyId);
    }

    [Fact]
    public async Task Actor_WhoseIdDoesntAnswerWithIt_IsntStored()
    {
        const string other = "https://remote.example/files/1";
        var db = TestInbox.NewDb();
        var web = new Web().Page(other, Actor(Carol, "OTHER"), ActivityJson);

        Assert.Null(await Actors(db, web).GetAsync(other));
        Assert.Empty(db.RemoteActors);
    }

    [Fact]
    public async Task Actor_IsFoundThroughAKeyWithAnAddressOfItsOwn()
    {
        // As GoToSocial has it: the key's address answers with a short form of the actor.
        const string keyId = Carol + "/main-key";
        var db = TestInbox.NewDb();
        var web = new Web()
            .Page(keyId, $$"""{"id":"{{Carol}}","type":"Person","preferredUsername":"carol"}""", ActivityJson)
            .Page(Carol, Actor(Carol, "KEY", keyId), ActivityJson);

        var actor = await Actors(db, web).GetByKeyIdAsync(keyId);

        Assert.Equal(Carol, actor?.Uri);
        Assert.Equal("KEY", actor?.PublicKeyPem);
    }

    private const string OldCarol = "https://remote.example/@carol";
    private const string WebFinger = "https://remote.example/.well-known/webfinger?resource=acct%3Acarol%40remote.example";
    private const string DaveFollow = "https://studiofed.example/users/dave#follows/1";

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Actor_WithANewId_KeepsEverything(bool bothStored, bool seenUnderTheNewId)
    {
        var db = TestInbox.NewDb();
        await CheckNewIdAsync(db, bothStored, seenUnderTheNewId);
    }

    private static async Task CheckNewIdAsync(AppDbContext db, bool bothStored, bool seenUnderTheNewId)
    {
        var stale = DateTimeOffset.UtcNow.AddDays(-2);
        LocalUser User(string name) => new() { Username = name, Email = $"{name}@studiofed.example" };
        var (alice, bob, gone) = (User("alice"), User("bob"), User("gone"));
        gone.SuspendedUtc = stale;
        var dave = User("dave");
        bob.AlsoKnownAs = [OldCarol, "https://other.example/bob"];
        bob.MovedToUri = OldCarol;
        var old = new RemoteActor { Uri = OldCarol, Username = "carol", Domain = "remote.example", Inbox = "https://remote.example/old", PublicKeyId = $"{Carol}#main-key", PublicKeyPem = "OLD", FetchedUtc = stale, OutboxFetchedUtc = stale };
        var current = new RemoteActor { Uri = Carol, Username = "carol", Domain = "remote.example", Inbox = $"{Carol}/inbox", FetchedUtc = stale };
        var mention = new PostMention("@carol", "@carol@remote.example", OldCarol, OldCarol, "https://remote.example/old");
        var other = mention with { Uri = "https://other.example/dan", Inbox = "https://other.example/dan/inbox" };
        var one = new ImagePost { Owner = alice, OwnerId = alice.Id, Mentions = [mention, other] };
        var two = new ImagePost { Owner = alice, OwnerId = alice.Id };
        var theirs = new RemotePost { RemoteActorId = old.Id, Uri = "https://remote.example/notes/1", Mentions = [mention] };
        bob.SummaryMentions = [mention];
        db.AddRange(alice, bob, gone, dave, old, one, two, theirs);
        db.Add(new RemoteFollow { LocalUserId = dave.Id, RemoteActorId = old.Id, FollowActivityId = DaveFollow });
        db.Add(new FederatedActivity { ActivityId = DaveFollow, Username = "dave", Type = "Follow", PayloadJson = "{}", Direction = ActivityDirection.Outbound, DestinationInbox = old.Inbox, DeliveryStatus = "dead_letter:x", DeliveryAttempts = 5 });
        db.Add(new FederatedActivity { ActivityId = "waiting", Username = "alice", Type = "Create", PayloadJson = """{"actor":"http://localhost:5000/users/alice"}""", Direction = ActivityDirection.Outbound, DestinationInbox = old.Inbox, DeliveryStatus = "failed:503" });
        db.Add(new FederatedActivity { ActivityId = "sent", Username = "alice", Type = "Create", PayloadJson = "{}", Direction = ActivityDirection.Outbound, DestinationInbox = old.Inbox, DeliveryStatus = "delivered" });
        db.AddRange(
            new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = old.Id, State = RemoteFollowState.Accepted, FollowActivityId = "follow-a" },
            new RemoteFollow { LocalUserId = gone.Id, RemoteActorId = old.Id, State = RemoteFollowState.Accepted, FollowActivityId = "follow-g" },
            new FollowRequest { LocalUserId = alice.Id, RemoteActorId = OldCarol, RemoteInbox = old.Inbox, ActivityId = "in-a", Approved = true },
            new FollowRequest { LocalUserId = gone.Id, RemoteActorId = OldCarol, RemoteInbox = old.Inbox, ActivityId = "in-g", Approved = true },
            new LikeActivity { PostId = one.Id, RemoteActorId = OldCarol, ActivityId = "like-1" },
            new LikeActivity { PostId = two.Id, RemoteActorId = OldCarol, ActivityId = "like-2" },
            new AnnounceActivity { PostId = one.Id, RemoteActorId = OldCarol, ActivityId = "share-1" },
            new RemoteBoost { RemotePostId = theirs.Id, BoosterId = old.Id, ActivityId = "boost-1" },
            new Comment { PostId = one.Id, RemoteActorId = OldCarol, Uri = "https://remote.example/notes/2", Content = "Hi" },
            new Comment { PostId = one.Id, LocalUserId = alice.Id, Uri = "https://studiofed.example/c/1", Content = "Hi", Mentions = [mention] },
            new BlockedUser { RemoteActorId = OldCarol, Reason = "spam" },
            new ModerationReport { ReporterUsername = "alice", TargetActorId = OldCarol, Reason = "spam" },
            new RelaySubscription { RelayActorId = OldCarol, RelayInbox = old.Inbox, FollowActivityId = "relay-follow" });
        if (bothStored)
        {
            db.AddRange(
                current,
                new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = current.Id, State = RemoteFollowState.Pending, FollowActivityId = "follow-b" },
                new FollowRequest { LocalUserId = alice.Id, RemoteActorId = Carol, RemoteInbox = current.Inbox, ActivityId = "in-b" },
                new LikeActivity { PostId = one.Id, RemoteActorId = Carol, ActivityId = "like-3" },
                new AnnounceActivity { PostId = one.Id, RemoteActorId = Carol, ActivityId = "share-3" },
                new RemoteBoost { RemotePostId = theirs.Id, BoosterId = current.Id, ActivityId = "boost-3" },
                new BlockedUser { RemoteActorId = Carol },
                new RelaySubscription { RelayActorId = Carol, RelayInbox = current.Inbox, Approved = false });
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var editing = db.LocalUsers.Single(x => x.Username == "alice");
        var tracked = db.LocalUsers.Single(x => x.Username == "bob");
        var actor = Actor(Carol, "KEY");
        var web = new Web().Page(OldCarol, actor, ActivityJson).Page(Carol, actor, ActivityJson);

        // An approval can only be sent on if the settings say what this server's address is.
        var configured = seenUnderTheNewId;
        var found = await Actors(db, web, Local(), configured ? "https://studiofed.example" : null).GetAsync(seenUnderTheNewId ? Carol : OldCarol);

        // The row is still the same one, as apps know the account by its key.
        Assert.Equal((Carol, old.Id), (found?.Uri, found?.Id));
        Assert.Equal([Carol, "https://other.example/bob"], tracked.AlsoKnownAs);
        // What the caller was working on is still its own to save.
        editing.DisplayName = "Alice";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal("Alice", db.LocalUsers.Single(x => x.Username == "alice").DisplayName);
        var row = Assert.Single(db.RemoteActors);
        Assert.Equal((old.Id, Carol, "KEY", $"{Carol}/inbox"), (row.Id, row.Uri, row.PublicKeyPem, row.Inbox));
        // Read again, for the new ids of its posts.
        Assert.Null(row.OutboxFetchedUtc);
        Assert.NotNull(row.IdChangedUtc);
        Assert.Equal(row.Id, Assert.Single(db.RemotePosts).RemoteActorId);
        Assert.Equal(row.Id, db.RemoteFollows.Single(x => x.FollowActivityId == DaveFollow).RemoteActorId);
        var asked = db.FederatedActivities.Single(x => x.ActivityId == DaveFollow);
        Assert.Equal(($"{Carol}/inbox", "pending", 0), (asked.DestinationInbox, asked.DeliveryStatus, asked.DeliveryAttempts));
        Assert.Contains(Carol, asked.PayloadJson);
        Assert.Contains("\"https://studiofed.example/users/dave\"", asked.PayloadJson);
        Assert.Equal($"{Carol}/inbox", db.FederatedActivities.Single(x => x.ActivityId == "waiting").DestinationInbox);
        Assert.Equal("https://remote.example/old", db.FederatedActivities.Single(x => x.ActivityId == "sent").DestinationInbox);
        var accepts = db.FederatedActivities.Where(x => x.Type == "Accept").ToList();
        Assert.Equal(bothStored && configured ? 1 : 0, accepts.Count);
        Assert.All(accepts, x => Assert.Contains("in-b", x.PayloadJson));
        Assert.All(accepts, x => Assert.Contains("\"https://studiofed.example/users/alice\"", x.PayloadJson));
        var follows = db.RemoteFollows.IgnoreQueryFilters().Where(x => x.LocalUserId != dave.Id).ToList();
        Assert.Equal(2, follows.Count);
        Assert.All(follows, x => Assert.Equal((row.Id, RemoteFollowState.Accepted), (x.RemoteActorId, x.State)));
        var requests = db.FollowRequests.IgnoreQueryFilters().ToList();
        Assert.Equal(2, requests.Count);
        Assert.All(requests, x => Assert.Equal((Carol, $"{Carol}/inbox"), (x.RemoteActorId, x.RemoteInbox)));
        Assert.True(requests.Single(x => x.LocalUserId == gone.Id).Approved);
        Assert.Equal(configured || !bothStored, requests.Single(x => x.LocalUserId == alice.Id).Approved);
        Assert.Equal([Carol, Carol], db.LikeActivities.Select(x => x.RemoteActorId));
        Assert.Equal(Carol, Assert.Single(db.AnnounceActivities).RemoteActorId);
        Assert.Equal(row.Id, Assert.Single(db.RemoteBoosts).BoosterId);
        Assert.Equal(Carol, db.Comments.Single(x => x.LocalUserId == null).RemoteActorId);
        Assert.Equal(Carol, Assert.Single(db.BlockedUsers).RemoteActorId);
        Assert.Equal(Carol, Assert.Single(db.ModerationReports).TargetActorId);
        var relay = Assert.Single(db.RelaySubscriptions);
        Assert.Equal((Carol, true, "relay-follow"), (relay.RelayActorId, relay.Approved, relay.FollowActivityId));
        var moved = db.LocalUsers.Single(x => x.Username == "bob");
        Assert.Equal(Carol, moved.MovedToUri);
        Assert.Equal([Carol, "https://other.example/bob"], moved.AlsoKnownAs);
        var expected = mention with { Uri = Carol, Url = Carol, Inbox = $"{Carol}/inbox" };
        Assert.Equal([expected, other], db.ImagePosts.Single(x => x.Id == one.Id).Mentions);
        Assert.Equal([expected], db.RemotePosts.Single().Mentions);
        Assert.Equal([expected], moved.SummaryMentions);
        Assert.Equal([expected], db.Comments.Single(x => x.LocalUserId != null).Mentions);
    }

    [Theory]
    [InlineData(HttpStatusCode.Gone)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Actor_SharingAHandle_IsKept_WhateverItsAddressAnswers(HttpStatusCode status)
    {
        var db = TestInbox.NewDb();
        db.RemoteActors.Add(new RemoteActor { Uri = OldCarol, Username = "carol", Domain = "remote.example", Inbox = "https://remote.example/old", FetchedUtc = DateTimeOffset.UtcNow.AddDays(-2) });
        await db.SaveChangesAsync();
        var web = new Web().Page(Carol, Actor(Carol, "KEY"), ActivityJson).Answer(OldCarol, status);
        var actors = Actors(db, web);

        Assert.Equal(Carol, (await actors.GetAsync(Carol))?.Uri);
        Assert.Equal(2, db.RemoteActors.Count());

        // Its address isn't asked again at every refresh.
        await actors.GetAsync(Carol, refresh: true);
        Assert.Single(web.Requested, OldCarol);
    }

    private static string Finger(string subject, params string[] ids)
        => System.Text.Json.JsonSerializer.Serialize(new { subject, links = ids.Select(x => new { rel = "self", type = "application/activity+json", href = x }) });

    private static RemoteActor OldRow(string type = "Person")
        => new() { Uri = OldCarol, Type = type, Username = "carol", Domain = "remote.example", Inbox = $"{OldCarol}/inbox", FetchedUtc = DateTimeOffset.UtcNow.AddDays(-2) };

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Actor_WithANewId_IsTheSame_WhenItsServerGivesThatForTheHandle(HttpStatusCode oldAddress)
    {
        var db = TestInbox.NewDb();
        var (old, alice) = (OldRow(), new LocalUser { Username = "alice" });
        db.AddRange(old, alice, new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = old.Id, State = RemoteFollowState.Accepted, FollowActivityId = DaveFollow });
        await db.SaveChangesAsync();
        // Its handles can be on another domain than its ids.
        var web = new Web().Page(Carol, Actor(Carol, "KEY"), ActivityJson).Answer(OldCarol, oldAddress).Page(WebFinger, Finger("acct:Carol@example.org", Carol), "application/jrd+json");
        var actors = Actors(db, web);

        var found = await actors.GetAsync(Carol);

        Assert.Equal((old.Id, Carol), (found!.Id, found.Uri));
        db.ChangeTracker.Clear();
        var row = Assert.Single(db.RemoteActors);
        Assert.Null(row.OutboxFetchedUtc);
        // Still followed, and its server is asked again, as it may not have kept its followers.
        Assert.Equal((old.Id, RemoteFollowState.Accepted), (db.RemoteFollows.Single().RemoteActorId, db.RemoteFollows.Single().State));
        var asked = Assert.Single(db.FederatedActivities);
        Assert.Equal(("Follow", $"{Carol}/inbox"), (asked.Type, asked.DestinationInbox));
        Assert.Contains(DaveFollow, asked.PayloadJson);

        // The first post under the new id is kept.
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions());
        await new RemotePosts(db, actors, options, NullLogger<RemotePosts>.Instance).HandleAsync(System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            type = "Create",
            actor = Carol,
            @object = new
            {
                id = "https://remote.example/notes/9",
                type = "Note",
                attributedTo = Carol,
                to = new[] { "https://www.w3.org/ns/activitystreams#Public" },
                attachment = new[] { new { type = "Document", mediaType = "image/jpeg", url = "https://remote.example/a.jpg" } }
            }
        }), forwardedByRelay: false);
        Assert.Equal(old.Id, Assert.Single(db.RemotePosts).RemoteActorId);
    }

    [Theory]
    [InlineData("OLD", true, false, false)]
    [InlineData("OLD", false, false, true)]
    // The same key shows that it's the same person. An alias doesn't, as the new one gives it.
    [InlineData("KEY", true, false, true)]
    [InlineData("OLD", true, true, false)]
    // The follows of a limited server, or account, are approved by hand by everyone.
    [InlineData("OLD", false, false, false, "server")]
    [InlineData("OLD", false, false, false, "account")]
    [InlineData("KEY", false, false, true, "server")]
    public async Task AnApprovedFollower_WithANewId_IsApprovedAgain_UnlessItsCertainlyThem(string oldKey, bool byHand, bool alias, bool stays, string? limited = null)
    {
        var db = TestInbox.NewDb();
        if (limited == "server")
        {
            db.BlockedDomains.Add(new BlockedDomain { Domain = "remote.example", Severity = DomainBlockSeverity.Silence });
        }
        else if (limited == "account")
        {
            db.BlockedUsers.Add(new BlockedUser { RemoteActorId = OldCarol, ShadowSilence = true });
        }

        var old = OldRow();
        old.PublicKeyPem = oldKey;
        var alice = new LocalUser { Username = "alice", AutoApproveFollows = !byHand };
        db.AddRange(old, alice,
            new FollowRequest { LocalUserId = alice.Id, RemoteActorId = OldCarol, RemoteInbox = old.Inbox, ActivityId = "in", Approved = true },
            new FederatedActivity { ActivityId = "waiting", Username = "alice", Type = "Create", PayloadJson = "{}", Direction = ActivityDirection.Outbound, DestinationInbox = old.Inbox });
        await db.SaveChangesAsync();
        var actor = alias ? Actor(Carol, "KEY").Replace("\"type\":\"Person\"", $"\"type\":\"Person\",\"alsoKnownAs\":[\"{OldCarol}\"]") : Actor(Carol, "KEY");
        var web = new Web().Page(Carol, actor, ActivityJson).Answer(OldCarol, HttpStatusCode.Gone).Page(WebFinger, Finger("acct:carol@remote.example", Carol), "application/jrd+json");

        await Actors(db, web).GetAsync(OldCarol);

        db.ChangeTracker.Clear();
        var follow = Assert.Single(db.FollowRequests);
        Assert.Equal((Carol, stays, false), (follow.RemoteActorId, follow.Approved, follow.Rejected));
        // Nor is what was on its way to them sent to who may be someone else.
        Assert.Equal(stays ? $"{Carol}/inbox" : $"{OldCarol}/inbox", db.FederatedActivities.Single(x => x.ActivityId == "waiting").DestinationInbox);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ABlockAndALimit_OfOneAccountsTwoIds_BecomeABlock(bool oldLimited, bool newLimited)
    {
        var db = TestInbox.NewDb();
        db.AddRange(OldRow(),
            new BlockedUser { RemoteActorId = OldCarol, Reason = oldLimited ? "limit" : "block", ShadowSilence = oldLimited },
            new BlockedUser { RemoteActorId = Carol, Reason = newLimited ? "limit" : "block", ShadowSilence = newLimited });
        await db.SaveChangesAsync();

        await RemoteActorIds.MoveAsync(db, OldCarol, new RemoteActor { Uri = Carol, Username = "carol", Inbox = $"{Carol}/inbox" }, new ActivityPubService(InteractionKit.Options()), null, []);

        db.ChangeTracker.Clear();
        var block = Assert.Single(db.BlockedUsers);
        Assert.Equal((Carol, "block", false), (block.RemoteActorId, block.Reason, block.ShadowSilence));
    }

    [Fact]
    public async Task AServerThatGoesBackAndForthBetweenIds_DoesntHaveItsOutboxReadEachTime()
    {
        var db = TestInbox.NewDb();
        db.Add(OldRow());
        await db.SaveChangesAsync();
        var service = new ActivityPubService(InteractionKit.Options());
        RemoteActor As(string uri) => new() { Uri = uri, Username = "carol", Inbox = $"{uri}/inbox" };

        await RemoteActorIds.MoveAsync(db, OldCarol, As(Carol), service, null, []);
        db.ChangeTracker.Clear();
        var row = await db.RemoteActors.SingleAsync();
        Assert.Null(row.OutboxFetchedUtc);
        row.OutboxFetchedUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        await RemoteActorIds.MoveAsync(db, Carol, As(OldCarol), service, null, []);

        db.ChangeTracker.Clear();
        row = await db.RemoteActors.SingleAsync();
        Assert.Equal(OldCarol, row.Uri);
        Assert.NotNull(row.OutboxFetchedUtc);
    }

    public static TheoryData<string, string> OtherAnswers => new()
    {
        { "Person", Finger("acct:carol@remote.example", OldCarol) },
        { "Person", Finger("acct:someone@remote.example", Carol) },
        // As Lemmy answers for a user and a community of the same name.
        { "Person", Finger("acct:carol@remote.example", Carol, OldCarol) },
        { "Group", Finger("acct:carol@remote.example", Carol) },
        { "Person", """{"subject":"acct:carol@remote.example","links":["x",{"rel":"self"},null]}""" }
    };

    [Theory]
    [MemberData(nameof(OtherAnswers))]
    public async Task Actor_SharingAHandle_IsKept_WhenItsServerDoesntSayTheyreTheSame(string type, string answer)
    {
        var db = TestInbox.NewDb();
        db.Add(OldRow(type));
        await db.SaveChangesAsync();
        var web = new Web().Page(Carol, Actor(Carol, "KEY"), ActivityJson).Page(WebFinger, answer, "application/jrd+json");

        await Actors(db, web).GetAsync(Carol);

        db.ChangeTracker.Clear();
        Assert.Equal(2, db.RemoteActors.Count());
    }

    [Fact]
    public async Task Actor_WhoseIdIsGone_MovesToTheOneItsServerGivesNow()
    {
        var db = TestInbox.NewDb();
        var old = OldRow();
        db.Add(old);
        await db.SaveChangesAsync();
        var web = new Web().Page(Carol, Actor(Carol, "KEY"), ActivityJson).Answer(OldCarol, HttpStatusCode.Gone).Page(WebFinger, Finger("acct:carol@remote.example", Carol), "application/jrd+json");

        var found = await Actors(db, web).GetAsync(OldCarol);

        Assert.Equal((old.Id, Carol), (found!.Id, found.Uri));
        Assert.Single(db.RemoteActors);
    }

    [Fact]
    public async Task Actor_WhoseIdIsGone_IsntMovedToOneWhoseNameDiffersInCase()
    {
        var db = TestInbox.NewDb();
        var old = OldRow();
        old.Username = "Carol";
        db.Add(old);
        await db.SaveChangesAsync();
        var web = new Web().Page(Carol, Actor(Carol, "KEY"), ActivityJson).Answer(OldCarol, HttpStatusCode.Gone)
            .Page(WebFinger.Replace("carol", "Carol"), Finger("acct:Carol@remote.example", Carol), "application/jrd+json");

        Assert.Null(await Actors(db, web).GetAsync(OldCarol));

        Assert.Contains(Carol, web.Requested);
        Assert.Empty(db.RemoteActors);
    }

    [Fact]
    public async Task Actor_WhoseIdIsGone_IsntMovedToAnAddressThatCantBeTrusted()
    {
        const string plain = "http://remote.example/users/carol";
        var db = TestInbox.NewDb();
        db.Add(OldRow());
        await db.SaveChangesAsync();
        var web = new Web().Page(plain, Actor(plain, "KEY"), ActivityJson).Answer(OldCarol, HttpStatusCode.Gone).Page(WebFinger, Finger("acct:carol@remote.example", plain), "application/jrd+json");

        await Actors(db, web).GetAsync(OldCarol);

        Assert.DoesNotContain(plain, web.Requested);
        Assert.DoesNotContain(db.RemoteActors, x => x.Uri == plain);
    }

    [Theory]
    [InlineData("robert", false)]
    // Both have the name, and their server says which is the one in use.
    [InlineData("carol", true)]
    public async Task Actor_WhoseOldNameSomeoneElseHasNow_IsKept(string nameNow, bool same)
    {
        var db = TestInbox.NewDb();
        var old = OldRow();
        db.Add(old);
        await db.SaveChangesAsync();
        var web = new Web().Page(Carol, Actor(Carol, "KEY"), ActivityJson)
            .Page(OldCarol, Actor(OldCarol, "OLD").Replace("\"preferredUsername\":\"carol\"", $"\"preferredUsername\":\"{nameNow}\""), ActivityJson)
            .Page(WebFinger, Finger("acct:carol@remote.example", Carol), "application/jrd+json");

        await Actors(db, web).GetAsync(Carol);

        db.ChangeTracker.Clear();
        Assert.Equal(same ? [Carol] : new[] { Carol, OldCarol }.Order(), db.RemoteActors.Select(x => x.Uri).ToList().Order());
        Assert.Equal(same ? Carol : OldCarol, db.RemoteActors.Single(x => x.Id == old.Id).Uri);
    }

    [Fact]
    public async Task Actor_WhoseNameDiffersInCase_IsKept_UnlessItsAddressSaysTheyreTheSame()
    {
        var db = TestInbox.NewDb();
        var old = OldRow();
        old.Username = "Carol";
        db.Add(old);
        await db.SaveChangesAsync();
        var web = new Web().Page(Carol, Actor(Carol, "KEY"), ActivityJson).Page(OldCarol, Actor(OldCarol, "OLD"), ActivityJson)
            .Page(WebFinger, Finger("acct:carol@remote.example", Carol), "application/jrd+json");

        await Actors(db, web).GetAsync(Carol);

        Assert.Equal(2, db.RemoteActors.Count());
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.Gone, true)]
    // It can't say yet, and another row has the handle: that may be what this one is now.
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task Actor_WhoseIdIsGone_IsRemoved_OnceItsServerHasNoOtherForIt(HttpStatusCode webFinger, bool removed)
    {
        var db = TestInbox.NewDb();
        db.AddRange(OldRow(), new RemoteActor { Uri = Carol, Username = "carol", Domain = "remote.example", Inbox = $"{Carol}/inbox" });
        await db.SaveChangesAsync();
        var web = new Web().Answer(OldCarol, HttpStatusCode.Gone).Answer(WebFinger, webFinger);

        var found = await Actors(db, web).GetAsync(OldCarol);

        Assert.Equal(removed, found is null);
        Assert.Equal(removed ? 1 : 2, db.RemoteActors.Count());
    }

    [Fact]
    public async Task Actor_SharingAHandle_IsLeftAlone_WhenItsAddressAnswersForItself()
    {
        var db = TestInbox.NewDb();
        db.RemoteActors.Add(new RemoteActor { Uri = OldCarol, Username = "carol", Domain = "remote.example", Inbox = "https://remote.example/old", PublicKeyPem = "OLD" });
        await db.SaveChangesAsync();
        var web = new Web().Page(Carol, Actor(Carol, "KEY"), ActivityJson).Page(OldCarol, Actor(OldCarol, "OLD"), ActivityJson);

        await Actors(db, web).GetAsync(Carol);

        Assert.Contains(OldCarol, web.Requested);
        Assert.Equal(["KEY", "OLD"], db.RemoteActors.Select(x => x.PublicKeyPem).OrderBy(x => x));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Actor_WithANewId_IsntOneThatMovedAway(bool backAndForth)
    {
        var db = TestInbox.NewDb();
        db.AddRange(
            new RemoteActor { Uri = OldCarol, Username = "carol", Inbox = $"{OldCarol}/inbox", MovedToUri = Carol, MoveHandledUtc = DateTimeOffset.UtcNow },
            new RemoteActor { Uri = Carol, Inbox = $"{Carol}/inbox", MovedToUri = OldCarol, MoveHandledUtc = backAndForth ? DateTimeOffset.UtcNow : null },
            new RemoteActor { Uri = "https://other.example/carol", MovedToUri = OldCarol });
        await db.SaveChangesAsync();
        var actor = Actor(Carol, "KEY");

        await Actors(db, new Web().Page(OldCarol, actor, ActivityJson).Page(Carol, actor, ActivityJson)).GetAsync(OldCarol, refresh: true);

        db.ChangeTracker.Clear();
        var row = db.RemoteActors.Single(x => x.Uri == Carol);
        Assert.Null(row.MovedToUri);
        Assert.Null(row.MoveHandledUtc);
        Assert.Equal(Carol, db.RemoteActors.Single(x => x.Uri != Carol).MovedToUri);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deliveries_GoToTheNewInboxes(bool sharedByOthers)
    {
        const string shared = "https://remote.example/shared";
        var db = TestInbox.NewDb();
        var dave = new LocalUser { Username = "dave" };
        var old = new RemoteActor { Uri = OldCarol, Username = "carol", Inbox = $"{OldCarol}/inbox", SharedInbox = shared };
        FederatedActivity Queued(string id, string inbox) => new() { ActivityId = id, Username = "dave", Type = "Create", PayloadJson = "{}", Direction = ActivityDirection.Outbound, DestinationInbox = inbox };
        var claimed = Queued(DaveFollow, old.Inbox);
        claimed.ClaimedUntilUtc = DateTimeOffset.UtcNow.AddMinutes(5);
        db.AddRange(dave, old, claimed, Queued("shared", shared), new RemoteFollow { LocalUserId = dave.Id, RemoteActorId = old.Id, FollowActivityId = DaveFollow });
        if (sharedByOthers)
        {
            db.Add(new RemoteActor { Uri = "https://remote.example/@erin", Inbox = "https://remote.example/@erin/inbox", SharedInbox = shared });
        }

        await db.SaveChangesAsync();
        var actor = Actor(Carol, "KEY");
        await Actors(db, new Web().Page(OldCarol, actor, ActivityJson).Page(Carol, actor, ActivityJson), Local()).GetAsync(OldCarol, refresh: true);

        db.ChangeTracker.Clear();
        Assert.Equal(sharedByOthers ? shared : $"{Carol}/inbox", db.FederatedActivities.Single(x => x.ActivityId == "shared").DestinationInbox);
        // The one being sent just now is left to finish, and the new id is asked with another.
        Assert.Equal("{}", db.FederatedActivities.Single(x => x.ActivityId == DaveFollow).PayloadJson);
        var again = db.FederatedActivities.Single(x => x.Type == "Follow");
        Assert.Equal($"{Carol}/inbox", again.DestinationInbox);
        Assert.Contains(DaveFollow, again.PayloadJson);
        Assert.Contains("\"https://studiofed.example/users/dave\"", again.PayloadJson);
    }

    [Fact]
    public async Task WhatIsSavedDuringAMove_GoesToTheNewIdToo()
    {
        var db = TestInbox.NewDb();
        var options = InteractionKit.Options();
        var alice = new LocalUser { Username = "alice" };
        var mention = new PostMention("@carol", "@carol@remote.example", OldCarol, OldCarol, $"{OldCarol}/inbox");
        var post = new ImagePost { Owner = alice, OwnerId = alice.Id, Mentions = [mention] };
        db.AddRange(alice, post, new RemoteActor { Uri = Carol, Inbox = $"{Carol}/inbox" },
            new LikeActivity { PostId = post.Id, RemoteActorId = OldCarol, ActivityId = "1" },
            new LikeActivity { PostId = post.Id, RemoteActorId = Carol, ActivityId = "2" },
            new FederatedActivity { ActivityId = "3", Username = "alice", Type = "Create", PayloadJson = "{}", Direction = ActivityDirection.Outbound, DestinationInbox = $"{OldCarol}/inbox" });
        await db.SaveChangesAsync();

        await RemoteActorIds.MoveLateAsync(db, OldCarol, Carol, new($"{OldCarol}/inbox", null), new ActivityPubService(options), null);

        db.ChangeTracker.Clear();
        Assert.Equal(Carol, Assert.Single(db.LikeActivities).RemoteActorId);
        Assert.Equal($"{Carol}/inbox", Assert.Single(Assert.Single(db.ImagePosts).Mentions).Inbox);
        Assert.Equal($"{Carol}/inbox", Assert.Single(db.FederatedActivities).DestinationInbox);
    }

    [Fact]
    public async Task WhatIsSavedAfterAMove_GoesToTheNewId_UntilAnHourLater()
    {
        var db = TestInbox.NewDb();
        var post = new ImagePost();
        db.AddRange(new LocalUser { Id = post.OwnerId, Username = "alice" }, post, OldRow());
        await db.SaveChangesAsync();
        var actor = Actor(Carol, "KEY");
        await Actors(db, new Web().Page(OldCarol, actor, ActivityJson).Page(Carol, actor, ActivityJson)).GetAsync(OldCarol, refresh: true);
        var moved = Assert.Single(db.ReplacedActorIds).ReplacedUtc;

        await Late("1");
        Assert.Equal(0, await Repeat(db, moved.AddMinutes(4)));
        Assert.Equal(OldCarol, db.LikeActivities.Single().RemoteActorId);
        Assert.Equal(1, await Repeat(db, moved.AddMinutes(5)));
        Assert.Equal(Carol, db.LikeActivities.Single().RemoteActorId);
        Assert.Equal($"{Carol}/inbox", db.FederatedActivities.Single().DestinationInbox);

        db.LikeActivities.RemoveRange(db.LikeActivities);
        db.FederatedActivities.RemoveRange(db.FederatedActivities);
        await Late("2");
        Assert.Equal(0, await Repeat(db, moved.AddMinutes(59)));
        Assert.Equal(1, await Repeat(db, moved.AddMinutes(60)));
        Assert.Equal(Carol, db.LikeActivities.Single().RemoteActorId);
        Assert.Empty(db.ReplacedActorIds);

        async Task Late(string id)
        {
            db.AddRange(new LikeActivity { PostId = post.Id, RemoteActorId = OldCarol, ActivityId = id },
                new FederatedActivity { ActivityId = id, Username = "alice", Type = "Create", PayloadJson = "{}", Direction = ActivityDirection.Outbound, DestinationInbox = $"{OldCarol}/inbox" });
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task WhatIsSavedForSomeoneNewUnderAnOldId_IsLeftAlone()
    {
        var db = TestInbox.NewDb();
        var post = new ImagePost();
        db.AddRange(new LocalUser { Id = post.OwnerId, Username = "alice" }, post, new RemoteActor { Uri = Carol, Inbox = $"{Carol}/inbox" }, new RemoteActor { Uri = OldCarol, Inbox = $"{OldCarol}/inbox" },
            new ReplacedActorId { OldUri = OldCarol, NewUri = Carol, OldInbox = $"{OldCarol}/inbox" }, new LikeActivity { PostId = post.Id, RemoteActorId = OldCarol, ActivityId = "1" });
        await db.SaveChangesAsync();

        await Repeat(db, DateTimeOffset.UtcNow);

        Assert.Equal(OldCarol, db.LikeActivities.Single().RemoteActorId);
        Assert.Empty(db.ReplacedActorIds);
    }

    [Fact]
    public async Task AnActorMovedAgain_IsLookedForUnderEachOldId_ButNotTheOneItHasNow()
    {
        const string third = "https://remote.example/3/carol";
        var db = TestInbox.NewDb();
        db.Add(OldRow());
        await db.SaveChangesAsync();
        foreach (var (from, to) in new[] { (OldCarol, Carol), (Carol, third) })
        {
            await Move(from, to);
        }

        Assert.Equal([(OldCarol, third), (Carol, third)], db.ReplacedActorIds.AsEnumerable().Select(x => (x.OldUri, x.NewUri)).OrderByDescending(x => x.OldUri == OldCarol));

        await Move(third, OldCarol);
        Assert.Equal([(third, OldCarol), (Carol, OldCarol)], db.ReplacedActorIds.AsEnumerable().Select(x => (x.OldUri, x.NewUri)).OrderByDescending(x => x.OldUri == third));

        async Task Move(string from, string to)
        {
            await RemoteActorIds.MoveAsync(db, from, new RemoteActor { Uri = to, Username = "carol", Domain = "remote.example", Inbox = $"{to}/inbox" }, new ActivityPubService(InteractionKit.Options()), null, []);
            db.ChangeTracker.Clear();
        }
    }

    private static async Task<int> Repeat(AppDbContext db, DateTimeOffset now)
    {
        var options = InteractionKit.Options();
        var count = await new ReplacedActorIds(db, options, new PublicUrls(options), NullLogger<ReplacedActorIds>.Instance).RepeatDueAsync(now);
        db.ChangeTracker.Clear();
        return count;
    }

    [Fact]
    public async Task WhatIsSavedDuringAMove_GoesToTheNewId_WhenTheRequestIsGivenUp()
    {
        using var request = new CancellationTokenSource();
        var post = new ImagePost();
        var after = new SaveHook();
        var db = Hooked(after);
        db.AddRange(new LocalUser { Id = post.OwnerId, Username = "alice" }, post, new RemoteActor { Uri = OldCarol, Username = "carol", Inbox = $"{OldCarol}/inbox" });
        await db.SaveChangesAsync();
        after.Saved = context =>
        {
            if (!context.ChangeTracker.Entries<RemoteActor>().Any(x => x.Entity.Uri == Carol))
            {
                return;
            }

            after.Saved = null;
            using var other = RemoteActorIds.NewContext((AppDbContext)context);
            other.LikeActivities.Add(new LikeActivity { PostId = post.Id, RemoteActorId = OldCarol, ActivityId = "1" });
            other.SaveChanges();
            request.Cancel();
        };
        var actor = Actor(Carol, "KEY");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Actors(db, new Web().Page(OldCarol, actor, ActivityJson).Page(Carol, actor, ActivityJson))
            .GetAsync(OldCarol, refresh: true, request.Token));

        db.ChangeTracker.Clear();
        Assert.Equal(Carol, Assert.Single(db.RemoteActors).Uri);
        Assert.Equal(Carol, Assert.Single(db.LikeActivities).RemoteActorId);
    }

    [Fact]
    public async Task Actor_StoredByAnotherRequestMeanwhile_IsThatOne_AndTheCallersChangesAreKept()
    {
        var before = new SaveHook();
        var db = Hooked(before);
        var stored = new RemoteActor { Uri = Carol, Username = "carol", Domain = "remote.example", Inbox = $"{Carol}/inbox" };
        before.Saving = context =>
        {
            if (!context.ChangeTracker.Entries<RemoteActor>().Any(x => x.State == EntityState.Added))
            {
                return;
            }

            before.Saving = null;
            using var other = RemoteActorIds.NewContext((AppDbContext)context);
            other.RemoteActors.Add(stored);
            other.SaveChanges();
            throw new DbUpdateException("refused", new PostgresException("refused", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation));
        };
        db.LocalUsers.Add(new LocalUser { Username = "alice" });

        var actor = await Actors(db, new Web().Page(Carol, Actor(Carol, "KEY"), ActivityJson)).GetAsync(Carol);

        Assert.Equal(stored.Id, actor!.Id);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(stored.Id, Assert.Single(db.RemoteActors).Id);
        Assert.Equal("alice", Assert.Single(db.LocalUsers).Username);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Actor_WhoseRowIsMergedWhileItsFetched_IsTheOneThatStays(bool newInbox)
    {
        var before = new SaveHook();
        var db = Hooked(before);
        var (row, kept) = (new RemoteActor { Uri = Carol, Username = "carol", Domain = "remote.example", Inbox = newInbox ? "https://remote.example/old" : $"{Carol}/inbox" }, OldRow());
        db.RemoteActors.Add(row);
        await db.SaveChangesAsync();
        before.Saving = context =>
        {
            before.Saving = null;
            using var other = RemoteActorIds.NewContext((AppDbContext)context);
            other.RemoteActors.Remove(other.RemoteActors.Single());
            other.SaveChanges();
            kept.Uri = Carol;
            other.RemoteActors.Add(kept);
            other.SaveChanges();
        };
        var actors = Actors(db, new Web().Page(Carol, Actor(Carol, "KEY"), ActivityJson));

        // With a new inbox it's all in one transaction, which only Postgres has.
        if (newInbox)
        {
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => actors.GetAsync(Carol, refresh: true));
            Assert.Empty(db.ChangeTracker.Entries<RemoteActor>());
            return;
        }

        Assert.Equal(kept.Id, (await actors.GetAsync(Carol, refresh: true))!.Id);
        db.ChangeTracker.Clear();
        Assert.Equal(kept.Id, Assert.Single(db.RemoteActors).Id);
    }

    [Fact]
    public async Task APost_WhoseAuthorTurnsOutToHaveANewIdAsItsSaved_IsntStoredTwice()
    {
        var published = DateTimeOffset.Parse("2026-12-01T10:00:00Z", CultureInfo.InvariantCulture);
        var before = new SaveHook();
        var db = Hooked(before);
        var (alice, row, kept) = (new LocalUser { Username = "alice" }, new RemoteActor { Uri = Carol, Username = "carol", Domain = "remote.example", Inbox = $"{Carol}/inbox" }, OldRow());
        db.AddRange(alice, row, new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = row.Id, State = RemoteFollowState.Accepted, FollowActivityId = DaveFollow });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var stored = new RemotePost
        {
            RemoteActorId = kept.Id,
            Uri = "https://remote.example/notes/1",
            PublishedUtc = published,
            ReceivedUtc = published,
            Media = [new RemotePostMedia { Url = "https://remote.example/a.jpg" }]
        };
        before.Saving = context =>
        {
            if (!context.ChangeTracker.Entries<RemotePost>().Any(x => x.State == EntityState.Added))
            {
                return;
            }

            // The author's two rows become one, as RemoteActorIds.MoveAsync does it.
            before.Saving = null;
            using var other = RemoteActorIds.NewContext((AppDbContext)context);
            other.RemoteActors.Remove(other.RemoteActors.Single());
            other.SaveChanges();
            (kept.Uri, kept.IdChangedUtc) = (Carol, DateTimeOffset.UtcNow);
            other.AddRange(kept, stored);
            other.SaveChanges();
            throw new DbUpdateException("The author isn't there");
        };

        await new RemotePosts(db, Actors(db, new Web().Page(Carol, Actor(Carol, "KEY"), ActivityJson)), InteractionKit.Options(), NullLogger<RemotePosts>.Instance)
            .HandleAsync(System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                type = "Create",
                actor = Carol,
                @object = new
                {
                    id = "https://remote.example/notes/new-1",
                    type = "Note",
                    attributedTo = Carol,
                    published,
                    to = new[] { "https://www.w3.org/ns/activitystreams#Public" },
                    attachment = new[] { new { type = "Document", mediaType = "image/jpeg", url = "https://remote.example/a.jpg" } }
                }
            }), forwardedByRelay: false);

        db.ChangeTracker.Clear();
        var post = Assert.Single(db.RemotePosts);
        Assert.Equal((stored.Id, "https://remote.example/notes/new-1"), (post.Id, post.Uri));
    }

    [Fact]
    public async Task Follow_OfAnActorWhoseRowIsReplaced_IsOfTheOneKept()
    {
        var db = TestInbox.NewDb();
        var (alice, target, kept) = (new LocalUser { Username = "alice" }, new RemoteActor { Uri = Carol }, new RemoteActor { Uri = Carol, Inbox = $"{Carol}/inbox" });
        db.AddRange(alice, target);
        await db.SaveChangesAsync();
        using (var other = RemoteActorIds.NewContext(db))
        {
            other.RemoteActors.Remove(other.RemoteActors.Single());
            await other.SaveChangesAsync();
            other.RemoteActors.Add(kept);
            await other.SaveChangesAsync();
        }

        var options = InteractionKit.Options();
        var follows = new Follows(db, Actors(db, new Web()), new ActivityPubService(options), new PostgresActivityRepository(db), new PublicUrls(options));

        Assert.Equal(FollowState.Pending, await follows.FollowAsync(new DefaultHttpContext().Request, alice, new FollowTarget(null, target)));

        db.ChangeTracker.Clear();
        Assert.Equal(kept.Id, Assert.Single(db.RemoteFollows).RemoteActorId);
        Assert.Equal($"{Carol}/inbox", Assert.Single(db.FederatedActivities).DestinationInbox);
    }

    [Fact]
    public async Task Move_ToTheSameActorsNewId_KeepsItsFollowers()
    {
        var db = TestInbox.NewDb();
        var alice = new LocalUser { Username = "alice" };
        var old = new RemoteActor { Uri = OldCarol, Username = "carol", Domain = "remote.example", Inbox = $"{OldCarol}/inbox" };
        db.AddRange(alice, old, new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = old.Id, State = RemoteFollowState.Accepted, FollowActivityId = "f" });
        await db.SaveChangesAsync();
        var actor = Actor(Carol, "KEY").Replace("\"type\":\"Person\"", $"\"type\":\"Person\",\"alsoKnownAs\":[\"{OldCarol}\"]");
        var actors = Actors(db, new Web().Page(OldCarol, actor, ActivityJson).Page(Carol, actor, ActivityJson));
        var options = InteractionKit.Options();
        var urls = new PublicUrls(options);
        var follows = new Follows(db, actors, new ActivityPubService(options), new PostgresActivityRepository(db), urls);
        // Relays are only told of moves from here.
        var moves = new AccountMoves(db, follows, actors, null!, urls, new LocalClusterLock(), Microsoft.Extensions.Options.Options.Create(new AccountOptions()), NullLogger<AccountMoves>.Instance);

        await moves.HandleAsync(new DefaultHttpContext().Request, System.Text.Json.JsonSerializer.SerializeToElement(
            new { id = $"{OldCarol}#moves/1", type = "Move", actor = OldCarol, @object = OldCarol, target = Carol }));

        db.ChangeTracker.Clear();
        Assert.Equal(old.Id, Assert.Single(db.RemoteFollows).RemoteActorId);
        var row = Assert.Single(db.RemoteActors);
        Assert.Equal((Carol, null), (row.Uri, row.MovedToUri));
        Assert.Empty(db.FederatedActivities);
    }

    [Fact]
    public async Task WhatTheCallerHolds_OfARowThatWasMerged_IsKept()
    {
        var db = TestInbox.NewDb();
        var old = new RemoteActor { Uri = OldCarol, Username = "carol", Domain = "remote.example", Inbox = $"{OldCarol}/inbox" };
        var current = new RemoteActor { Uri = Carol, Username = "carol", Domain = "remote.example", Inbox = $"{Carol}/inbox" };
        var alice = new LocalUser { Username = "alice" };
        var post = new RemotePost { RemoteActorId = current.Id, Uri = "https://remote.example/notes/1" };
        db.AddRange(alice, old, current, post,
            new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = current.Id, State = RemoteFollowState.Accepted, FollowActivityId = "f" },
            new RemoteBoost { RemotePostId = post.Id, BoosterId = current.Id, ActivityId = "b" });
        await db.SaveChangesAsync();
        var actor = Actor(Carol, "KEY");

        // The context still has them all, with a change to one.
        post.Content = "Edited";
        await Actors(db, new Web().Page(OldCarol, actor, ActivityJson).Page(Carol, actor, ActivityJson)).GetAsync(OldCarol, refresh: true);
        Assert.Equal(old.Id, post.RemoteActorId);
        await db.SaveChangesAsync();

        db.ChangeTracker.Clear();
        var stored = Assert.Single(db.RemotePosts);
        Assert.Equal((old.Id, "Edited"), (stored.RemoteActorId, stored.Content));
        Assert.Equal(old.Id, Assert.Single(db.RemoteFollows).RemoteActorId);
        Assert.Equal(old.Id, Assert.Single(db.RemoteBoosts).BoosterId);
    }

    [Fact]
    public async Task OldIds_AreLookedForAgainSoon_WhenTheirServerCouldntSay()
    {
        var db = TestInbox.NewDb();
        db.RemoteActors.Add(new RemoteActor { Uri = OldCarol, Username = "carol", Domain = "remote.example", Inbox = $"{OldCarol}/inbox", PublicKeyId = $"{Carol}#main-key", PublicKeyPem = "KEY", FetchedUtc = DateTimeOffset.UtcNow.AddHours(-1) });
        await db.SaveChangesAsync();
        var actor = Actor(Carol, "KEY");
        await Actors(db, new Web().Page(Carol, actor, ActivityJson).Answer(OldCarol, HttpStatusCode.ServiceUnavailable)).GetAsync(Carol);
        var row = db.RemoteActors.Single(x => x.Uri == Carol);
        Assert.InRange(row.OldIdsDueUtc!.Value, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));
        row.OldIdsDueUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();

        // The actor itself was fetched just now, so only its old id is asked for.
        var web = new Web().Page(OldCarol, actor, ActivityJson).Page(Carol, actor, ActivityJson);
        var found = await Actors(db, web).GetByKeyIdAsync($"{Carol}#main-key");

        Assert.Equal([WebFinger, OldCarol], web.Requested);
        db.ChangeTracker.Clear();
        row = Assert.Single(db.RemoteActors);
        Assert.Equal((row.Id, Carol), (found!.Id, row.Uri));
        Assert.True(row.OldIdsDueUtc > DateTimeOffset.UtcNow.AddHours(1));
    }

    [Fact]
    public async Task OldIds_AreAllAskedInTurn()
    {
        var db = TestInbox.NewDb();
        var actor = Actor(Carol, "KEY");
        var web = new Web().Page(OldCarol, actor, ActivityJson).Page(Carol, actor, ActivityJson);
        db.Add(Row(OldCarol, 1));
        AddRows(db, web, 20, HttpStatusCode.ServiceUnavailable);
        await db.SaveChangesAsync();
        await Actors(db, web).GetAsync(Carol);
        Assert.DoesNotContain(OldCarol, web.Requested);
        db.RemoteActors.Single(x => x.Uri == Carol).OldIdsDueUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();

        await Actors(db, web).GetAsync(Carol);

        Assert.Contains(OldCarol, web.Requested);
        db.ChangeTracker.Clear();
        Assert.DoesNotContain(db.RemoteActors, x => x.Uri == OldCarol);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    [InlineData(HttpStatusCode.NotFound, true)]
    public async Task OldIds_AreDoneWith_OnceEachHasAnswered(HttpStatusCode last, bool done)
    {
        var db = TestInbox.NewDb();
        var web = new Web().Page(Carol, Actor(Carol, "KEY"), ActivityJson).Answer(OldCarol, last);
        db.Add(Row(OldCarol, 1));
        AddRows(db, web, 6, HttpStatusCode.NotFound);
        await db.SaveChangesAsync();

        var found = await Actors(db, web).GetAsync(Carol);

        Assert.Equal(done, found!.OldIdsDueUtc > DateTimeOffset.UtcNow.AddHours(1));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task OldIds_AnsweredByAnotherServer_AreDoneWith_UnlessItsBusy(HttpStatusCode status, bool done)
    {
        var db = TestInbox.NewDb();
        var actor = Actor(Carol, "KEY");
        db.Add(Row(OldCarol, 1));
        await db.SaveChangesAsync();
        var web = new Web().Page(Carol, actor, ActivityJson).Page(OldCarol, actor, ActivityJson, "https://www.remote.example/@carol", status);

        var found = await Actors(db, web).GetAsync(Carol);

        Assert.Equal(done, found!.OldIdsDueUtc > DateTimeOffset.UtcNow.AddHours(2));
        Assert.Equal(2, db.RemoteActors.Count());
    }

    private static RemoteActor Row(string uri, int daysAgo)
        => new() { Uri = uri, Username = "carol", Domain = "remote.example", Inbox = $"{uri}/inbox", FetchedUtc = DateTimeOffset.UtcNow.AddDays(-daysAgo) };

    private static void AddRows(AppDbContext db, Web web, int count, HttpStatusCode answer)
    {
        for (var i = 1; i <= count; i++)
        {
            db.Add(Row($"https://remote.example/carol/{i}", 10));
            web.Answer($"https://remote.example/carol/{i}", answer);
        }
    }

    [Theory]
    [InlineData("http://remote.example/@carol")]
    [InlineData("http://remote.example/users/carol")]
    public async Task OldIds_AreAskedOverHttps(string plain)
    {
        // As an import from Pixelfed can have stored them.
        var db = TestInbox.NewDb();
        var old = Row(plain, 1);
        db.Add(old);
        await db.SaveChangesAsync();
        var actor = Actor(Carol, "KEY");
        var web = new Web().Page(plain, actor, ActivityJson).Page(OldCarol, actor, ActivityJson).Page(Carol, actor, ActivityJson);

        var found = await Actors(db, web).GetAsync(Carol);

        Assert.All(web.Requested, x => Assert.StartsWith("https://", x));
        Assert.Equal((old.Id, Carol), (found!.Id, Assert.Single(db.RemoteActors).Uri));
    }

    [Fact]
    public async Task Key_IsTheOneOfAnActorOnItsServer()
    {
        const string keyId = $"{Carol}#main-key";
        var db = TestInbox.NewDb();
        db.AddRange(
            new RemoteActor { Uri = Carol, Domain = "remote.example", PublicKeyId = keyId, PublicKeyPem = "KEY", FetchedUtc = DateTimeOffset.UtcNow.AddHours(-1) },
            new RemoteActor { Uri = "https://other.example/dan", Domain = "other.example", PublicKeyId = keyId, PublicKeyPem = "OTHER" });
        await db.SaveChangesAsync();

        Assert.Equal("KEY", (await Actors(db, new Web()).GetByKeyIdAsync(keyId))?.PublicKeyPem);
    }

    [Theory]
    [InlineData("https://remote.example/shared", null, true)]
    [InlineData("https://elsewhere.example/inbox", null, false)]
    [InlineData("https://remote.example/shared", "settings", false)]
    [InlineData("https://remote.example/shared", "subscription", false)]
    public async Task Deliveries_AreOnlyMovedFromInboxesOfTheActors(string inbox, string? relay, bool moved)
    {
        var db = TestInbox.NewDb();
        db.AddRange(
            new RemoteActor { Uri = OldCarol, Username = "carol", Inbox = $"{OldCarol}/inbox", SharedInbox = inbox },
            new FederatedActivity { ActivityId = "1", Username = "alice", Type = "Create", PayloadJson = "{}", Direction = ActivityDirection.Outbound, DestinationInbox = inbox });
        if (relay == "subscription")
        {
            db.Add(new RelaySubscription { RelayActorId = "https://remote.example/relay", RelayInbox = inbox });
        }

        await db.SaveChangesAsync();
        var actor = new RemoteActor { Uri = Carol, Username = "carol", Inbox = $"{Carol}/inbox" };

        await RemoteActorIds.MoveAsync(db, OldCarol, actor, new ActivityPubService(InteractionKit.Options()), null, relay == "settings" ? [$" {inbox} "] : []);

        db.ChangeTracker.Clear();
        Assert.Equal(moved ? actor.Inbox : inbox, Assert.Single(db.FederatedActivities).DestinationInbox);
    }

    [Theory]
    [InlineData("old", true, "new", false, "old", true)]
    [InlineData("old", false, "new", true, "new", true)]
    [InlineData("old", false, null, true, "old", false)]
    [InlineData(null, true, "new", false, "new", false)]
    [InlineData(null, true, null, true, null, true)]
    public async Task Relay_KeepsTheSubscriptionThatCounts_WhenItsActorMoves(string? oldFollow, bool oldAccepted, string? newFollow, bool newAccepted, string? follow, bool accepted)
    {
        var db = TestInbox.NewDb();
        db.AddRange(
            new RemoteActor { Uri = OldCarol, Username = "carol", Inbox = $"{OldCarol}/inbox" },
            new RelaySubscription { RelayActorId = OldCarol, RelayInbox = $"{OldCarol}/inbox", FollowActivityId = oldFollow, Approved = oldAccepted },
            new RelaySubscription { RelayActorId = Carol, RelayInbox = $"{Carol}/inbox", FollowActivityId = newFollow, Approved = newAccepted });
        await db.SaveChangesAsync();

        await RemoteActorIds.MoveAsync(db, OldCarol, new RemoteActor { Uri = Carol, Username = "carol", Inbox = $"{Carol}/inbox" }, new ActivityPubService(InteractionKit.Options()), null, []);

        db.ChangeTracker.Clear();
        var relay = Assert.Single(db.RelaySubscriptions);
        Assert.Equal((Carol, follow, accepted), (relay.RelayActorId, relay.FollowActivityId, relay.Approved));
    }

    [Theory]
    [InlineData("Carol", 1)]
    [InlineData("bob", 2)]
    public async Task Actor_IsTheSameOne_OnlyUnderTheSameName(string oldName, int stored)
    {
        var db = TestInbox.NewDb();
        var alice = new LocalUser { Username = "alice" };
        var old = new RemoteActor { Uri = OldCarol, Username = oldName, Domain = "remote.example", Inbox = $"{OldCarol}/inbox" };
        db.AddRange(alice, old, new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = old.Id, State = RemoteFollowState.Accepted, FollowActivityId = "f" });
        await db.SaveChangesAsync();
        var actor = Actor(Carol, "KEY");
        var actors = Actors(db, new Web().Page(OldCarol, actor, ActivityJson).Page(Carol, actor, ActivityJson));

        await actors.GetAsync(Carol);
        Assert.Equal(stored, db.RemoteActors.Count());
        await actors.GetAsync(OldCarol, refresh: true);

        db.ChangeTracker.Clear();
        Assert.Equal(stored, db.RemoteActors.Count());
        Assert.Equal(stored == 1 ? Carol : OldCarol, db.RemoteFollows.Include(x => x.RemoteActor).Single().RemoteActor!.Uri);
    }

    [Fact]
    public async Task Handle_FindsTheIdFetchedLast()
    {
        var db = TestInbox.NewDb();
        db.AddRange(
            new RemoteActor { Uri = OldCarol, Username = "carol", Domain = "remote.example", FetchedUtc = DateTimeOffset.UtcNow.AddHours(-2) },
            new RemoteActor { Uri = Carol, Username = "carol", Domain = "remote.example", FetchedUtc = DateTimeOffset.UtcNow.AddHours(-1) });
        await db.SaveChangesAsync();

        Assert.Equal(Carol, (await Actors(db, new Web()).ResolveHandleAsync("carol", "remote.example"))?.Uri);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Backfill_ReadsThePostsOfTheNewId(bool outboxKnown)
    {
        var db = TestInbox.NewDb();
        var alice = new LocalUser { Username = "alice" };
        var old = new RemoteActor { Uri = OldCarol, Username = "carol", Domain = "remote.example", Inbox = "https://remote.example/old" };
        db.AddRange(alice, old, new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = old.Id, State = RemoteFollowState.Accepted, FollowActivityId = "f" });
        var outbox = $"{Carol}/outbox";
        old.OutboxUrl = outboxKnown ? outbox : null;
        await db.SaveChangesAsync();
        var actor = Actor(Carol, "KEY").Replace("\"type\":\"Person\"", $"\"type\":\"Person\",\"outbox\":\"{outbox}\"");
        var web = new Web().Page(OldCarol, actor, ActivityJson).Page(Carol, actor, ActivityJson).Page(outbox, $$"""
            {"id":"{{outbox}}","type":"OrderedCollection","orderedItems":[{"type":"Create","actor":"{{Carol}}","object":{
              "id":"https://remote.example/notes/9","type":"Note","attributedTo":"{{Carol}}","published":"2026-12-01T10:00:00Z",
              "to":["https://www.w3.org/ns/activitystreams#Public"],
              "attachment":[{"type":"Document","mediaType":"image/jpeg","url":"https://remote.example/9.jpg"}]} }]}
            """, ActivityJson);

        await new RemotePosts(db, Actors(db, web), InteractionKit.Options(), NullLogger<RemotePosts>.Instance).BackfillAsync();

        Assert.Equal("https://remote.example/notes/9", Assert.Single(db.RemotePosts).Uri);
        Assert.Equal(Carol, Assert.Single(db.RemoteActors).Uri);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("https://elsewhere.example/carol", false)]
    public async Task Gone_IsForTheServerAskedToSay(string? answeredBy, bool gone)
    {
        var db = TestInbox.NewDb();
        db.RemoteActors.Add(new RemoteActor { Uri = Carol, Inbox = $"{Carol}/inbox" });
        await db.SaveChangesAsync();
        var actors = Actors(db, new Web { Status = HttpStatusCode.Gone }.Page(Carol, "", ActivityJson, answeredBy));

        Assert.Equal(gone, await actors.IsGoneAsync(Carol));
        Assert.Equal(gone, await actors.GetAsync(Carol, refresh: true) is null);
        Assert.Equal(gone ? 0 : 1, db.RemoteActors.Count());
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.TooManyRequests, null)]
    [InlineData(HttpStatusCode.ServiceUnavailable, null)]
    public async Task WhetherSomethingIsGone_IsUnknown_WhileItsServerIsBusyOrFailing(HttpStatusCode status, bool? gone)
        => Assert.Equal(gone, await Actors(TestInbox.NewDb(), new Web { Status = status }.Page(Carol, "", ActivityJson)).WhetherGoneAsync(Carol));

    [Theory]
    [InlineData("https://remote.example/people/carol", true)]
    [InlineData("https://elsewhere.example/carol", false)]
    public async Task Objects_AreReadFromTheServerAsked(string answeredBy, bool read)
    {
        var db = TestInbox.NewDb();
        var web = new Web().Page(Carol, Actor(Carol, "KEY"), ActivityJson, answeredBy);
        var actors = Actors(db, web);

        using var document = await actors.FetchObjectAsync(Carol);

        Assert.Equal(read, document is not null);
        Assert.Equal(read, await actors.GetAsync(Carol) is not null);
    }

    [Fact]
    public async Task WebFinger_KeepsItsOwnType_AndMayBeAnsweredByAnotherHost()
    {
        var db = TestInbox.NewDb();
        var web = new Web()
            .Page("https://remote.example/.well-known/webfinger?resource=acct%3Acarol%40remote.example",
                $$"""{"links":[5,{"rel":"self","type":"application/activity+json","href":"{{Carol}}"}]}""",
                "application/jrd+json", "https://www.remote.example/webfinger")
            .Page(Carol, Actor(Carol, "KEY"), Profile);

        Assert.Equal(Carol, (await Actors(db, web).ResolveHandleAsync("carol", "remote.example"))?.Uri);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("5")]
    [InlineData("not json")]
    [InlineData("""{"id":"\ud800"}""")]
    public async Task Fetch_GivesNothing_WhenItIsntAnObject(string body)
        => Assert.Null(await Actors(TestInbox.NewDb(), new Web().Page(Carol, body, ActivityJson)).FetchObjectAsync(Carol));

    [Fact]
    public async Task Fetch_StopsReadingAtTheLimit()
    {
        var endless = new EndlessStream();
        var web = new Web { [Carol] = () => new StreamContent(endless) { Headers = { ContentType = new(ActivityJson) } } };
        var actors = Actors(TestInbox.NewDb(), web);

        Assert.Null(await actors.FetchObjectAsync(Carol));
        Assert.InRange(endless.Total, 1, 4 * FederationNetwork.MaxResponseBytes);
        Assert.False(await actors.IsGoneAsync(Carol));
        Assert.Null(await actors.FetchFeedAsync(Carol));
    }

    // ---- Deliveries ----

    [Fact]
    public void OnlyFetches_FollowRedirects()
    {
        using var fetch = FederationNetwork.CreateHandler(allowLocalNetwork: false);
        using var delivery = FederationNetwork.CreateHandler(allowLocalNetwork: false, followRedirects: false);

        Assert.True(fetch.AllowAutoRedirect);
        Assert.False(delivery.AllowAutoRedirect);
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted, "delivered")]
    [InlineData(HttpStatusCode.Found, "failed:302")]
    [InlineData(HttpStatusCode.PermanentRedirect, "failed:308")]
    public async Task Delivery_IsJudgedByTheInboxItself(HttpStatusCode status, string outcome)
    {
        var db = TestInbox.NewDb();
        var web = new Web { Status = status, [$"{Carol}/inbox"] = () => new StringContent("") };
        var options = InteractionKit.Options();
        db.FederatedActivities.Add(new FederatedActivity
        {
            ActivityId = "one",
            Username = InstanceActor.ActivityUsername,
            Type = "Accept",
            PayloadJson = "{}",
            Direction = ActivityDirection.Outbound,
            DestinationInbox = $"{Carol}/inbox"
        });
        await db.SaveChangesAsync();
        var service = new FederationDeliveryService(
            new PostgresActivityRepository(db), new PostgresUserRepository(db), new PostgresFollowRequestRepository(db),
            new ActivityPubService(options), new ActivityPubSignatureService(), new PostgresDeliveryRepository(db),
            web, new PublicUrls(options), NullLogger<FederationDeliveryService>.Instance, new InstanceActor(db));

        await service.DeliverPendingAsync();

        Assert.Equal(outcome, db.FederatedActivities.Single().DeliveryStatus);
        Assert.Equal([FederationNetwork.DeliveryClient], web.Clients);
    }

    private static (FederationDeliveryService Service, ServerFailures Failures) Delivery(AppDbContext db, Web web)
    {
        var options = InteractionKit.Options();
        var failures = new ServerFailures(db);
        return (new FederationDeliveryService(
            new PostgresActivityRepository(db), new PostgresUserRepository(db), new PostgresFollowRequestRepository(db),
            new ActivityPubService(options), new ActivityPubSignatureService(), new PostgresDeliveryRepository(db),
            web, new PublicUrls(options), NullLogger<FederationDeliveryService>.Instance, new InstanceActor(db), serverFailures: failures), failures);
    }

    private static FederatedActivity Queue(AppDbContext db, string type = "Accept", int attempts = 0)
    {
        var activity = new FederatedActivity
        {
            ActivityId = Guid.NewGuid().ToString(),
            Username = InstanceActor.ActivityUsername,
            Type = type,
            PayloadJson = "{}",
            Direction = ActivityDirection.Outbound,
            DestinationInbox = $"{Carol}/inbox",
            DeliveryAttempts = attempts
        };
        db.FederatedActivities.Add(activity);
        db.SaveChanges();
        return activity;
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.Gone, true)]
    [InlineData(HttpStatusCode.NotImplemented, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.RequestTimeout, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.BadGateway, false)]
    public async Task ARefusedDelivery_IsOnlyTriedAgain_WhenThatCanHelp(HttpStatusCode status, bool permanent)
    {
        var db = TestInbox.NewDb();
        Queue(db);
        db.ServerFailures.Add(new ServerFailure { Host = "remote.example", Days = 3, LastDay = new DateOnly(2026, 1, 1) });
        await db.SaveChangesAsync();

        await Delivery(db, new Web().Answer($"{Carol}/inbox", status)).Service.DeliverPendingAsync();

        var row = db.FederatedActivities.AsNoTracking().Single();
        Assert.Equal(permanent, row.DeliveryStatus.StartsWith("dead_letter:", StringComparison.Ordinal));
        Assert.Equal(permanent, row.NextRetryUtc is null);
        // A server that refuses can be reached.
        Assert.Equal(permanent ? null : 4, db.ServerFailures.SingleOrDefault()?.Days);
    }

    [Fact]
    public async Task AClaimedDelivery_IsReadAgain_JustBeforeItsSent()
    {
        var db = TestInbox.NewDb();
        var web = new Web { [$"{Carol}/inbox"] = () => new StringContent("") };
        var service = Delivery(db, web).Service;
        foreach (var _ in Enumerable.Range(0, 4))
        {
            Queue(db);
        }

        var claimed = await new PostgresActivityRepository(db).ClaimOutboundAsync(50, TimeSpan.FromMinutes(5));
        Assert.Equal(4, claimed.Count);
        db.ChangeTracker.Clear();
        var rows = await db.FederatedActivities.ToListAsync();
        FederatedActivity Row(int i) => rows.Single(x => x.Id == claimed[i].Id);
        Row(0).DeliveryStatus = DeliveryStates.Withdrawn;
        // Another worker's by now.
        Row(1).ClaimedUntilUtc = DateTimeOffset.UtcNow.AddMinutes(30);
        db.Remove(Row(2));
        Row(3).PayloadJson = """{"type":"Accept","edited":true}""";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        foreach (var delivery in claimed)
        {
            await service.DeliverClaimedAsync(delivery);
        }

        Assert.Single(web.Requested);
        rows = await db.FederatedActivities.AsNoTracking().ToListAsync();
        Assert.Equal((DeliveryStates.Withdrawn, null, 0), (Row(0).DeliveryStatus, Row(0).ClaimedUntilUtc, Row(0).DeliveryAttempts));
        Assert.Equal(("pending", 0), (Row(1).DeliveryStatus, Row(1).DeliveryAttempts));
        Assert.Equal("delivered", Row(3).DeliveryStatus);
        Assert.Contains("edited", web.Bodies.Single());
    }

    [Fact]
    public async Task DeliveriesForTheActorAlone_FollowItsNewId_WhereverItsInboxWas()
    {
        const string hosted = "https://hosting.example/inbox";
        var db = TestInbox.NewDb();
        db.Add(new RemoteActor { Uri = OldCarol, Username = "carol", Inbox = hosted });
        foreach (var (id, recipient) in new[] { ("hers", OldCarol), ("another's", "https://remote.example/users/dave"), ("a server's", null) })
        {
            db.Add(new FederatedActivity { ActivityId = id, Username = "alice", Type = "Accept", PayloadJson = "{}", Direction = ActivityDirection.Outbound, DestinationInbox = hosted, RecipientActorId = recipient });
        }

        await db.SaveChangesAsync();
        var actor = new RemoteActor { Uri = Carol, Username = "carol", Inbox = "https://new-hosting.example/inbox" };

        await RemoteActorIds.MoveAsync(db, OldCarol, actor, new ActivityPubService(InteractionKit.Options()), null, []);

        db.ChangeTracker.Clear();
        Assert.Equal(
            [("a server's", hosted, null), ("another's", hosted, "https://remote.example/users/dave"), ("hers", actor.Inbox, Carol)],
            db.FederatedActivities.OrderBy(x => x.ActivityId).AsEnumerable().Select(x => (x.ActivityId, x.DestinationInbox!, x.RecipientActorId)));
    }

    [Theory]
    [InlineData("https://remote.example/shared", "https://remote.example/new", null, true)]
    [InlineData("https://elsewhere.example/shared", "https://remote.example/new", null, false)]
    [InlineData("https://remote.example/shared", "https://elsewhere.example/new", null, false)]
    [InlineData("https://remote.example/shared", null, null, false)]
    [InlineData("https://remote.example/shared", "https://remote.example/new", "https://remote.example/shared", false)]
    public async Task DeliveriesWaiting_GoToAServersNewSharedInbox(string from, string? to, string? relay, bool moved)
    {
        var db = TestInbox.NewDb();
        db.Add(new RemoteActor { Uri = Carol, Username = "carol", Domain = "remote.example", Inbox = $"{Carol}/inbox", SharedInbox = from, FetchedUtc = DateTimeOffset.UtcNow.AddDays(-9) });
        if (relay is not null)
        {
            db.Add(new RelaySubscription { RelayActorId = "https://remote.example/relay", RelayInbox = relay });
        }

        void Add(string id, string inbox, string payload = "{}", string status = "pending", DateTimeOffset? claimed = null, string? recipient = null) => db.Add(new FederatedActivity
        {
            ActivityId = id,
            Username = "alice",
            Type = "Create",
            PayloadJson = payload,
            Direction = ActivityDirection.Outbound,
            ObjectKey = "post",
            DestinationInbox = inbox,
            DeliveryStatus = status,
            ClaimedUntilUtc = claimed,
            RecipientActorId = recipient
        });
        Add("waiting", from);
        Add("twice", from, "{\"same\":1}");
        Add("there", "https://remote.example/new", "{\"same\":1}");
        Add("held", from, claimed: DateTimeOffset.UtcNow.AddMinutes(5));
        Add("sent", from, status: "delivered");
        Add("dave's", from, recipient: "https://remote.example/users/dave");
        await db.SaveChangesAsync();
        var shared = to is null ? "" : $$""","endpoints":{"sharedInbox":"{{to}}"}""";
        var web = new Web().Page(Carol, Actor(Carol, "KEY").Trim()[..^1] + shared + "}", ActivityJson);

        await Actors(db, web).GetAsync(Carol, refresh: true);

        db.ChangeTracker.Clear();
        Assert.Equal(to, db.RemoteActors.Single().SharedInbox);
        var rows = db.FederatedActivities.ToDictionary(x => x.ActivityId);
        Assert.Equal(moved ? to : from, rows["waiting"].DestinationInbox);
        Assert.Equal((from, moved ? DeliveryStates.Withdrawn : "pending"), (rows["twice"].DestinationInbox, rows["twice"].DeliveryStatus));
        // A worker that has one now sends it where it was going, and tries the new address if that fails.
        Assert.Equal((moved ? to : from, true), (rows["held"].DestinationInbox, rows["held"].ClaimedUntilUtc is not null));
        Assert.All(new[] { "sent", "dave's" }, x => Assert.Equal(from, rows[x].DestinationInbox));
    }

    [Theory]
    [InlineData("https://remote.example/new/carol", null, null, true)]
    [InlineData("https://elsewhere.example/carol", null, null, false)]
    [InlineData("https://remote.example/new/carol", "https://remote.example/users/dave", null, false)]
    [InlineData("https://remote.example/new/carol", null, "relay", false)]
    public async Task DeliveriesWaiting_GoToAPersonsNewInbox(string to, string? alsoHas, string? relay, bool all)
    {
        const string from = $"{Carol}/inbox";
        var db = TestInbox.NewDb();
        db.Add(new RemoteActor { Uri = Carol, Username = "carol", Domain = "remote.example", Inbox = from, FetchedUtc = DateTimeOffset.UtcNow.AddDays(-9) });
        if (alsoHas is not null)
        {
            db.Add(new RemoteActor { Uri = alsoHas, Username = "dave", Domain = "remote.example", Inbox = from, FetchedUtc = DateTimeOffset.UtcNow });
        }

        if (relay is not null)
        {
            db.Add(new RelaySubscription { RelayActorId = "https://remote.example/relay", RelayInbox = from });
        }

        void Add(string id, string inbox, string? recipient, string payload = "{}", string status = "pending") => db.Add(new FederatedActivity
        {
            ActivityId = id,
            Username = "alice",
            Type = "Create",
            PayloadJson = payload,
            Direction = ActivityDirection.Outbound,
            ObjectKey = "post",
            DestinationInbox = inbox,
            DeliveryStatus = status,
            RecipientActorId = recipient
        });
        db.Add(new FollowRequest { LocalUserId = InteractionKit.AddUser(db, "alice").Id, RemoteActorId = Carol, RemoteInbox = from, ActivityId = $"{Carol}#follow", Approved = true });
        Add("hers", from, Carol, status: "failed:HTTP 410");
        Add("follower's", from, null, "{\"follower\":1}");
        Add("dave's", from, "https://remote.example/users/dave");
        Add("sent", from, Carol, status: "delivered");
        Add("twice", from, Carol, "{\"same\":1}");
        Add("there", to, Carol, "{\"same\":1}");
        await db.SaveChangesAsync();
        var web = new Web().Page(Carol, Actor(Carol, "KEY").Replace($"{Carol}/inbox", to), ActivityJson);

        await Actors(db, web).GetAsync(Carol, refresh: true);

        db.ChangeTracker.Clear();
        Assert.Equal((to, to), (db.RemoteActors.Single(x => x.Uri == Carol).Inbox, db.FollowRequests.Single().RemoteInbox));
        var rows = db.FederatedActivities.ToDictionary(x => x.ActivityId);
        Assert.Equal(to, rows["hers"].DestinationInbox);
        Assert.Equal(all ? to : from, rows["follower's"].DestinationInbox);
        Assert.Equal(DeliveryStates.Withdrawn, rows["twice"].DeliveryStatus);
        Assert.All(new[] { "sent", "dave's" }, x => Assert.Equal(from, rows[x].DestinationInbox));
    }

    [Fact]
    public async Task ACopyWithdrawnWhenAServerWentBack_DoesntCountAsSent()
    {
        const string a = "https://remote.example/a", b = "https://remote.example/b";
        var db = TestInbox.NewDb();
        foreach (var name in new[] { "carol", "dave" })
        {
            db.Add(new RemoteActor { Uri = $"https://remote.example/users/{name}", Username = name, Domain = "remote.example", Inbox = $"https://remote.example/users/{name}/inbox", SharedInbox = a });
        }

        db.Add(new FederatedActivity { ActivityId = "create", Username = "alice", Type = "Create", PayloadJson = "{}", Direction = ActivityDirection.Outbound, ObjectKey = "post", DestinationInbox = a });
        await db.SaveChangesAsync();

        await MoveAsync("carol", a, b);
        await MoveAsync("carol", b, a);
        Assert.Equal([a], Waiting());
        await MoveAsync("carol", a, b);
        Assert.Equal([a, b], Waiting());
        await MoveAsync("carol", b, a);
        await MoveAsync("carol", a, "https://remote.example/c");
        await MoveAsync("dave", a, b);
        Assert.Contains(b, Waiting());

        string[] Waiting() => [.. db.FederatedActivities.Where(x => x.DeliveryStatus == "pending").Select(x => x.DestinationInbox!).OrderBy(x => x)];

        async Task MoveAsync(string name, string from, string to)
        {
            var actor = db.RemoteActors.Single(x => x.Username == name);
            actor.SharedInbox = to;
            await db.SaveChangesAsync();
            await RemoteActorIds.MoveInboxesAsync(db, actor.Inbox, from, actor, [], CancellationToken.None);
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task ASharedInboxMoveThatFails_LeavesNothingToBeSavedLater()
    {
        const string from = "https://remote.example/shared";
        var hook = new SaveHook();
        await using var db = Hooked(hook);
        db.Add(new RemoteActor { Uri = Carol, Username = "carol", Domain = "remote.example", Inbox = $"{Carol}/inbox", SharedInbox = from, FetchedUtc = DateTimeOffset.UtcNow.AddDays(-9) });
        db.Add(new FederatedActivity { ActivityId = "1", Username = "alice", Type = "Create", PayloadJson = "{}", Direction = ActivityDirection.Outbound, DestinationInbox = from });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        hook.Saving = x =>
        {
            if (x.ChangeTracker.Entries<FederatedActivity>().Any(e => e.State != EntityState.Unchanged))
            {
                throw new DbUpdateException("Out of time");
            }
        };
        var web = new Web().Page(Carol, Actor(Carol, "KEY").Trim()[..^1] + ""","endpoints":{"sharedInbox":"https://remote.example/new"}}""", ActivityJson);

        await Assert.ThrowsAsync<DbUpdateException>(() => Actors(db, web).GetAsync(Carol, refresh: true));

        hook.Saving = null;
        Assert.Empty(db.ChangeTracker.Entries());
        await db.SaveChangesAsync();
        Assert.Equal(from, db.FederatedActivities.AsNoTracking().Single().DestinationInbox);
    }

    [Fact]
    public async Task ASharedInboxOthersStillHave_KeepsItsDeliveries_AndTheNewOneGetsACopy_Once()
    {
        const string from = "https://remote.example/shared", to = "https://remote.example/new";
        var db = TestInbox.NewDb();
        foreach (var name in new[] { "carol", "dave", "erin" })
        {
            db.Add(new RemoteActor { Uri = $"https://remote.example/users/{name}", Username = name, Domain = "remote.example", Inbox = $"https://remote.example/users/{name}/inbox", SharedInbox = from });
        }

        var created = DateTimeOffset.UtcNow.AddHours(-1);
        db.Add(new FederatedActivity { ActivityId = "create", Username = "alice", Type = "Create", PayloadJson = "{}", Direction = ActivityDirection.Outbound, ObjectKey = "post", DestinationInbox = from, CreatedUtc = created });
        await db.SaveChangesAsync();

        // Each of them is fetched again in turn; the copy has arrived by the second time.
        await MoveAsync("carol");
        Assert.Equal([from, to], db.FederatedActivities.OrderByDescending(x => x.DestinationInbox).Select(x => x.DestinationInbox));
        var copy = db.FederatedActivities.Single(x => x.DestinationInbox == to);
        Assert.Equal(("Create", "post", created, "pending"), (copy.Type, copy.ObjectKey, copy.CreatedUtc, copy.DeliveryStatus));
        copy.DeliveryStatus = "delivered";
        await MoveAsync("dave");
        Assert.Equal(2, db.FederatedActivities.Count());
        Assert.Equal("pending", db.FederatedActivities.Single(x => x.DestinationInbox == from).DeliveryStatus);
        await MoveAsync("erin");
        Assert.Equal(DeliveryStates.Withdrawn, db.FederatedActivities.Single(x => x.DestinationInbox == from).DeliveryStatus);

        async Task MoveAsync(string name)
        {
            var actor = db.RemoteActors.Single(x => x.Username == name);
            actor.SharedInbox = to;
            await db.SaveChangesAsync();
            await RemoteActorIds.MoveInboxesAsync(db, actor.Inbox, from, actor, [], CancellationToken.None);
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task ADeliveryCancelledWhileItsMade_StaysCancelled_WhenItsRefused()
    {
        var db = TestInbox.NewDb();
        var activity = Queue(db);
        activity.DeliveryStatus = DeliveryStates.Withdrawn;
        activity.ClaimedUntilUtc = DateTimeOffset.UtcNow.AddMinutes(5);
        await db.SaveChangesAsync();

        await new PostgresActivityRepository(db).MarkAsDeadLetterAsync(activity.Id, "Refused: HTTP 403");

        Assert.Equal((DeliveryStates.Withdrawn, null), (activity.DeliveryStatus, activity.ClaimedUntilUtc));
    }

    [Theory]
    [InlineData(DeliveryRetries.MaxAttempts - 2, "failed:503")]
    [InlineData(DeliveryRetries.MaxAttempts - 1, "dead_letter:")]
    public async Task ADelivery_IsGivenUp_AfterItsLastAttempt(int before, string status)
    {
        var db = TestInbox.NewDb();
        Queue(db, attempts: before);

        await Delivery(db, new Web().Answer($"{Carol}/inbox", HttpStatusCode.ServiceUnavailable)).Service.DeliverPendingAsync();

        Assert.StartsWith(status, db.FederatedActivities.AsNoTracking().Single().DeliveryStatus);
    }

    [Fact]
    public void Retries_GoOnForMoreThanTwoDays()
    {
        var total = TimeSpan.Zero;
        for (var failures = 1; failures < DeliveryRetries.MaxAttempts; failures++)
        {
            total += DeliveryRetries.DelayAfter(failures);
        }

        Assert.InRange(total, TimeSpan.FromDays(2), TimeSpan.FromDays(4));
        Assert.InRange(DeliveryRetries.DelayAfter(1), TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(17));
    }

    [Fact]
    public async Task AServer_ThatFailsOnSevenDays_GetsOnlyFollows_UntilItWorks()
    {
        var db = TestInbox.NewDb();
        var (service, failures) = Delivery(db, new Web().Answer($"{Carol}/inbox", HttpStatusCode.ServiceUnavailable));
        await failures.FailedAsync($"{Carol}/inbox");
        await failures.FailedAsync($"{Carol}/inbox");
        var server = db.ServerFailures.Single();
        // Once a day, however many fail.
        Assert.Equal(("remote.example", 1), (server.Host, server.Days));
        (server.Days, server.LastDay) = (ServerFailures.MaxDays - 1, server.LastDay.AddDays(-1));
        Queue(db);
        await service.DeliverPendingAsync();
        Assert.Equal(ServerFailures.MaxDays, db.ServerFailures.Single().Days);

        // Tried again each day, as nothing it sends may tell that it works.
        Assert.True(await failures.IsUnavailableAsync($"{Carol}/inbox"));
        db.ServerFailures.Single().LastDay = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
        await db.SaveChangesAsync();
        Assert.False(await failures.IsUnavailableAsync($"{Carol}/inbox"));
        await failures.FailedAsync($"{Carol}/inbox");

        var web = new Web { [$"{Carol}/inbox"] = () => new StringContent("") };
        (service, failures) = Delivery(db, web);
        var skipped = Queue(db);
        await service.DeliverPendingAsync();
        Assert.Empty(web.Requested);
        Assert.StartsWith("dead_letter:", db.FederatedActivities.AsNoTracking().Single(x => x.Id == skipped.Id).DeliveryStatus);

        // An admin who tries again lifts it, either way.
        await new PostgresActivityRepository(db).RequeueDeadLetterAsync(skipped.Id);
        Assert.Empty(db.ServerFailures);
        db.ServerFailures.Add(new ServerFailure { Host = "remote.example", Days = ServerFailures.MaxDays, LastDay = DateOnly.FromDateTime(DateTime.UtcNow) });
        await db.SaveChangesAsync();
        await new PostgresActivityRepository(db).MarkAsDeadLetterAsync(skipped.Id, "ServerUnavailable");
        Assert.Null(await new PostgresFederationMonitor(db).RetryNowAsync(skipped.Id));
        Assert.Empty(db.ServerFailures);
        db.ServerFailures.Add(new ServerFailure { Host = "remote.example", Days = ServerFailures.MaxDays, LastDay = DateOnly.FromDateTime(DateTime.UtcNow) });
        db.FederatedActivities.RemoveRange(db.FederatedActivities);
        await db.SaveChangesAsync();

        Queue(db, "Follow");
        await service.DeliverPendingAsync();
        Assert.Single(web.Requested);
        Assert.Empty(db.ServerFailures);
        Assert.False(await failures.IsUnavailableAsync($"{Carol}/inbox"));
    }

    private static string Actor(string id, string key, string? keyId = null)
        => $$"""
        {"id":"{{id}}","type":"Person","preferredUsername":"carol","inbox":"{{id}}/inbox",
         "publicKey":{"id":"{{keyId ?? id + "#main-key"}}","owner":"{{id}}","publicKeyPem":"{{key}}"} }
        """;

    /// <summary>A request by someone who came by an address only they use.</summary>
    private static HttpContext Local()
    {
        var context = new DefaultHttpContext();
        (context.Request.Scheme, context.Request.Host) = ("http", new HostString("localhost", 5000));
        return context;
    }

    private static AppDbContext Hooked(SaveHook hook)
        => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).AddInterceptors(hook).Options);

    /// <summary>Does something just before or after a save, as another request might.</summary>
    private sealed class SaveHook : SaveChangesInterceptor
    {
        public Action<DbContext>? Saving { get; set; }
        public Action<DbContext>? Saved { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Saving?.Invoke(eventData.Context!);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Saved?.Invoke(eventData.Context!);
            return base.SavedChangesAsync(eventData, result, cancellationToken);
        }
    }

    private static RemoteActors Actors(AppDbContext db, Web web, HttpContext? context = null, string? baseUrl = null)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { SignedFetch = false, PublicBaseUrl = baseUrl });
        return new RemoteActors(db, web, new InstanceActor(db), new ActivityPubSignatureService(), new HttpContextAccessor { HttpContext = context },
            new PublicUrls(options), options, NullLogger<RemoteActors>.Instance);
    }

    /// <summary>Serves pages by address through a client configured as the app's are, and 404 for the rest.</summary>
    private sealed class Web : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Dictionary<string, (Func<HttpContent> Content, string? AnsweredBy, HttpStatusCode? Status)> _pages = [];

        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;
        public List<string> Clients { get; } = [];
        public List<string> Requested { get; } = [];
        public List<string> Bodies { get; } = [];
        private readonly Dictionary<string, HttpStatusCode> _answers = [];

        public Web Answer(string url, HttpStatusCode status)
        {
            _answers[url] = status;
            return this;
        }

        public Func<HttpContent> this[string url]
        {
            set => _pages[url] = (value, null, null);
        }

        public Web Page(string url, string body, string contentType, string? answeredBy = null, HttpStatusCode? status = null)
        {
            _pages[url] = (() => new StringContent(body, Encoding.UTF8) { Headers = { ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType) } }, answeredBy, status);
            return this;
        }

        public HttpClient CreateClient(string name)
        {
            Clients.Add(name);
            var client = new HttpClient(this, disposeHandler: false);
            FederationNetwork.Configure(client);
            return client;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requested)
            {
                Requested.Add(request.RequestUri!.AbsoluteUri);
                if (request.Content is { } content)
                {
                    Bodies.Add(new StreamReader(content.ReadAsStream(cancellationToken)).ReadToEnd());
                }
            }

            if (_answers.TryGetValue(request.RequestUri!.AbsoluteUri, out var status))
            {
                return Task.FromResult(new HttpResponseMessage(status) { RequestMessage = request });
            }

            if (!_pages.TryGetValue(request.RequestUri!.AbsoluteUri, out var page))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
            }

            // As after a redirect: the response carries the address that answered.
            var answered = page.AnsweredBy is null ? request : new HttpRequestMessage(request.Method, page.AnsweredBy);
            return Task.FromResult(new HttpResponseMessage(page.Status ?? Status) { Content = page.Content(), RequestMessage = answered });
        }
    }

    private sealed class EndlessStream : Stream
    {
        public long Total { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        private int Fill(int count)
        {
            Total += count;
            // Ends eventually, so a missing limit fails the test rather than filling memory.
            return Total > 50_000_000 ? 0 : count;
        }

        public override int Read(byte[] buffer, int offset, int count) => Fill(count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Fill(buffer.Length));
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
