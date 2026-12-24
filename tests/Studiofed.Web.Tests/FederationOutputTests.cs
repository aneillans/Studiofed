using System.Security.Cryptography;
using System.Text.Json;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Tests;

/// <summary>What we publish to other servers: a real "@context" on every document, and Federation:PublicBaseUrl.</summary>
public sealed class FederationOutputTests
{
    private const string Base = "https://studiofed.example";

    // MVC's JsonResult serializes with the web defaults (camelCase).
    private static readonly JsonSerializerOptions Mvc = new(JsonSerializerDefaults.Web);

    // ---- PublicBaseUrl ----

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData("https://studiofed.example", "https://studiofed.example")]
    [InlineData("https://studiofed.example/", "https://studiofed.example")]
    [InlineData("HTTPS://Studiofed.Example//", "https://studiofed.example")]
    [InlineData("http://localhost:3000", "http://localhost:3000")]
    [InlineData("https://studiofed.example:443/", "https://studiofed.example")]
    public void BaseUrl_IsNormalised(string? value, string? expected)
    {
        Assert.Equal(expected, PublicUrls.NormalizeBaseUrl(value));
    }

    [Theory]
    [InlineData("studiofed.example")]
    [InlineData("/users")]
    [InlineData("ftp://studiofed.example")]
    [InlineData("https://studiofed.example/social")]
    [InlineData("https://studiofed.example/?x=1")]
    [InlineData("https://studiofed.example/#top")]
    [InlineData("https://user:pass@studiofed.example")]
    public void BaseUrl_RejectsAnythingButSchemeAndHost(string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => PublicUrls.NormalizeBaseUrl(value));
        Assert.Contains("Federation:PublicBaseUrl", error.Message);
    }

    [Fact]
    public void BaseUrl_IsCheckedWhenTheAppStarts()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Federation:PublicBaseUrl"] = "studiofed.example/path" })
            .Build();
        using var provider = new ServiceCollection().AddFederationOptions(configuration).BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<FederationOptions>>().Value);
        Assert.Contains("Federation:PublicBaseUrl must be an absolute http or https URL", error.Message);
    }

    [Fact]
    public void ConfiguredBaseUrl_WinsOverTheRequest_ForEveryActorUrl()
    {
        var actor = Json(Service(Base).BuildActor(InternalRequest(), new LocalUser { Username = "alice", PublicKeyPem = "pem" }));

        Assert.Equal($"{Base}/users/alice", actor.GetProperty("id").GetString());
        Assert.Equal($"{Base}/users/alice#main-key", actor.GetProperty("publicKey").GetProperty("id").GetString());
        Assert.Equal($"{Base}/users/alice/inbox", actor.GetProperty("inbox").GetString());
        Assert.Equal($"{Base}/users/inbox", actor.GetProperty("endpoints").GetProperty("sharedInbox").GetString());
        Assert.Equal($"{Base}/users/alice/followers", actor.GetProperty("followers").GetString());
        Assert.Equal($"{Base}/@alice", actor.GetProperty("url").GetString());
        Assert.DoesNotContain("web:8080", actor.GetRawText());
    }

    [Fact]
    public void ConfiguredBaseUrl_IsUsedForPostsAndTheirActivities()
    {
        var post = new ImagePost { Id = Guid.NewGuid(), Owner = new LocalUser { Username = "alice", WatermarkLicense = false }, Caption = "c", Media = [new PostMedia { ContentType = "image/jpeg" }] };

        var create = Json(Service(Base).BuildCreateActivity(InternalRequest(), post));

        Assert.Equal($"{Base}/posts/{post.Id}#create", create.GetProperty("id").GetString());
        Assert.Equal($"{Base}/users/alice", create.GetProperty("actor").GetString());
        Assert.Equal($"{Base}/users/alice/followers", create.GetProperty("cc")[0].GetString());
        Assert.Equal($"{Base}/posts/{post.Id}", create.GetProperty("object").GetProperty("id").GetString());
        Assert.Equal($"{Base}/api/media/{post.Id}/{post.Cover!.Id}", create.GetProperty("object").GetProperty("attachment")[0].GetProperty("url").GetString());
    }

    [Fact]
    public void WebFinger_UsesTheBaseUrl_AndItsHostForHandles()
    {
        var webFinger = Json(Service(Base).BuildWebFinger(InternalRequest(), "alice"));

        Assert.Equal("acct:alice@studiofed.example", webFinger.GetProperty("subject").GetString());
        Assert.All(webFinger.GetProperty("links").EnumerateArray(), link => Assert.StartsWith($"{Base}/", link.GetProperty("href").GetString()));
        Assert.All(webFinger.GetProperty("aliases").EnumerateArray(), alias => Assert.StartsWith($"{Base}/", alias.GetString()));
    }

    [Fact]
    public void HandleDomain_StillWinsOverTheBaseUrlHost()
    {
        var service = new ActivityPubService(Options(Base, handleDomain: "studiofed.social"));

        Assert.Equal("acct:alice@studiofed.social", Json(service.BuildWebFinger(InternalRequest(), "alice")).GetProperty("subject").GetString());
    }

    [Fact]
    public void WithoutABaseUrl_UrlsFollowTheRequest()
    {
        var actor = Json(Service(null).BuildActor(InternalRequest(), new LocalUser { Username = "alice" }));

        Assert.Equal("http://web:8080/users/alice", actor.GetProperty("id").GetString());
        Assert.Equal("acct:alice@web", Json(Service(null).BuildWebFinger(InternalRequest(), "alice")).GetProperty("subject").GetString());
    }

    [Theory]
    [InlineData("studiofed.example", true)]
    [InlineData("STUDIOFED.example", true)]
    [InlineData("web", true)]
    [InlineData("web:8080", true)]
    [InlineData("other.example", false)]
    [InlineData("", false)]
    public void LocalHosts_IncludeTheRequestAndTheBaseUrl(string host, bool local)
    {
        Assert.Equal(local, new PublicUrls(Options(Base)).IsLocalHost(host, InternalRequest()));
    }

    [Fact]
    public async Task WebFingerEndpoint_AcceptsTheBaseUrlHost()
    {
        var db = NewDb();
        db.LocalUsers.Add(new LocalUser { Username = "alice" });
        await db.SaveChangesAsync();
        var controller = FederationController(db, Base);

        var result = Assert.IsType<JsonResult>(await controller.WebFinger("acct:alice@studiofed.example"));

        Assert.Equal("acct:alice@studiofed.example", Serialize(result.Value).GetProperty("subject").GetString());
        await Task.CompletedTask;
    }

    [Fact]
    public void NodeInfoDiscovery_LinksThroughTheBaseUrl()
    {
        var controller = new InstanceController(new PostgresInstanceStatsRepository(NewDb()), new ConfigurationBuilder().Build(), new PublicUrls(Options(Base)))
        {
            ControllerContext = new ControllerContext { HttpContext = InternalContext() }
        };

        var links = Serialize(Assert.IsType<OkObjectResult>(controller.NodeInfoDiscovery()).Value).GetProperty("links");

        Assert.Equal($"{Base}/nodeinfo/2.0", links[0].GetProperty("href").GetString());
    }

    [Fact]
    public async Task PublicProfile_ActorUrlAndHandle_UseTheBaseUrl()
    {
        var db = NewDb();
        db.LocalUsers.Add(new LocalUser { Username = "alice" });
        await db.SaveChangesAsync();
        var controller = new ApiUsersController(new PostgresPublicProfiles(db), new NoViewer(), new PostgresUserRepository(db), new NoFollows(), new PublicUrls(Options(Base)))
        {
            ControllerContext = new ControllerContext { HttpContext = InternalContext() }
        };

        var profile = Serialize(Assert.IsType<OkObjectResult>(await controller.Get("alice", CancellationToken.None)).Value);

        Assert.Equal($"{Base}/users/alice", profile.GetProperty("actorUrl").GetString());
        Assert.Equal("@alice@studiofed.example", profile.GetProperty("handle").GetString());
    }

    [Fact]
    public async Task ProfileUpdateFanout_BuildsTheActorFromTheBaseUrl_NotTheStoredHost()
    {
        var db = NewDb();
        using var rsa = RSA.Create(2048);
        var alice = new LocalUser { Id = Guid.NewGuid(), Username = "alice", PublicKeyPem = rsa.ExportSubjectPublicKeyInfoPem(), PrivateKeyPem = rsa.ExportPkcs8PrivateKeyPem() };
        db.LocalUsers.Add(alice);
        db.FollowRequests.Add(new FollowRequest { LocalUserId = alice.Id, RemoteActorId = "https://remote.example/users/bob", RemoteInbox = "https://remote.example/inbox", ActivityId = "f1", Approved = true });
        db.FederatedActivities.Add(new FederatedActivity
        {
            ActivityId = "fanout-1",
            Username = "alice",
            Type = "ProfileUpdateFanout",
            Direction = ActivityDirection.Outbound,
            PayloadJson = JsonSerializer.Serialize(new { userId = alice.Id, username = "alice", scheme = "http", host = "web:8080" })
        });
        await db.SaveChangesAsync();

        var delivery = new FederationDeliveryService(
            new PostgresActivityRepository(db),
            new PostgresUserRepository(db),
            new PostgresFollowRequestRepository(db),
            Service(Base),
            new ActivityPubSignatureService(),
            new PostgresDeliveryRepository(db),
            new NoNetwork(),
            new PublicUrls(Options(Base)),
            NullLogger<FederationDeliveryService>.Instance,
            new InstanceActor(db));

        await delivery.DeliverPendingAsync();

        var update = await db.FederatedActivities.SingleAsync(x => x.Type == "Update");
        var payload = JsonDocument.Parse(update.PayloadJson).RootElement;
        Assert.Equal($"{Base}/users/alice", payload.GetProperty("actor").GetString());
        Assert.Equal($"{Base}/users/alice", payload.GetProperty("object").GetProperty("id").GetString());
        Assert.True(payload.TryGetProperty("@context", out _));
        Assert.DoesNotContain("web:8080", update.PayloadJson);
    }

    // ---- @context ----

    public static TheoryData<string> Builders => new()
    {
        "Actor", "Create", "Update", "Delete", "UpdateActor", "Accept", "Reject", "Undo", "Followers", "Following", "Follow"
    };

    [Theory]
    [MemberData(nameof(Builders))]
    public void EveryBuiltDocument_StartsWithAContext_WhenStoredForDelivery(string builder)
    {
        var stored = JsonSerializer.Serialize(Build(builder));
        var root = JsonDocument.Parse(stored).RootElement;

        AssertContext(root);
        Assert.StartsWith("{\"@context\":", stored);
    }

    [Theory]
    [MemberData(nameof(Builders))]
    public void EveryBuiltDocument_KeepsItsContext_ThroughMvc(string builder)
    {
        AssertContext(JsonSerializer.SerializeToElement(Build(builder), Mvc));
    }

    [Theory]
    [InlineData("Create")]
    [InlineData("Update")]
    [InlineData("UpdateActor")]
    public void EmbeddedObjects_DontRepeatTheContext(string builder)
    {
        var root = Json(Build(builder));

        Assert.False(root.GetProperty("object").TryGetProperty("@context", out _));
        Assert.False(root.GetProperty("object").TryGetProperty("context", out _));
    }

    [Fact]
    public void Context_CoversWhatWeEmit()
    {
        var context = Json(Build("Actor")).GetProperty("@context");

        Assert.Equal("https://www.w3.org/ns/activitystreams", context[0].GetString());
        Assert.Equal("https://w3id.org/security/v1", context[1].GetString());
        var terms = context[2];
        foreach (var term in new[] { "toot", "manuallyApprovesFollowers", "sensitive", "Hashtag", "discoverable", "blurhash", "focalPoint" })
        {
            Assert.True(terms.TryGetProperty(term, out _), term);
        }
    }

    [Fact]
    public async Task EveryFederationEndpoint_ServesAContext()
    {
        var db = NewDb();
        var alice = new LocalUser { Id = Guid.NewGuid(), Username = "alice" };
        var post = new ImagePost { Id = Guid.NewGuid(), OwnerId = alice.Id, Owner = alice, Caption = "c", Media = [new PostMedia { ObjectKey = "k", ContentType = "image/jpeg" }] };
        db.LocalUsers.Add(alice);
        db.ImagePosts.Add(post);
        db.FollowRequests.Add(new FollowRequest { LocalUserId = alice.Id, RemoteActorId = "https://remote.example/users/bob", RemoteInbox = "i", ActivityId = "f", Approved = true });
        var comment = new Comment { PostId = post.Id, LocalUserId = alice.Id, Content = "Nice" };
        comment.Uri = $"{Base}/users/alice/comments/{comment.Id}";
        db.Comments.Add(comment);
        await db.SaveChangesAsync();
        var controller = FederationController(db, Base);

        var documents = new Dictionary<string, IActionResult>
        {
            ["actor"] = await controller.Actor("alice", CancellationToken.None),
            ["post"] = await controller.Post(post.Id, CancellationToken.None),
            ["likes"] = await controller.LikesCollection(post.Id),
            ["shares"] = await controller.SharesCollection(post.Id),
            ["replies"] = await controller.RepliesCollection(post.Id),
            ["comment"] = await controller.Comment("alice", comment.Id, CancellationToken.None),
            ["outbox"] = await controller.Outbox("alice"),
            ["followers"] = await controller.Followers("alice"),
            ["followers page"] = await controller.Followers("alice", page: 1),
            ["following"] = await controller.Following("alice"),
            ["following page"] = await controller.Following("alice", page: 1),
        };

        foreach (var (name, result) in documents)
        {
            var root = Serialize(Assert.IsType<JsonResult>(result).Value);
            Assert.True(root.TryGetProperty("@context", out _), name);
            Assert.False(root.TryGetProperty("context", out _), name);
            Assert.StartsWith($"{Base}/", root.GetProperty("id").GetString());
        }
    }

    [Fact]
    public async Task Outbox_ShowsStoredActivities_WithoutTheirOwnContext()
    {
        var db = NewDb();
        db.FederatedActivities.AddRange(
            OutboxRow("{\"context\":\"https://www.w3.org/ns/activitystreams\",\"id\":\"old\",\"type\":\"Create\"}"),
            OutboxRow("{\"@context\":[\"https://www.w3.org/ns/activitystreams\"],\"id\":\"new\",\"type\":\"Create\"}"));
        await db.SaveChangesAsync();

        var outbox = Serialize(Assert.IsType<JsonResult>(await FederationController(db, Base).Outbox("alice")).Value);

        var items = outbox.GetProperty("orderedItems").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.All(items, item =>
        {
            Assert.False(item.TryGetProperty("@context", out _));
            Assert.False(item.TryGetProperty("context", out _));
            Assert.Equal("Create", item.GetProperty("type").GetString());
        });
    }

    [Fact]
    public async Task Relay_ActorCollectionsAndAnswers_CarryAContext_AndUseTheBaseUrl()
    {
        var db = NewDb();
        var options = Options(Base, relayEnabled: true);
        var activities = new PostgresActivityRepository(db);
        var relay = new RelayService(options, new RelayParticipationStore(db, options), new PostgresRelaySubscriptionRepository(db), activities, new StubRemoteActors());
        var controller = new RelayController(relay, new PublicUrls(options), new InstanceActor(db), TestInbox.Trust(db))
        {
            ControllerContext = new ControllerContext { HttpContext = InternalContext() }
        };

        foreach (var result in new[] { await controller.RelayActor(CancellationToken.None), await controller.RelayFollowers(), controller.RelayFollowing() })
        {
            var root = Serialize(Assert.IsType<JsonResult>(result).Value);
            AssertContext(root);
            Assert.StartsWith($"{Base}/actor", root.GetProperty("id").GetString());
        }

        await relay.ProcessRelayInboxAsync(InternalRequest(), JsonSerializer.Serialize(new
        {
            id = "https://relay.example/follow/1",
            type = "Follow",
            actor = "https://relay.example/actor",
            @object = $"{Base}/actor"
        }));

        var answer = JsonDocument.Parse((await db.FederatedActivities.SingleAsync()).PayloadJson).RootElement;
        AssertContext(answer);
        Assert.Equal($"{Base}/actor", answer.GetProperty("actor").GetString());
    }

    private static object Build(string builder)
    {
        var service = Service(Base);
        var request = InternalRequest();
        var alice = new LocalUser { Username = "alice", PublicKeyPem = "pem" };
        var post = new ImagePost { Id = Guid.NewGuid(), Owner = alice, Caption = "c", Media = [new PostMedia { ContentType = "image/jpeg" }] };
        return builder switch
        {
            "Actor" => service.BuildActor(request, alice),
            "Create" => service.BuildCreateActivity(request, post),
            "Update" => service.BuildUpdateActivity(request, post),
            "Delete" => service.BuildDeleteActivity(request, post, PostVisibility.Public),
            "UpdateActor" => service.BuildUpdateActorActivity(request, alice),
            "Accept" => service.BuildAcceptFollowActivity(request, alice, "https://remote.example/users/bob", "f1"),
            "Reject" => service.BuildRejectFollowActivity(request, alice, "https://remote.example/users/bob", "f1"),
            "Undo" => service.BuildUndoActivity(request, "alice", new { type = "Accept", id = "a1" }),
            "Followers" => service.BuildFollowersCollection(request, "alice", ["https://remote.example/users/bob"]),
            "Following" => service.BuildFollowingCollection(request, "alice", ["https://remote.example/users/bob"]),
            "Follow" => service.BuildFollowActivity(request, alice, "https://remote.example/users/bob", "https://studiofed.example/users/alice#follows/1"),
            _ => throw new ArgumentOutOfRangeException(nameof(builder))
        };
    }

    private static void AssertContext(JsonElement root)
    {
        Assert.True(root.TryGetProperty("@context", out var context), "missing @context");
        Assert.False(root.TryGetProperty("context", out _), "stray context key");
        Assert.Equal("https://www.w3.org/ns/activitystreams", context.ValueKind == JsonValueKind.Array ? context[0].GetString() : context.GetString());
    }

    private static FederatedActivity OutboxRow(string payload) => new()
    {
        ActivityId = Guid.NewGuid().ToString(),
        Username = "alice",
        Type = "Create",
        Direction = ActivityDirection.Outbound,
        PayloadJson = payload
    };

    private static FederationController FederationController(AppDbContext db, string? baseUrl)
    {
        var options = Options(baseUrl);
        return new FederationController(
            new ActivityPubService(options),
            new PostgresActivityRepository(db),
            new PostgresUserRepository(db),
            new PostgresFollowRequestRepository(db),
            new NoInbox(),
            new PostgresImageRepository(db),
            TestLikes.For(db),
            new PostgresAnnounceActivityRepository(db),
            new NoFollows(),
            TestInbox.Trust(db),
            options,
            comments: new Comments(db, new ActivityPubService(options), new PostgresActivityRepository(db), new PostgresFollowRequestRepository(db), new PublicUrls(options), new NoMentions(), NullLogger<Comments>.Instance))
        {
            ControllerContext = new ControllerContext { HttpContext = InternalContext() }
        };
    }

    private static ActivityPubService Service(string? baseUrl) => new(Options(baseUrl));

    private static IOptions<FederationOptions> Options(string? baseUrl, string? handleDomain = null, bool relayEnabled = false)
        => Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = baseUrl, HandleDomain = handleDomain, RelayEnabled = relayEnabled });

    // What the API sees behind nginx and a TLS-terminating ingress.
    private static DefaultHttpContext InternalContext()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("web:8080");
        return context;
    }

    private static HttpRequest InternalRequest() => InternalContext().Request;

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    private static JsonElement Serialize(object? value) => JsonSerializer.SerializeToElement(value, Mvc);

    private static AppDbContext NewDb()
        => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private sealed class NoInbox : IFederationInboxService
    {
        public Task ProcessInboundAsync(string username, string payloadJson, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoNetwork : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Refuse());

        private sealed class Refuse : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => throw new InvalidOperationException($"Unexpected request to {request.RequestUri}");
        }
    }

    private sealed class NoViewer : IAuthService
    {
        public Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default) => Task.FromResult<AuthUser?>(null);
        public Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
