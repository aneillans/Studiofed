using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Studiofed.Web.Commands;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

public sealed class RefreshRemoteProfilesTests
{
    [Fact]
    public async Task Account_GetsItsNewNameAndEmoji()
    {
        var kit = new Kit();
        kit.Store("Nev", "red.example");
        kit.Store("other", "red.example");
        kit.Http.Serve("Nev", "red.example", "Nev :owo:", "owo");

        Assert.Equal(0, await kit.RunAsync("--account", "@nev@RED.example"));

        Assert.Equal("Nev :owo:", (await kit.ActorAsync("Nev")).DisplayName);
        Assert.Equal("Old name", (await kit.ActorAsync("other")).DisplayName);
        Assert.Equal(["https://red.example/users/Nev"], kit.Http.Requested);
        await using var db = kit.NewDb();
        var emoji = await db.CustomEmojis.SingleAsync();
        Assert.Equal(("owo", "red.example"), (emoji.Shortcode, emoji.Domain));
        Assert.NotNull(emoji.FetchDueUtc);
    }

    [Fact]
    public async Task Domain_RefreshesOnlyThatServersAccounts()
    {
        var kit = new Kit();
        kit.Store("a", "red.example");
        kit.Store("b", "red.example");
        kit.Store("c", "blue.example");
        kit.Http.Serve("a", "red.example", "A");
        kit.Http.Serve("b", "red.example", "B");

        Assert.Equal(0, await kit.RunAsync("--domain", "red.example"));

        Assert.Equal(["https://red.example/users/a", "https://red.example/users/b"], kit.Http.Requested);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task All_KeepsGoingPastAFailure_AndLeavesThatAccountAsItWas(HttpStatusCode status)
    {
        var kit = new Kit();
        kit.Store("failing", "red.example");
        kit.Store("here", "red.example");
        kit.Store("c", "blue.example");
        kit.Http.Refuse("failing", "red.example", status);
        kit.Http.Serve("here", "red.example", "Here");
        kit.Http.Serve("c", "blue.example", "C");

        Assert.Equal(1, await kit.RunAsync("--all"));

        Assert.Equal("Old name", (await kit.ActorAsync("failing")).DisplayName);
        Assert.Equal("Here", (await kit.ActorAsync("here")).DisplayName);
        Assert.Equal("C", (await kit.ActorAsync("c")).DisplayName);
    }

    [Fact]
    public async Task AnAccountItsServerSaysIsGone_IsRemovedWithEverythingOfTheirs()
    {
        const string gone = "https://red.example/users/gone";
        const string here = "https://red.example/users/here";
        var kit = new Kit();
        kit.Store("gone", "red.example");
        kit.Store("here", "red.example");
        kit.Http.Refuse("gone", "red.example", HttpStatusCode.Gone);
        kit.Http.Serve("here", "red.example", "Here");
        await using (var db = kit.NewDb())
        {
            var user = new LocalUser { Username = "alice" };
            var post = new ImagePost { OwnerId = user.Id };
            db.AddRange(user, post);
            foreach (var uri in new[] { gone, here })
            {
                var actor = await db.RemoteActors.SingleAsync(x => x.Uri == uri);
                var theirs = new RemotePost { Uri = $"{uri}/1", RemoteActorId = actor.Id, RelayedUtc = DateTimeOffset.UtcNow };
                db.AddRange(
                    theirs,
                    new RemoteFollow { LocalUserId = user.Id, RemoteActorId = actor.Id, State = RemoteFollowState.Accepted },
                    new FollowRequest { LocalUserId = user.Id, RemoteActorId = uri, Approved = true },
                    new Comment { PostId = post.Id, RemoteActorId = uri, Uri = $"{uri}/c" },
                    new LikeActivity { PostId = post.Id, RemoteActorId = uri },
                    new AnnounceActivity { PostId = post.Id, RemoteActorId = uri },
                    new RemoteBoost { RemotePostId = theirs.Id, BoosterId = actor.Id, ActivityId = $"{uri}/b" });
            }

            db.BlockedUsers.Add(new BlockedUser { RemoteActorId = gone });
            db.ModerationReports.Add(new ModerationReport { TargetActorId = gone });
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await kit.RunAsync("--all"));

        await using var after = kit.NewDb();
        var left = await after.RemoteActors.SingleAsync();
        Assert.Equal(here, left.Uri);
        Assert.Equal($"{here}/1", (await after.RemotePosts.SingleAsync()).Uri);
        Assert.Equal(left.Id, (await after.RemoteFollows.IgnoreQueryFilters().SingleAsync()).RemoteActorId);
        Assert.Equal(left.Id, (await after.RemoteBoosts.SingleAsync()).BoosterId);
        Assert.Equal(here, (await after.FollowRequests.IgnoreQueryFilters().SingleAsync()).RemoteActorId);
        Assert.Equal(here, (await after.Comments.IgnoreQueryFilters().SingleAsync()).RemoteActorId);
        Assert.Equal(here, (await after.LikeActivities.IgnoreQueryFilters().SingleAsync()).RemoteActorId);
        Assert.Equal(here, (await after.AnnounceActivities.IgnoreQueryFilters().SingleAsync()).RemoteActorId);
        Assert.Equal(gone, (await after.BlockedUsers.SingleAsync()).RemoteActorId);
        Assert.Equal(gone, (await after.ModerationReports.SingleAsync()).TargetActorId);
    }

    [Theory]
    [InlineData(HttpStatusCode.Gone, false)]
    [InlineData(HttpStatusCode.NotFound, true)]
    public async Task LookingUpAStoredHandle_RemovesTheAccount_OnlyWhenItsGone(HttpStatusCode status, bool kept)
    {
        var kit = new Kit();
        kit.Store("a", "red.example", DateTimeOffset.UtcNow.AddDays(-2));
        kit.Http.Refuse("a", "red.example", status);

        // WebFinger answers 404 here either way.
        Assert.Equal(kept, await kit.ResolveAsync("a", "red.example") is not null);

        await using var db = kit.NewDb();
        Assert.Equal(kept, await db.RemoteActors.AnyAsync());
    }

    [Fact]
    public async Task SuspendedServers_ArentAsked()
    {
        var kit = new Kit();
        kit.Store("a", "sub.bad.example");
        await using (var db = kit.NewDb())
        {
            db.BlockedDomains.Add(new BlockedDomain { Domain = "bad.example", Severity = DomainBlockSeverity.Suspend });
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await kit.RunAsync("--all"));

        Assert.Empty(kit.Http.Requested);
    }

    [Fact]
    public async Task DryRun_FetchesNothing()
    {
        var kit = new Kit();
        kit.Store("a", "red.example");

        Assert.Equal(0, await kit.RunAsync("--all", "--dry-run"));

        Assert.Empty(kit.Http.Requested);
    }

    [Theory]
    [InlineData("--account", "nobody@red.example")]
    [InlineData("--domain", "blue.example")]
    public async Task SomethingNotStoredHere_Exits1(string option, string value)
    {
        var kit = new Kit();
        kit.Store("a", "red.example");

        Assert.Equal(1, await kit.RunAsync(option, value));

        Assert.Empty(kit.Http.Requested);
    }

    [Theory]
    [InlineData]
    [InlineData("--dry-run")]
    [InlineData("--account")]
    [InlineData("--nope")]
    [InlineData("--all", "--domain", "red.example")]
    public async Task BadOptions_Exit2(params string[] args)
        => Assert.Equal(2, await new Kit().RunAsync(args));

    // ---- prune-remote-account ----

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task Prune_RemovesOnlyTheNamedAccount_WhenItsServerNoLongerHasIt(HttpStatusCode status)
    {
        var kit = new Kit();
        kit.Store("Bob", "red.example");
        kit.Store("ann", "red.example");
        kit.Http.Refuse("Bob", "red.example", status);
        await using (var before = kit.NewDb())
        {
            var bob = await before.RemoteActors.SingleAsync(x => x.Username == "Bob");
            before.AddRange(
                new RemotePost { Uri = $"{bob.Uri}/1", RemoteActorId = bob.Id },
                new BlockedUser { RemoteActorId = bob.Uri });
            await before.SaveChangesAsync();
        }

        Assert.Equal(0, await kit.PruneAsync("--account", "@bob@RED.example"));

        await using var db = kit.NewDb();
        Assert.Equal("ann", (await db.RemoteActors.SingleAsync()).Username);
        Assert.Empty(await db.RemotePosts.ToListAsync());
        Assert.Single(await db.BlockedUsers.ToListAsync());
        Assert.Equal(["https://red.example/users/Bob"], kit.Http.Requested);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task Prune_KeepsAnAccount_ItsServerDoesntSayIsGone(HttpStatusCode status)
    {
        var kit = new Kit();
        kit.Store("bob", "red.example");
        kit.Store("ann", "red.example");
        if (status == HttpStatusCode.OK)
        {
            kit.Http.Serve("bob", "red.example", "Bob");
        }
        else
        {
            kit.Http.Refuse("bob", "red.example", status);
        }

        // Ann is gone, and still removed.
        Assert.Equal(1, await kit.PruneAsync("--account", "bob@red.example", "--account", "ann@red.example"));

        await using var db = kit.NewDb();
        Assert.Equal("bob", (await db.RemoteActors.SingleAsync()).Username);
    }

    [Fact]
    public async Task Prune_DryRun_RemovesNothing()
    {
        var kit = new Kit();
        kit.Store("bob", "red.example");

        Assert.Equal(0, await kit.PruneAsync("--account", "bob@red.example", "--dry-run"));

        Assert.NotNull(await kit.ActorAsync("bob"));
    }

    [Fact]
    public async Task Prune_AnAccountNotStoredHere_Exits1()
        => Assert.Equal(1, await new Kit().PruneAsync("--account", "nobody@red.example"));

    [Theory]
    [InlineData]
    [InlineData("--dry-run")]
    [InlineData("--account")]
    [InlineData("--all")]
    public async Task Prune_BadOptions_Exit2(params string[] args)
        => Assert.Equal(2, await new Kit().PruneAsync(args));

    private sealed class Kit
    {
        private readonly string _name = Guid.NewGuid().ToString();
        private readonly ServiceProvider _services;

        public Kit()
        {
            var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { SignedFetch = false });
            _services = new ServiceCollection()
                .AddScoped(_ => NewDb())
                .AddScoped<IRemoteActors>(x =>
                {
                    var db = x.GetRequiredService<AppDbContext>();
                    return new RemoteActors(db, Http, new InstanceActor(db), new ActivityPubSignatureService(), new HttpContextAccessor(), new PublicUrls(options), options, NullLogger<RemoteActors>.Instance);
                })
                .BuildServiceProvider();
        }

        public ActorServer Http { get; } = new();

        public AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_name).Options);

        public Task<int> RunAsync(params string[] args) => RefreshRemoteProfilesCommand.RunAsync(_services, args);

        public Task<int> PruneAsync(params string[] args) => PruneRemoteAccountCommand.RunAsync(_services, args);

        public async Task<RemoteActor?> ResolveAsync(string username, string domain)
        {
            using var scope = _services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IRemoteActors>().ResolveHandleAsync(username, domain);
        }

        // Fetched just now unless told: the command doesn't wait for a profile to be a day old.
        public void Store(string username, string domain, DateTimeOffset? fetchedUtc = null)
        {
            using var db = NewDb();
            db.RemoteActors.Add(new RemoteActor { Uri = $"https://{domain}/users/{username}", Username = username, Domain = domain, DisplayName = "Old name", Inbox = $"https://{domain}/inbox", FetchedUtc = fetchedUtc ?? DateTimeOffset.UtcNow });
            db.SaveChanges();
        }

        public async Task<RemoteActor> ActorAsync(string username)
        {
            await using var db = NewDb();
            return await db.RemoteActors.SingleAsync(x => x.Username == username);
        }
    }

    /// <summary>Serves the actors it's given, and 404 for the rest.</summary>
    private sealed class ActorServer : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Dictionary<string, string> _actors = [];
        private readonly Dictionary<string, HttpStatusCode> _refused = [];
        private readonly List<string> _requested = [];

        public IReadOnlyList<string> Requested => _requested;

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        public void Serve(string username, string domain, string displayName, string? emoji = null)
        {
            var id = $"https://{domain}/users/{username}";
            object[] tags = emoji is null ? [] : [new { type = "Emoji", name = $":{emoji}:", icon = new { type = "Image", url = $"https://{domain}/{emoji}.png" } }];
            _actors[id] = System.Text.Json.JsonSerializer.Serialize(new { id, type = "Person", preferredUsername = username, name = displayName, inbox = $"{id}/inbox", tag = tags });
        }

        public void Refuse(string username, string domain, HttpStatusCode status) => _refused[$"https://{domain}/users/{username}"] = status;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            lock (_requested)
            {
                _requested.Add(url);
            }

            return Task.FromResult(_actors.TryGetValue(url, out var json)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/activity+json") }
                : new HttpResponseMessage(_refused.GetValueOrDefault(url, HttpStatusCode.NotFound)));
        }
    }
}
