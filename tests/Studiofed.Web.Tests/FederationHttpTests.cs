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
        Assert.NotNull(row.OutboxFetchedUtc);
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
    public async Task Follow_OfAnActorWhoseRowIsReplaced_IsOfTheOneKept()
    {
        var before = new SaveHook();
        var db = Hooked(before);
        var (alice, target, kept) = (new LocalUser { Username = "alice" }, new RemoteActor { Uri = Carol }, new RemoteActor { Uri = Carol, Inbox = $"{Carol}/inbox" });
        db.AddRange(alice, target);
        await db.SaveChangesAsync();
        before.Saving = context =>
        {
            before.Saving = null;
            using var other = RemoteActorIds.NewContext((AppDbContext)context);
            other.RemoteActors.Remove(other.RemoteActors.Single());
            other.RemoteActors.Add(kept);
            other.SaveChanges();
            // As the database says of a row that's gone.
            throw new DbUpdateException("No such actor");
        };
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
        var moves = new AccountMoves(db, follows, actors, null!, urls, Microsoft.Extensions.Options.Options.Create(new AccountOptions()), NullLogger<AccountMoves>.Instance);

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

        Assert.Equal([OldCarol], web.Requested);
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
