using System.Text.Json;
using System.Text.Json.Nodes;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

public sealed class BoostsTests
{
    private const string Public = "https://www.w3.org/ns/activitystreams#Public";
    private const string DaveNote = "https://other.example/notes/sunset";

    // ---- boosts of posts here ----

    [Fact]
    public async Task BoostOfAPublicPostHere_CountsAsAShare_Once_AndUndoRemovesIt()
    {
        var (db, boosts, _) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        var announce = Announce(Carol, PostUri(post));

        await boosts.HandleAsync(Request(), announce);
        await boosts.HandleAsync(Request(), announce);
        await boosts.HandleAsync(Request(), Announce(Carol, PostUri(post)));

        var share = await db.AnnounceActivities.SingleAsync();
        Assert.Equal((post.Id, Carol), (share.PostId, share.RemoteActorId));
        var shares = Json(await Federation(db).SharesCollection(post.Id));
        Assert.Equal(1, shares.GetProperty("totalItems").GetInt32());
        Assert.Equal(Carol, shares.GetProperty("orderedItems")[0].GetString());
        Assert.Equal(1, Json(await Federation(db).Post(post.Id, CancellationToken.None)).GetProperty("sharesCount").GetInt32());

        await boosts.HandleAsync(Request(), Activity("Undo", Dave, JsonValue.Create(share.ActivityId)));
        Assert.Single(db.AnnounceActivities);

        await boosts.HandleAsync(Request(), Activity("Undo", Carol, JsonValue.Create(share.ActivityId)));
        Assert.Empty(db.AnnounceActivities);
    }

    [Fact]
    public async Task UndoNamingTheBoostedPost_RemovesTheShare()
    {
        var (db, boosts, _) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        await boosts.HandleAsync(Request(), Announce(Carol, PostUri(post)));

        await boosts.HandleAsync(Request(), Activity("Undo", Carol, new JsonObject { ["type"] = "Announce", ["actor"] = Carol, ["object"] = PostUri(post) }));

        Assert.Empty(db.AnnounceActivities);
    }

    [Theory]
    [InlineData(PostVisibility.FollowersOnly)]
    [InlineData(PostVisibility.Private)]
    public async Task BoostOfARestrictedPostHere_IsIgnored(PostVisibility visibility)
    {
        var (db, boosts, _) = New();
        var post = AddPost(db, AddUser(db, "alice"), visibility);

        await boosts.HandleAsync(Request(), Announce(Carol, PostUri(post)));

        Assert.Empty(db.AnnounceActivities);
        Assert.IsType<NotFoundResult>(await Federation(db).SharesCollection(post.Id));
    }

    [Fact]
    public async Task Boost_IsIgnored_FromABlockedAccountOrServer_OrWithAnIdFromElsewhere()
    {
        var (db, boosts, _) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        db.BlockedDomains.Add(new BlockedDomain { Domain = "other.example" });
        await db.SaveChangesAsync();

        await boosts.HandleAsync(Request(), Announce(Dave, PostUri(post)));
        await boosts.HandleAsync(Request(), Announce(Carol, PostUri(post), id: "https://elsewhere.example/announces/1"));

        Assert.Empty(db.AnnounceActivities);
    }

    // ---- boosts of remote posts ----

    [Fact]
    public async Task Boost_StoresAnOffsetPublishedTimeAsUtc()
    {
        var (db, boosts, remote) = New();
        FollowCarol(db);
        remote.Objects[DaveNote] = PhotoNote(Dave, DaveNote).ToJsonString();
        var published = DateTimeOffset.UtcNow.AddMinutes(-2).ToOffset(TimeSpan.FromHours(1));

        await boosts.HandleAsync(Request(), Announce(Carol, DaveNote, published: published));

        var boost = await db.RemoteBoosts.SingleAsync();
        Assert.Equal(TimeSpan.Zero, boost.BoostedUtc.Offset);
        Assert.Equal(published, boost.BoostedUtc);
    }

    [Fact]
    public async Task BoostByAFollowedAccount_FetchesThePostFromItsServer_AndPutsItInTheirFollowersFeeds()
    {
        var (db, boosts, remote) = New();
        var alice = FollowCarol(db);
        var bob = AddUser(db, "bob");
        remote.Objects[DaveNote] = PhotoNote(Dave, DaveNote).ToJsonString();

        await boosts.HandleAsync(Request(), Announce(Carol, DaveNote, published: DateTimeOffset.UtcNow.AddMinutes(-2)));

        Assert.Equal([DaveNote], remote.Fetched);
        var post = await db.RemotePosts.Include(x => x.RemoteActor).SingleAsync();
        Assert.Equal((DaveNote, Dave), (post.Uri, post.RemoteActor!.Uri));
        var boost = await db.RemoteBoosts.SingleAsync();
        Assert.Equal(post.Id, boost.RemotePostId);

        var feed = JsonArray(await Feed(db, alice).Get(cancellationToken: CancellationToken.None));
        var item = Assert.Single(feed);
        Assert.Equal(post.Id, item.GetProperty("id").GetGuid());
        Assert.Equal("dave@other.example", item.GetProperty("username").GetString());
        Assert.Equal("carol@remote.example", item.GetProperty("boostedBy").GetProperty("handle").GetString());
        Assert.Equal("Carol", item.GetProperty("boostedBy").GetProperty("displayName").GetString());

        Assert.Empty(JsonArray(await Feed(db, bob).Get(cancellationToken: CancellationToken.None)));
    }

    [Theory]
    [InlineData("merged")]
    [InlineData("merged, with the same boost")]
    [InlineData("gone")]
    [InlineData("still there")]
    public async Task BoostSavedWhileItsBoostersRowsAreMerged_GoesOnTheOneThatStays(string row)
    {
        var saves = new RefusedBoosts();
        var options = TestInbox.NewOptions(saves);
        await using var db = new AppDbContext(options);
        var remote = new StubRemoteActors();
        FollowCarol(db);
        var older = AddActor(db, "https://remote.example/old/carol", "carol", "remote.example");
        remote.Objects[DaveNote] = PhotoNote(Dave, DaveNote).ToJsonString();
        saves.Next.Enqueue((PostgresErrorCodes.ForeignKeyViolation, async () =>
        {
            if (row == "still there")
            {
                return;
            }

            // What RemoteActorIds.MoveAsync does: the older row takes the newer one's id, and the newer one goes.
            await using var other = new AppDbContext(options);
            other.RemoteActors.Remove(await other.RemoteActors.SingleAsync(x => x.Uri == Carol));
            await other.SaveChangesAsync();
            if (row != "gone")
            {
                (await other.RemoteActors.SingleAsync(x => x.Id == older.Id)).Uri = Carol;
                await other.SaveChangesAsync();
            }
        }
        ));
        if (row == "merged, with the same boost")
        {
            saves.Next.Enqueue((PostgresErrorCodes.UniqueViolation, () => Task.CompletedTask));
        }

        var boost = BoostsFor(db, remote).HandleAsync(Request(), Announce(Carol, DaveNote));

        if (row is "gone" or "still there")
        {
            // Thrown, so the sender tries again.
            await Assert.ThrowsAsync<DbUpdateException>(() => boost);
            Assert.Empty(await db.RemoteBoosts.ToListAsync());
            return;
        }

        await boost;
        Assert.Empty(saves.Next);
        Assert.Equal(row == "merged" ? [older.Id] : [], await db.RemoteBoosts.Select(x => x.BoosterId).ToListAsync());
    }

    [Fact]
    public async Task Feed_AnswersPostsAsTheClientLibraryTypesThem()
    {
        var (db, boosts, remote) = New();
        var alice = FollowCarol(db);
        AddPost(db, alice);
        var note = PhotoNote(Dave, DaveNote);
        note["content"] = "<p>With <a href=\"https://other.example/users/erin\" class=\"mention\">@erin</a></p>";
        note["tag"] = new JsonArray(new JsonObject { ["type"] = "Mention", ["href"] = "https://other.example/users/erin", ["name"] = "@erin@other.example" });
        remote.Objects[DaveNote] = note.ToJsonString();
        await boosts.HandleAsync(Request(), Announce(Carol, DaveNote));

        var feed = JsonArray(await Feed(db, alice).Get(cancellationToken: CancellationToken.None));

        var elsewhere = Assert.Single(feed, x => x.TryGetProperty("remote", out _));
        ClientShapes.Matches("RemotePost", elsewhere);
        ClientShapes.Matches("RemoteMedia", elsewhere.GetProperty("media")[0]);
        ClientShapes.Matches("BoostedBy", elsewhere.GetProperty("boostedBy"));
        ClientShapes.Matches("Mention", elsewhere.GetProperty("mentions")[0]);
        var here = Assert.Single(feed, x => !x.TryGetProperty("remote", out _));
        ClientShapes.Matches("LocalPost", here);
        ClientShapes.Matches("Media", here.GetProperty("media")[0]);
    }

    [Fact]
    public async Task BoostByAnAccountNobodyHereFollows_IsIgnored_WithoutFetching()
    {
        var (db, boosts, remote) = New();
        AddCarol(db);
        remote.Objects[DaveNote] = PhotoNote(Dave, DaveNote).ToJsonString();

        await boosts.HandleAsync(Request(), Announce(Carol, DaveNote));

        Assert.Empty(remote.Fetched);
        Assert.Empty(db.RemotePosts);
    }

    [Theory]
    [InlineData("wrong id")]
    [InlineData("author elsewhere")]
    [InlineData("followers only")]
    [InlineData("reply")]
    [InlineData("no image")]
    [InlineData("blocked author")]
    public async Task BoostedPost_IsOnlyKept_WhenItsServerVouchesForAPublicPhotoPost(string problem)
    {
        var (db, boosts, remote) = New();
        FollowCarol(db);
        var note = problem switch
        {
            "wrong id" => PhotoNote(Dave, "https://other.example/notes/other"),
            "author elsewhere" => PhotoNote("https://third.example/users/erin", DaveNote),
            "followers only" => PhotoNote(Dave, DaveNote, to: [$"{Dave}/followers"]),
            "reply" => PhotoNote(Dave, DaveNote, inReplyTo: "https://other.example/notes/earlier"),
            "no image" => PhotoNote(Dave, DaveNote, images: 0),
            _ => PhotoNote(Dave, DaveNote)
        };
        remote.Objects[DaveNote] = note.ToJsonString();
        if (problem == "blocked author")
        {
            db.BlockedUsers.Add(new BlockedUser { RemoteActorId = Dave });
            await db.SaveChangesAsync();
        }

        await boosts.HandleAsync(Request(), Announce(Carol, DaveNote));

        Assert.Empty(db.RemotePosts);
        Assert.Empty(db.RemoteBoosts);
    }

    [Fact]
    public async Task UndoingTheOnlyBoost_DropsThePost_UnlessItsAuthorIsFollowed()
    {
        var (db, boosts, remote) = New();
        var alice = FollowCarol(db);
        remote.Objects[DaveNote] = PhotoNote(Dave, DaveNote).ToJsonString();
        var announce = Announce(Carol, DaveNote);
        await boosts.HandleAsync(Request(), announce);

        await boosts.HandleAsync(Request(), Activity("Undo", Carol, JsonSerializer.SerializeToNode(announce)));

        Assert.Empty(db.RemoteBoosts);
        Assert.Empty(db.RemotePosts);

        // Carol boosting her own post: undoing it leaves the post, since alice follows her.
        var carolPost = AddRemotePost(db);
        var selfBoost = Announce(Carol, carolPost.Uri);
        await boosts.HandleAsync(Request(), selfBoost);
        Assert.Single(db.RemoteBoosts);
        await boosts.HandleAsync(Request(), Activity("Undo", Carol, JsonValue.Create(selfBoost.GetProperty("id").GetString())));
        Assert.Empty(db.RemoteBoosts);
        Assert.Equal([carolPost.Id], await db.RemotePosts.Select(x => x.Id).ToListAsync());
        Assert.Single(JsonArray(await Feed(db, alice).Get(cancellationToken: CancellationToken.None)));
    }

    [Fact]
    public async Task UnfollowingTheBooster_RemovesTheirBoosts_AndPostsNothingElseKeeps()
    {
        var (db, boosts, remote) = New();
        var alice = FollowCarol(db);
        var erin = AddActor(db, "https://third.example/users/erin", "erin", "third.example");
        Follow(db, alice, erin);
        const string kept = "https://other.example/notes/kept";
        remote.Objects[DaveNote] = PhotoNote(Dave, DaveNote).ToJsonString();
        remote.Objects[kept] = PhotoNote(Dave, kept).ToJsonString();
        await boosts.HandleAsync(Request(), Announce(Carol, DaveNote));
        await boosts.HandleAsync(Request(), Announce(Carol, kept));
        await boosts.HandleAsync(Request(), Announce(erin.Uri, kept));
        var carolsOwn = AddRemotePost(db);

        db.RemoteFollows.RemoveRange(db.RemoteFollows.Where(x => x.RemoteActor!.Uri == Carol));
        await db.SaveChangesAsync();
        await RemotePosts.PruneUnfollowedAsync(db, (await db.RemoteActors.SingleAsync(x => x.Uri == Carol)).Id);

        Assert.Equal([kept], await db.RemotePosts.Select(x => x.Uri).ToListAsync());
        var left = await db.RemoteBoosts.Include(x => x.Booster).SingleAsync();
        Assert.Equal(erin.Uri, left.Booster!.Uri);
        Assert.DoesNotContain(carolsOwn.Id, await db.RemotePosts.Select(x => x.Id).ToListAsync());
    }

    [Fact]
    public async Task DeletedAccount_LosesItsSharesAndBoosts()
    {
        var (db, boosts, remote) = New();
        FollowCarol(db);
        var local = AddPost(db, AddUser(db, "bob"));
        remote.Objects[DaveNote] = PhotoNote(Dave, DaveNote).ToJsonString();
        await boosts.HandleAsync(Request(), Announce(Carol, DaveNote));
        await boosts.HandleAsync(Request(), Announce(Carol, PostUri(local)));

        await boosts.HandleAsync(Request(), Activity("Delete", Carol, JsonValue.Create(Carol)));

        Assert.Empty(db.AnnounceActivities);
        Assert.Empty(db.RemoteBoosts);
        Assert.Empty(db.RemotePosts);
    }

    [Fact]
    public async Task Feed_ShowsAPostOnce_AtItsNewestPlace_AndLeavesOutBlockedBoosters()
    {
        var (db, boosts, remote) = New();
        var alice = FollowCarol(db);
        var dave = AddActor(db, Dave, "dave", "other.example");
        Follow(db, alice, dave);
        var mine = AddPost(db, alice);
        mine.CreatedUtc = DateTimeOffset.UtcNow.AddMinutes(-30);
        var older = new RemotePost
        {
            Uri = DaveNote,
            RemoteActorId = dave.Id,
            Content = "Sunset",
            Visibility = RemotePostVisibility.Public,
            PublishedUtc = DateTimeOffset.UtcNow.AddHours(-2),
            Media = [new RemotePostMedia { Url = "https://media.other.example/1.jpg", Kind = RemoteMediaKind.Image }]
        };
        db.RemotePosts.Add(older);
        await db.SaveChangesAsync();

        await boosts.HandleAsync(Request(), Announce(Carol, DaveNote, published: DateTimeOffset.UtcNow.AddMinutes(-5)));

        var feed = JsonArray(await Feed(db, alice).Get(cancellationToken: CancellationToken.None));
        Assert.Equal([older.Id, mine.Id], feed.Select(x => x.GetProperty("id").GetGuid()));
        Assert.Equal("carol@remote.example", feed[0].GetProperty("boostedBy").GetProperty("handle").GetString());
        Assert.Empty(remote.Fetched);

        db.BlockedUsers.Add(new BlockedUser { RemoteActorId = Carol });
        await db.SaveChangesAsync();
        feed = JsonArray(await Feed(db, alice).Get(cancellationToken: CancellationToken.None));
        Assert.Equal([mine.Id, older.Id], feed.Select(x => x.GetProperty("id").GetGuid()));
        Assert.Equal(JsonValueKind.Null, feed[1].GetProperty("boostedBy").ValueKind);
    }

    [Theory]
    [InlineData(PostVisibility.Public, null, true)]
    [InlineData(PostVisibility.Unlisted, null, true)]
    [InlineData(PostVisibility.FollowersOnly, null, false)]
    [InlineData(PostVisibility.FollowersOnly, "bob", false)]
    [InlineData(PostVisibility.FollowersOnly, "alice", true)]
    [InlineData(PostVisibility.Private, "bob", false)]
    [InlineData(PostVisibility.Private, "alice", true)]
    public async Task WhoBoostedAPost_IsShownToThoseWhoCanSeeIt(PostVisibility visibility, string? viewer, bool shown)
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var post = AddPost(db, alice, visibility);
        db.AnnounceActivities.Add(new AnnounceActivity { PostId = post.Id, RemoteActorId = Carol, ActivityId = "1" });
        await db.SaveChangesAsync();
        var controller = new ApiImagesController(new PostgresImageRepository(db), null!, TestLikes.For(db), new PostgresAnnounceActivityRepository(db),
            new Viewers(viewer is null ? null : viewer == "bob" ? bob : alice), new NoFollows(), Microsoft.Extensions.Options.Options.Create(new Studiofed.Web.Options.PostOptions()), TestBoosts.For(db), new SubmissionKeys(db))
        {
            ControllerContext = Context()
        };

        var result = await controller.PostShares(post.Id);

        Assert.Equal(shown ? typeof(OkObjectResult) : typeof(NotFoundResult), result.GetType());
        Assert.IsType<NotFoundResult>(await controller.PostShares(Guid.NewGuid()));
    }

    [Fact]
    public async Task SharedInbox_TakesABoostSignedByItsBooster_ButNotOneARelayForwards()
    {
        var (db, _, remote) = New();
        FollowCarol(db);
        remote.Objects[DaveNote] = PhotoNote(Dave, DaveNote).ToJsonString();
        db.RelaySubscriptions.Add(new RelaySubscription { RelayActorId = "https://relay.example/actor", RelayInbox = "https://relay.example/inbox", FollowActivityId = "relay-follow" });
        await db.SaveChangesAsync();

        var relayed = Federation(db, Announce(Carol, DaveNote).GetRawText(), remote);
        relayed.HttpContext.SignedBy("https://relay.example/actor");
        Assert.IsType<AcceptedResult>(await relayed.SharedInbox(CancellationToken.None));
        Assert.Empty(db.RemoteBoosts);

        var signed = Federation(db, Announce(Carol, DaveNote).GetRawText(), remote);
        signed.HttpContext.SignedBy(Carol);
        Assert.IsType<AcceptedResult>(await signed.SharedInbox(CancellationToken.None));
        Assert.Single(db.RemoteBoosts);
    }

    // ---- posts from before a follow ----

    [Fact]
    public async Task Backfill_KeepsRecentPhotoPostsFromTheOutbox_OnceForEachFollowedAccount()
    {
        var db = TestInbox.NewDb();
        var remote = new StubRemoteActors();
        var posts = RemotePostsFor(db, remote);
        FollowCarol(db, outbox: $"{Carol}/outbox");
        var byReference = "https://remote.example/notes/by-reference";
        remote.Objects[$"{Carol}/outbox"] = new JsonObject { ["id"] = $"{Carol}/outbox", ["type"] = "OrderedCollection", ["first"] = $"{Carol}/outbox?page=true" }.ToJsonString();
        remote.Objects[$"{Carol}/outbox?page=true"] = new JsonObject
        {
            ["type"] = "OrderedCollectionPage",
            ["orderedItems"] = new JsonArray(
                CreateOf(Carol, PhotoNote(Carol, "https://remote.example/notes/photo")),
                CreateOf(Carol, PhotoNote(Carol, "https://remote.example/notes/text", images: 0)),
                CreateOf(Carol, PhotoNote(Carol, "https://remote.example/notes/reply", inReplyTo: "https://x.example/1")),
                CreateOf(Dave, PhotoNote(Dave, DaveNote)),
                CreateOf(Carol, JsonValue.Create(byReference)),
                new JsonObject { ["type"] = "Announce", ["actor"] = Carol, ["object"] = DaveNote })
        }.ToJsonString();
        remote.Objects[byReference] = PhotoNote(Carol, byReference).ToJsonString();

        Assert.Equal(1, await posts.BackfillAsync());

        Assert.Equal(["https://remote.example/notes/by-reference", "https://remote.example/notes/photo"], (await db.RemotePosts.Select(x => x.Uri).ToListAsync()).Order());
        Assert.NotNull((await db.RemoteActors.SingleAsync(x => x.Uri == Carol)).OutboxFetchedUtc);
        Assert.DoesNotContain(DaveNote, remote.Fetched);
        Assert.Equal(0, await posts.BackfillAsync());
    }

    [Fact]
    public async Task Backfill_OnlyReadsOutboxesOnTheAccountsOwnServer_AndRunsAgainAfterARefollow()
    {
        var db = TestInbox.NewDb();
        var remote = new StubRemoteActors();
        var posts = RemotePostsFor(db, remote);
        var alice = FollowCarol(db, outbox: "https://elsewhere.example/outbox");

        Assert.Equal(1, await posts.BackfillAsync());
        Assert.DoesNotContain("https://elsewhere.example/outbox", remote.Fetched);

        var carol = await db.RemoteActors.SingleAsync(x => x.Uri == Carol);
        db.RemoteFollows.RemoveRange(db.RemoteFollows);
        await db.SaveChangesAsync();
        await RemotePosts.PruneUnfollowedAsync(db, carol.Id);
        Assert.Null((await db.RemoteActors.AsNoTracking().SingleAsync(x => x.Uri == Carol)).OutboxFetchedUtc);

        Follow(db, alice, carol);
        Assert.Equal(1, await posts.BackfillAsync());
    }

    [Fact]
    public async Task Backfill_ReadsLaterOutboxPages_WhenTheFirstIsAllBoosts()
    {
        var db = TestInbox.NewDb();
        var remote = new StubRemoteActors();
        var posts = RemotePostsFor(db, remote);
        FollowCarol(db, outbox: $"{Carol}/outbox");
        remote.Objects[$"{Carol}/outbox"] = new JsonObject { ["id"] = $"{Carol}/outbox", ["type"] = "OrderedCollection", ["first"] = $"{Carol}/outbox?page=1" }.ToJsonString();
        remote.Objects[$"{Carol}/outbox?page=1"] = new JsonObject
        {
            ["type"] = "OrderedCollectionPage",
            ["next"] = $"{Carol}/outbox?page=2",
            ["orderedItems"] = new JsonArray(new JsonObject { ["type"] = "Announce", ["actor"] = Carol, ["object"] = DaveNote })
        }.ToJsonString();
        remote.Objects[$"{Carol}/outbox?page=2"] = new JsonObject
        {
            ["type"] = "OrderedCollectionPage",
            ["next"] = "https://elsewhere.example/outbox?page=3",
            ["orderedItems"] = new JsonArray(CreateOf(Carol, PhotoNote(Carol, "https://remote.example/notes/older")))
        }.ToJsonString();

        await posts.BackfillAsync();

        Assert.Equal(["https://remote.example/notes/older"], await db.RemotePosts.Select(x => x.Uri).ToListAsync());
        Assert.DoesNotContain("https://elsewhere.example/outbox?page=3", remote.Fetched);
        Assert.DoesNotContain($"{Carol}.atom", remote.Fetched);
    }

    [Fact]
    public async Task Backfill_UsesTheAtomFeed_WhenTheOutboxListsNothing_AsOnPixelfed()
    {
        var db = TestInbox.NewDb();
        var remote = new StubRemoteActors();
        var posts = RemotePostsFor(db, remote);
        FollowCarol(db, outbox: $"{Carol}/outbox");
        remote.Objects[$"{Carol}/outbox"] = new JsonObject { ["id"] = $"{Carol}/outbox", ["type"] = "OrderedCollection", ["totalItems"] = 2 }.ToJsonString();
        var photo = "https://remote.example/p/carol/1";
        remote.Objects[photo] = PhotoNote(Carol, photo).ToJsonString();
        remote.Feeds[$"{Carol}.atom"] = $$"""
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <id>{{Carol}}.atom</id>
              <entry><id>{{photo}}</id></entry>
              <entry><id>{{DaveNote}}</id></entry>
              <entry><id>https://elsewhere.example/p/carol/2</id></entry>
            </feed>
            """;

        await posts.BackfillAsync();

        Assert.Equal([photo], await db.RemotePosts.Select(x => x.Uri).ToListAsync());
        Assert.DoesNotContain("https://elsewhere.example/p/carol/2", remote.Fetched);
    }

    // ---- helpers ----

    // Refuses the next saves of a boost with these Postgres errors, after something else has happened.
    private sealed class RefusedBoosts : SaveChangesInterceptor
    {
        public Queue<(string Code, Func<Task> First)> Next { get; } = new();

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!eventData.Context!.ChangeTracker.Entries<RemoteBoost>().Any(x => x.State == EntityState.Added) || !Next.TryDequeue(out var refusal))
            {
                return result;
            }

            await refusal.First();
            throw new DbUpdateException("refused", new PostgresException("refused", "ERROR", "ERROR", refusal.Code));
        }
    }

    private static (AppDbContext, Boosts, StubRemoteActors) New()
    {
        var db = TestInbox.NewDb();
        var remote = new StubRemoteActors();
        return (db, BoostsFor(db, remote), remote);
    }

    private static LocalUser FollowCarol(AppDbContext db, string? outbox = null)
    {
        var alice = AddUser(db, "alice");
        var carol = AddCarol(db);
        carol.OutboxUrl = outbox;
        Follow(db, alice, carol);
        return alice;
    }

    private static void Follow(AppDbContext db, LocalUser user, RemoteActor actor)
    {
        db.RemoteFollows.Add(new RemoteFollow { LocalUserId = user.Id, RemoteActorId = actor.Id, FollowActivityId = $"{Base}/follows/{Guid.NewGuid():N}", State = RemoteFollowState.Accepted });
        db.SaveChanges();
    }

    private static RemoteActor AddActor(AppDbContext db, string uri, string username, string domain)
    {
        var actor = new RemoteActor { Uri = uri, Username = username, Domain = domain, DisplayName = username, Inbox = $"{uri}/inbox" };
        db.RemoteActors.Add(actor);
        db.SaveChanges();
        return actor;
    }

    private static JsonElement Announce(string actor, string objectUri, string? id = null, DateTimeOffset? published = null)
    {
        var announce = new JsonObject
        {
            ["id"] = id ?? $"{actor}/statuses/{Guid.NewGuid():N}/activity",
            ["type"] = "Announce",
            ["actor"] = actor,
            ["published"] = (published ?? DateTimeOffset.UtcNow.AddMinutes(-1)).ToString("O"),
            ["to"] = new JsonArray(Public),
            ["cc"] = new JsonArray($"{actor}/followers"),
            ["object"] = objectUri
        };
        return JsonSerializer.SerializeToElement(announce);
    }

    private static JsonObject CreateOf(string actor, JsonNode obj) => new()
    {
        ["id"] = $"{actor}/activities/{Guid.NewGuid():N}",
        ["type"] = "Create",
        ["actor"] = actor,
        ["object"] = obj
    };

    private static JsonObject PhotoNote(string author, string id, int images = 1, string[]? to = null, string? inReplyTo = null)
    {
        var attachments = new JsonArray();
        for (var i = 0; i < images; i++)
        {
            attachments.Add(new JsonObject { ["type"] = "Document", ["mediaType"] = "image/jpeg", ["url"] = $"https://media.example/{i}.jpg" });
        }

        return new JsonObject
        {
            ["id"] = id,
            ["type"] = "Note",
            ["attributedTo"] = author,
            ["content"] = "<p>Sunset</p>",
            ["published"] = DateTimeOffset.UtcNow.AddHours(-1).ToString("O"),
            ["to"] = new JsonArray([.. (to ?? [Public]).Select(x => (JsonNode?)x)]),
            ["inReplyTo"] = inReplyTo,
            ["attachment"] = attachments
        };
    }

    private static ApiFeedController Feed(AppDbContext db, LocalUser viewer)
        => new(db, new Viewers(viewer), TestLikes.For(db), TestBoosts.For(db)) { ControllerContext = Context() };
}
