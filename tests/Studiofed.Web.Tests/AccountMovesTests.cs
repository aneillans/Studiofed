using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Studiofed.Web.Data;
using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

public sealed class AccountMovesTests
{
    private const string NewHome = "https://new.example/users/alice";

    [Fact]
    public async Task AddAlias_StoresTheOtherAccountsId_AndTellsFollowers()
    {
        var kit = new Kit();
        var alice = kit.User("alice");

        Assert.Null(await kit.Moves.AddAliasAsync(Request(), alice.Id, "@alice@old.example"));
        Assert.Equal("That's this account.", await kit.Moves.AddAliasAsync(Request(), alice.Id, $"{Base}/users/alice"));

        var stored = kit.Db.LocalUsers.AsNoTracking().Single(x => x.Id == alice.Id);
        Assert.Equal(["https://old.example/users/alice"], stored.AlsoKnownAs);
        Assert.Single(kit.Db.FederatedActivities.Where(x => x.Type == "ProfileUpdateFanout"));

        var actor = JsonSerializer.SerializeToElement(new ActivityPubService(InteractionKit.Options()).BuildActor(Request(), stored));
        Assert.Equal("https://old.example/users/alice", actor.GetProperty("alsoKnownAs")[0].GetString());
        Assert.False(actor.TryGetProperty("movedTo", out _));

        await kit.Moves.RemoveAliasAsync(Request(), alice.Id, "https://old.example/users/alice");
        Assert.Empty(kit.Db.LocalUsers.AsNoTracking().Single(x => x.Id == alice.Id).AlsoKnownAs);
    }

    [Fact]
    public async Task Move_NeedsThePassword_AndTheNewAccountToListThisOne()
    {
        var kit = new Kit();
        var alice = kit.User("alice", password: "correct horse battery");

        Assert.Equal("Current password is incorrect.", await kit.Moves.MoveAsync(Request(), alice.Id, "@alice@new.example", "wrong"));
        var error = await kit.Moves.MoveAsync(Request(), alice.Id, "@alice@new.example", "correct horse battery");
        Assert.StartsWith("That account doesn't list this one as an alias yet.", error);
        Assert.Null(kit.Db.LocalUsers.AsNoTracking().Single(x => x.Id == alice.Id).MovedToUri);
        Assert.Empty(kit.Db.FederatedActivities);
    }

    [Fact]
    public async Task Move_WithAPasswordResetMeanwhile_IsRefused()
    {
        var kit = new Kit();
        var alice = kit.User("alice", password: "correct horse battery");
        kit.Remote.Aliases[NewHome] = [$"{Base}/users/alice"];
        // Another request resets it after this one has read the account.
        await using (var other = new AppDbContext(kit.Options))
        {
            (await other.LocalUsers.SingleAsync(x => x.Id == alice.Id)).PasswordHash = Passwords.Hash("a-brand-new-password");
            await other.SaveChangesAsync();
        }

        Assert.Equal("Current password is incorrect.", await kit.Moves.MoveAsync(Request(), alice.Id, "@alice@new.example", "correct horse battery"));

        Assert.Null(kit.Db.LocalUsers.AsNoTracking().Single(x => x.Id == alice.Id).MovedToUri);
        Assert.Empty(kit.Db.FederatedActivities);
    }

    [Fact]
    public async Task Move_CountsWrongPasswords()
    {
        var kit = new Kit();
        var alice = kit.User("alice", password: "correct horse battery");
        for (var i = 0; i < PasswordChecks.MaxFailures; i++)
        {
            Assert.Equal("Current password is incorrect.", await kit.Moves.MoveAsync(Request(), alice.Id, "@alice@new.example", "wrong"));
        }

        Assert.Equal(PasswordChecks.TooMany, await kit.Moves.MoveAsync(Request(), alice.Id, "@alice@new.example", "correct horse battery"));
    }

    [Fact]
    public async Task Move_RedirectsTheActor_SendsMoveToFollowersAndRelays_AndMovesLocalFollowers()
    {
        var kit = new Kit(relays: ["https://relay.example/inbox"]);
        var alice = kit.User("alice", password: "correct horse battery");
        var bob = kit.User("bob");
        AddRemoteFollower(kit.Db, alice, Carol);
        kit.LocalFollow(bob, alice);
        kit.Remote.Aliases[NewHome] = [$"{Base}/users/alice"];

        Assert.Null(await kit.Moves.MoveAsync(Request(), alice.Id, "@alice@new.example", "correct horse battery"));

        var moved = kit.Db.LocalUsers.AsNoTracking().Single(x => x.Id == alice.Id);
        Assert.Equal(NewHome, moved.MovedToUri);
        var actor = JsonSerializer.SerializeToElement(new ActivityPubService(InteractionKit.Options()).BuildActor(Request(), moved));
        Assert.Equal(NewHome, actor.GetProperty("movedTo").GetString());

        var moves = kit.Db.FederatedActivities.Where(x => x.Type == "Move").ToList();
        Assert.Equal(["https://relay.example/inbox", $"{Carol}/inbox"], moves.Select(x => x.DestinationInbox).Order());
        var move = JsonDocument.Parse(moves[0].PayloadJson).RootElement;
        Assert.Equal($"{Base}/users/alice", move.GetProperty("actor").GetString());
        Assert.Equal($"{Base}/users/alice", move.GetProperty("object").GetString());
        Assert.Equal(NewHome, move.GetProperty("target").GetString());
        Assert.Single(kit.Db.FederatedActivities.Where(x => x.Type == "ProfileUpdateFanout"));

        // Bob, here, now asks to follow the new account and no longer follows the old one.
        Assert.False(kit.Db.FollowRequests.Any(x => x.LocalUserId == alice.Id && x.FollowerUserId == bob.Id));
        var follow = kit.Db.RemoteFollows.Include(x => x.RemoteActor).Single(x => x.LocalUserId == bob.Id);
        Assert.Equal(NewHome, follow.RemoteActor!.Uri);
        Assert.Contains(kit.Db.FederatedActivities, x => x.Type == "Follow" && x.DestinationInbox == $"{NewHome}/inbox");

        // Only once a month, as on Mastodon.
        kit.Remote.Aliases["https://other.example/users/alice"] = [$"{Base}/users/alice"];
        Assert.StartsWith("You moved recently.", await kit.Moves.MoveAsync(Request(), alice.Id, "@alice@other.example", "correct horse battery"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Move_ThatFailsForAFollowerHere_MovesTheRest_AndThemWhenItsMadeAgain(bool here)
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var people = new[] { "bob", "dan", "eve" }.Select(x => kit.User(x)).ToList();
        people.ForEach(x => kit.LocalFollow(x, alice));
        AddRemoteFollower(kit.Db, alice, Carol);
        var target = here ? "@alice2" : "@alice@new.example";
        if (here)
        {
            kit.User("alice2").AlsoKnownAs = [$"{Base}/users/alice"];
        }

        kit.Db.SaveChanges();
        kit.Remote.Aliases[NewHome] = [$"{Base}/users/alice"];
        kit.Remote.Aliases["https://third.example/users/alice"] = [$"{Base}/users/alice"];

        // Dan's new follow can't be saved.
        kit.Saves.Refuse = x => x is RemoteFollow follow && follow.LocalUserId == people[1].Id
            || x is FollowRequest request && request.FollowerUserId == people[1].Id && request.LocalUserId != alice.Id;
        Assert.Contains("1 person here", await kit.Moves.MoveAsync(Request(), alice.Id, target, null));
        Assert.Equal([people[1].Id], Left());
        Assert.Equal(1, (await kit.Moves.StateAsync(Request(), alice.Id))!.FollowersLeft);

        // The same move, and no other, carries on.
        Assert.StartsWith("You moved recently", await kit.Moves.MoveAsync(Request(), alice.Id, "@alice@third.example", null));
        kit.Saves.Refuse = null;
        Assert.Null(await kit.Moves.MoveAsync(Request(), alice.Id, target, null));
        Assert.Empty(Left());
        Assert.Equal(0, (await kit.Moves.StateAsync(Request(), alice.Id))!.FollowersLeft);
        Assert.Equal(3, here
            ? kit.Db.FollowRequests.AsNoTracking().Count(x => x.LocalUser!.Username == "alice2" && x.Approved)
            : kit.Db.RemoteFollows.AsNoTracking().Count(x => x.RemoteActor!.Uri == NewHome));
        // Followers elsewhere were told once.
        Assert.Single(kit.Db.FederatedActivities.AsNoTracking().Where(x => x.Type == "Move"));

        // Someone who follows the old account after that wasn't left behind.
        kit.LocalFollow(kit.User("fay"), alice);
        Assert.Equal(0, (await kit.Moves.StateAsync(Request(), alice.Id))!.FollowersLeft);
        Assert.Equal("This account has already moved there.", await kit.Moves.MoveAsync(Request(), alice.Id, target, null));
        Assert.Single(Left());

        Guid[] Left() => [.. kit.Db.FollowRequests.AsNoTracking().Where(x => x.LocalUserId == alice.Id && x.FollowerUserId != null).Select(x => x.FollowerUserId!.Value)];
    }

    [Fact]
    public async Task Move_CountsAFollowerWhoseFollowCouldntBeRead()
    {
        var reads = new FailingReads();
        var kit = new Kit(reads: reads);
        var alice = kit.User("alice");
        var bob = kit.User("bob");
        kit.LocalFollow(bob, alice);
        kit.Remote.Aliases[NewHome] = [$"{Base}/users/alice"];
        kit.Db.ChangeTracker.Clear();

        reads.Refuse = x => x is FollowRequest;
        Assert.Contains("1 person here", await kit.Moves.MoveAsync(Request(), alice.Id, "@alice@new.example", null));

        reads.Refuse = null;
        Assert.Equal(1, (await kit.Moves.StateAsync(Request(), alice.Id))!.FollowersLeft);
    }

    [Fact]
    public async Task Move_ToAnAccountHere_MovesFollowersAtOnce_EvenToALockedAccount()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var newAlice = kit.User("alice2");
        newAlice.AutoApproveFollows = false;
        newAlice.AlsoKnownAs = [$"{Base}/users/alice"];
        kit.Db.SaveChanges();
        var bob = kit.User("bob");
        kit.LocalFollow(bob, alice);

        Assert.Null(await kit.Moves.MoveAsync(Request(), alice.Id, "@alice2", null));

        Assert.Equal($"{Base}/users/alice2", kit.Db.LocalUsers.AsNoTracking().Single(x => x.Id == alice.Id).MovedToUri);
        var follow = kit.Db.FollowRequests.Single(x => x.FollowerUserId == bob.Id);
        Assert.Equal(newAlice.Id, follow.LocalUserId);
        Assert.True(follow.Approved);
    }

    [Fact]
    public async Task CancelMove_ClearsTheRedirect_AndTellsFollowers()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        alice.MovedToUri = NewHome;
        kit.Db.SaveChanges();

        await kit.Moves.CancelMoveAsync(Request(), alice.Id);

        Assert.Null(kit.Db.LocalUsers.AsNoTracking().Single(x => x.Id == alice.Id).MovedToUri);
        Assert.Single(kit.Db.FederatedActivities.Where(x => x.Type == "ProfileUpdateFanout"));
    }

    [Fact]
    public async Task IncomingMove_MovesPeopleHereToTheNewAccount_WhenItListsTheOldOne()
    {
        var kit = new Kit();
        var bob = kit.User("bob");
        var carol = AddCarol(kit.Db);
        kit.Db.RemoteFollows.Add(new RemoteFollow { LocalUserId = bob.Id, RemoteActorId = carol.Id, FollowActivityId = "https://studiofed.example/users/bob#follows/1", State = RemoteFollowState.Accepted });
        kit.Db.SaveChanges();
        const string target = "https://new.example/users/carol";
        kit.Remote.Aliases[target] = [Carol];

        await kit.Moves.HandleAsync(Request(), MoveActivity(Carol, target));

        Assert.Equal(target, kit.Db.RemoteActors.AsNoTracking().Single(x => x.Uri == Carol).MovedToUri);
        var follow = kit.Db.RemoteFollows.Include(x => x.RemoteActor).Single(x => x.LocalUserId == bob.Id);
        Assert.Equal(target, follow.RemoteActor!.Uri);
        Assert.Contains(kit.Db.FederatedActivities, x => x.Type == "Follow" && x.DestinationInbox == $"{target}/inbox");
        Assert.Contains(kit.Db.FederatedActivities, x => x.Type == "Undo" && x.DestinationInbox == $"{Carol}/inbox");
    }

    [Fact]
    public async Task IncomingMove_IsIgnored_WithoutTheAlias_AndWithinTheCooldown()
    {
        var kit = new Kit();
        var bob = kit.User("bob");
        var carol = AddCarol(kit.Db);
        kit.Db.RemoteFollows.Add(new RemoteFollow { LocalUserId = bob.Id, RemoteActorId = carol.Id, FollowActivityId = "https://studiofed.example/users/bob#follows/1", State = RemoteFollowState.Accepted });
        kit.Db.SaveChanges();

        // The target doesn't claim Carol: nothing moves.
        await kit.Moves.HandleAsync(Request(), MoveActivity(Carol, "https://evil.example/users/mallory"));
        Assert.Equal(Carol, kit.Db.RemoteFollows.Include(x => x.RemoteActor).Single().RemoteActor!.Uri);

        // A genuine move is acted on, and another within a week is not.
        kit.Remote.Aliases["https://new.example/users/carol"] = [Carol];
        kit.Remote.Aliases["https://third.example/users/carol"] = [Carol];
        await kit.Moves.HandleAsync(Request(), MoveActivity(Carol, "https://new.example/users/carol"));
        await kit.Moves.HandleAsync(Request(), MoveActivity(Carol, "https://third.example/users/carol"));
        Assert.Equal("https://new.example/users/carol", kit.Db.RemoteActors.AsNoTracking().Single(x => x.Uri == Carol).MovedToUri);
        Assert.DoesNotContain(kit.Db.RemoteFollows.Include(x => x.RemoteActor), x => x.RemoteActor!.Uri == "https://third.example/users/carol");

    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncomingMove_ThatFailsForSomeone_MovesTheRest_AndThemWhenItsSentAgain(bool here)
    {
        var kit = new Kit();
        var carol = AddCarol(kit.Db);
        var people = new[] { "bob", "dan", "eve" }.Select(x => kit.User(x)).ToList();
        foreach (var person in people)
        {
            kit.Db.RemoteFollows.Add(new RemoteFollow { LocalUserId = person.Id, RemoteActorId = carol.Id, FollowActivityId = $"https://studiofed.example/users/{person.Username}#follows/1", State = RemoteFollowState.Accepted });
        }

        var target = here ? $"{Base}/users/carol" : "https://new.example/users/carol";
        if (here)
        {
            kit.User("carol").AlsoKnownAs = [Carol];
        }

        kit.Remote.Aliases[target] = [Carol];
        kit.Remote.Aliases["https://third.example/users/carol"] = [Carol];
        kit.Db.SaveChanges();

        // Dan's new follow can't be saved.
        kit.Saves.Refuse = x => x is RemoteFollow follow && follow.LocalUserId == people[1].Id || x is FollowRequest request && request.FollowerUserId == people[1].Id;
        await Assert.ThrowsAsync<AggregateException>(() => kit.Moves.HandleAsync(Request(), MoveActivity(Carol, target)));
        Assert.Equal([people[1].Id], kit.Db.RemoteFollows.AsNoTracking().Where(x => x.RemoteActor!.Uri == Carol).Select(x => x.LocalUserId));
        Assert.Equal(2, Moved());

        kit.Saves.Refuse = null;
        await kit.Moves.HandleAsync(Request(), MoveActivity(Carol, target));
        Assert.Empty(kit.Db.RemoteFollows.AsNoTracking().Where(x => x.RemoteActor!.Uri == Carol));
        Assert.Equal(3, Moved());

        // Handled now, so another one waits for the cooldown.
        await kit.Moves.HandleAsync(Request(), MoveActivity(Carol, "https://third.example/users/carol"));
        Assert.Equal(target, kit.Db.RemoteActors.AsNoTracking().Single(x => x.Uri == Carol).MovedToUri);

        int Moved() => here
            ? kit.Db.FollowRequests.AsNoTracking().Count(x => x.LocalUser!.Username == "carol" && x.Approved)
            : kit.Db.RemoteFollows.AsNoTracking().Count(x => x.RemoteActor!.Uri == target);
    }

    [Fact]
    public async Task IncomingMove_IsToBeSentAgain_WhileAnotherOfTheSameAccountIsHandled()
    {
        var kit = new Kit();
        var bob = kit.User("bob");
        var carol = AddCarol(kit.Db);
        kit.Db.RemoteFollows.Add(new RemoteFollow { LocalUserId = bob.Id, RemoteActorId = carol.Id, FollowActivityId = "https://studiofed.example/users/bob#follows/1", State = RemoteFollowState.Accepted });
        kit.Db.SaveChanges();
        const string target = "https://new.example/users/carol";
        kit.Remote.Aliases[target] = [Carol];

        await using (await kit.Lock.AcquireAsync($"move:{Carol}"))
        {
            Assert.False(await kit.Moves.HandleAsync(Request(), MoveActivity(Carol, target)));

            // Which its sender is told, whichever inbox it used.
            foreach (var shared in new[] { true, false })
            {
                var controller = Federation(kit.Db, MoveActivity(Carol, target).GetRawText(), moves: kit.Moves);
                controller.HttpContext.SignedBy(Carol);
                var result = shared ? await controller.SharedInbox(CancellationToken.None) : await controller.Inbox("bob", CancellationToken.None);
                Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.IsType<StatusCodeResult>(result).StatusCode);
            }
        }

        Assert.Null(kit.Db.RemoteActors.AsNoTracking().Single(x => x.Uri == Carol).MovedToUri);
        Assert.Equal(carol.Id, kit.Db.RemoteFollows.AsNoTracking().Single().RemoteActorId);

        Assert.True(await kit.Moves.HandleAsync(Request(), MoveActivity(Carol, target)));
        Assert.Equal(target, kit.Db.RemoteActors.AsNoTracking().Single(x => x.Uri == Carol).MovedToUri);
    }

    [Theory]
    [InlineData("fetching")]
    [InlineData("moving")]
    public async Task IncomingMove_MovesEveryone_WhenTheAccountsRowIsReplacedMeanwhile(string when)
    {
        var kit = new Kit();
        var (bob, dan) = (kit.User("bob"), kit.User("dan"));
        var carol = AddCarol(kit.Db);
        // Kept under an older id, with a follower of its own.
        var older = new RemoteActor { Uri = "https://remote.example/users/carol-old", Username = "carol", Domain = "remote.example", Inbox = $"{Carol}/inbox" };
        kit.Db.AddRange(older,
            new RemoteFollow { LocalUserId = bob.Id, RemoteActorId = carol.Id, FollowActivityId = "f1", State = RemoteFollowState.Accepted },
            new RemoteFollow { LocalUserId = dan.Id, RemoteActorId = older.Id, FollowActivityId = "f2", State = RemoteFollowState.Accepted });
        kit.Db.SaveChanges();
        const string target = "https://new.example/users/carol";
        kit.Remote.Aliases[target] = [Carol];

        // The older row takes the id, and the followers, of the one it replaces.
        var done = false;
        void Replace()
        {
            if (done)
            {
                return;
            }

            done = true;
            using var db = new AppDbContext(kit.Options);
            foreach (var follow in db.RemoteFollows.Where(x => x.RemoteActorId == carol.Id))
            {
                follow.RemoteActorId = older.Id;
            }

            db.SaveChanges();
            db.RemoteActors.Remove(db.RemoteActors.Single(x => x.Id == carol.Id));
            db.SaveChanges();
            db.RemoteActors.Single(x => x.Id == older.Id).Uri = Carol;
            db.SaveChanges();
        }

        if (when == "fetching")
        {
            kit.Remote.Fetching = Replace;
        }
        else
        {
            // Bob is following the new account by now.
            kit.Saves.Refuse = x =>
            {
                if (x is RemoteFollow { FollowActivityId: not "f1" and not "f2" })
                {
                    Replace();
                }

                return false;
            };
        }

        if (!await kit.Moves.HandleAsync(Request(), MoveActivity(Carol, target)))
        {
            Assert.Equal("moving", when);
            Assert.True(await kit.Moves.HandleAsync(Request(), MoveActivity(Carol, target)));
        }

        Assert.True(done);
        Assert.Equal([target, target], kit.Db.RemoteFollows.AsNoTracking().Select(x => x.RemoteActor!.Uri));
        Assert.NotNull(kit.Db.RemoteActors.AsNoTracking().Single(x => x.Uri == Carol).MoveHandledUtc);
    }

    [Fact]
    public void RemoteActors_ReadAliasesAndMovedTo()
    {
        var json = JsonDocument.Parse("""
            {"id":"https://old.example/users/carol","type":"Person","inbox":"https://old.example/users/carol/inbox",
             "alsoKnownAs":["https://older.example/users/carol",{"id":"https://oldest.example/users/carol"},"not a url"],
             "movedTo":"https://new.example/users/carol"}
            """);
        var actor = RemoteActors.Parse(json.RootElement, new Uri("https://old.example/users/carol"))!;
        Assert.Equal(["https://older.example/users/carol", "https://oldest.example/users/carol"], actor.AlsoKnownAs);
        Assert.Equal("https://new.example/users/carol", actor.MovedToUri);
    }

    [Theory]
    [InlineData("POST", "/api/images", true)]
    [InlineData("POST", "/api/follows", true)]
    [InlineData("GET", "/api/feed", false)]
    [InlineData("DELETE", "/api/profile/move", false)]
    [InlineData("POST", "/api/auth/logout", false)]
    public async Task MovedAccounts_AreReadOnly(string method, string path, bool refused)
    {
        var filter = new MovedAccountFilter(new FixedUser(new AuthUser(Guid.NewGuid(), "alice", null, UserRole.User, null, MovedToUri: NewHome)));
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Path = path;
        http.Request.Headers.Authorization = "Bearer token";
        var context = new ActionExecutingContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), [], new Dictionary<string, object?>(), controller: new object());
        var ran = false;

        await filter.OnActionExecutionAsync(context, () =>
        {
            ran = true;
            return Task.FromResult(new ActionExecutedContext(context, [], controller: new object()));
        });

        Assert.Equal(!refused, ran);
        Assert.Equal(refused ? 403 : null, (context.Result as ObjectResult)?.StatusCode);
    }

    private static JsonElement MoveActivity(string actor, string target)
        => JsonSerializer.SerializeToElement(new { id = $"{actor}#moves/1", type = "Move", actor, @object = actor, target });

    private sealed class Kit
    {
        public AppDbContext Db { get; }
        public DbContextOptions<AppDbContext> Options { get; }
        public FailingSaves Saves { get; } = new();
        public LocalClusterLock Lock { get; } = new();
        public AliasedRemoteActors Remote { get; }
        public AccountMoves Moves { get; }

        public Kit(IReadOnlyList<string>? relays = null, FailingReads? reads = null)
        {
            Options = reads is null ? TestInbox.NewOptions(Saves) : new DbContextOptionsBuilder<AppDbContext>(TestInbox.NewOptions(Saves)).AddInterceptors(reads).Options;
            Db = new AppDbContext(Options);
            Remote = new AliasedRemoteActors(Db);
            var follows = new Follows(Db, Remote, new ActivityPubService(InteractionKit.Options()), new PostgresActivityRepository(Db), new PublicUrls(InteractionKit.Options()));
            Moves = new AccountMoves(Db, follows, Remote, new Relays(relays ?? []), new PublicUrls(InteractionKit.Options()), Lock,
                Microsoft.Extensions.Options.Options.Create(new AccountOptions()), NullLogger<AccountMoves>.Instance);
        }

        public LocalUser User(string username, string? password = null)
        {
            var user = new LocalUser { Username = username, AutoApproveFollows = true, PasswordHash = password is null ? null : Passwords.Hash(password) };
            Db.LocalUsers.Add(user);
            Db.SaveChanges();
            return user;
        }

        public void LocalFollow(LocalUser follower, LocalUser followed)
        {
            Db.FollowRequests.Add(new FollowRequest
            {
                LocalUserId = followed.Id,
                FollowerUserId = follower.Id,
                RemoteActorId = $"{Base}/users/{follower.Username}",
                RemoteInbox = string.Empty,
                ActivityId = $"local-follow:{Guid.NewGuid():N}",
                Approved = true
            });
            Db.SaveChanges();
        }
    }

    /// <summary>Every URL is an actor (inbox: the URL plus /inbox), stored as it's fetched, with the aliases given here.</summary>
    private sealed class AliasedRemoteActors(AppDbContext db) : IRemoteActors
    {
        public Dictionary<string, List<string>> Aliases { get; } = [];
        public Action? Fetching { get; set; }

        public Task<RemoteActor?> ResolveHandleAsync(string username, string domain, CancellationToken cancellationToken = default)
            => GetAsync($"https://{domain}/users/{username}", false, cancellationToken);

        public async Task<RemoteActor?> GetAsync(string actorUri, bool refresh = false, CancellationToken cancellationToken = default)
        {
            if (!Uri.TryCreate(actorUri, UriKind.Absolute, out var uri))
            {
                return null;
            }

            Fetching?.Invoke();
            var actor = await db.RemoteActors.FirstOrDefaultAsync(x => x.Uri == actorUri, cancellationToken);
            if (actor is null)
            {
                actor = new RemoteActor { Uri = actorUri, Username = uri.Segments[^1].Trim('/'), Domain = uri.Authority, Inbox = $"{actorUri}/inbox" };
                db.RemoteActors.Add(actor);
            }

            actor.AlsoKnownAs = Aliases.GetValueOrDefault(actorUri) ?? [];
            await db.SaveChangesAsync(cancellationToken);
            return actor;
        }

        public Task<RemoteActor?> GetByKeyIdAsync(string keyId, bool refresh = false, CancellationToken cancellationToken = default)
            => Task.FromResult<RemoteActor?>(null);

        public Task<JsonDocument?> FetchObjectAsync(string uri, CancellationToken cancellationToken = default)
            => Task.FromResult<JsonDocument?>(null);
    }

    private sealed class Relays(IReadOnlyList<string> inboxes) : IRelayService
    {
        public object BuildRelayActor(HttpRequest request, string? publicKeyPem) => new { };
        public Task ProcessRelayInboxAsync(HttpRequest request, string payloadJson, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> ListRelayInboxesAsync(CancellationToken cancellationToken = default) => Task.FromResult(inboxes);
        public Task<IReadOnlyList<RelaySubscription>> ListSubscriptionsAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RelaySubscription>>([]);
    }

    private sealed class FixedUser(AuthUser user) : IAuthService
    {
        public Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default) => Task.FromResult<AuthUser?>(user);
        public Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
