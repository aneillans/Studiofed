using Studiofed.Web.Controllers;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Studiofed.Web.Tests;

public sealed class FederationControllerTests
{
    [Fact]
    public async Task WebFinger_AcceptsLocalUserUrlResource()
    {
        var controller = BuildController();

        var result = await controller.WebFinger("https://gallery.example/users/alice");

        var json = Assert.IsType<JsonResult>(result);
        Assert.Equal("application/jrd+json", json.ContentType);
        var payload = System.Text.Json.JsonSerializer.Serialize(json.Value);
        Assert.Contains("acct:alice@gallery.example", payload);
    }

    [Fact]
    public async Task WebFinger_AcceptsConfiguredHandleDomainResource()
    {
        var controller = BuildController(federationOptions: new FederationOptions
        {
            HandleDomain = "instance.name",
            WebFingerDomain = "studiofed.instance.name"
        });

        var result = await controller.WebFinger("acct:alice@instance.name");

        var json = Assert.IsType<JsonResult>(result);
        var payload = System.Text.Json.JsonSerializer.Serialize(json.Value);
        Assert.Contains("acct:alice@instance.name", payload);
    }

    [Fact]
    public async Task WebFinger_AcceptsConfiguredWebFingerDomainResource()
    {
        var controller = BuildController(federationOptions: new FederationOptions
        {
            HandleDomain = "instance.name",
            WebFingerDomain = "studiofed.instance.name"
        });

        var result = await controller.WebFinger("acct:alice@studiofed.instance.name");

        Assert.IsType<JsonResult>(result);
    }

    [Theory]
    [InlineData(PostVisibility.FollowersOnly)]
    [InlineData(PostVisibility.Private)]
    public async Task Post_ReturnsNotFound_ForRestrictedPosts(PostVisibility visibility)
    {
        var postId = Guid.NewGuid();
        var imageRepository = new FakeImageRepository
        {
            Post = new ImagePost { Id = postId, Owner = new LocalUser { Username = "alice" }, Visibility = visibility }
        };
        var controller = BuildController(imageRepository: imageRepository);

        var result = await controller.Post(postId, CancellationToken.None);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task Post_ReturnsImageObjectWithCounts()
    {
        var postId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var imageRepo = new FakeImageRepository
        {
            Post = new ImagePost
            {
                Id = postId,
                Caption = "caption",
                Owner = new LocalUser { Username = "alice" },
                Media = [new PostMedia { ContentType = "image/jpeg" }]
            }
        };

        var controller = BuildController(imageRepository: imageRepo, likeCount: 2, shareCount: 3);
        var result = await controller.Post(postId, CancellationToken.None);

        var json = Assert.IsType<JsonResult>(result);
        var payload = System.Text.Json.JsonSerializer.Serialize(json.Value);
        Assert.Contains("likesCount", payload);
        Assert.Contains("sharesCount", payload);
        Assert.Contains("/posts/11111111-1111-1111-1111-111111111111", payload);
    }

    [Fact]
    public async Task LikesCollection_ReturnsOrderedCollection()
    {
        var postId = Guid.NewGuid();
        var likes = new FakeLikes { Count = 2, ActorIds = ["https://a.example/users/one", "https://b.example/users/two"] };
        var imageRepo = new FakeImageRepository { Post = new ImagePost { Id = postId, Owner = new LocalUser { Username = "alice" } } };

        var controller = BuildController(imageRepository: imageRepo, likes: likes);
        var result = await controller.LikesCollection(postId, 20, CancellationToken.None);

        var json = Assert.IsType<JsonResult>(result);
        var payload = System.Text.Json.JsonSerializer.Serialize(json.Value);
        Assert.Contains("OrderedCollection", payload);
        Assert.Contains("a.example/users/one", payload);
        Assert.Contains("b.example/users/two", payload);
    }

    [Fact]
    public async Task SharedInbox_FlagRoutesToDefaultAdminUser()
    {
        var inbox = new FakeFederationInboxService();
        var controller = BuildController(
            federationOptions: new FederationOptions { DefaultAdminUsername = "admin" },
            federationInboxService: inbox);

        controller.ControllerContext.HttpContext.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""
        {
          "type":"Flag",
          "actor":"https://remote.example/users/mod",
          "object":"https://remote.example/posts/123",
          "content":"spam"
        }
        """));
        controller.HttpContext.SignedBy("https://remote.example/users/mod");

        var result = await controller.SharedInbox(CancellationToken.None);

        Assert.IsType<AcceptedResult>(result);
        var call = Assert.Single(inbox.Calls);
        Assert.Equal("admin", call.username);
    }

    [Theory]
    [InlineData("bad.example", true)]
    [InlineData("sub.bad.example", true)]
    [InlineData("notbad.example", false)]
    public async Task Inboxes_RefuseActivitiesFromASuspendedServerAndItsSubdomains_With403(string host, bool refused)
    {
        var db = TestInbox.NewDb();
        db.BlockedDomains.Add(new BlockedDomain { Domain = "bad.example", Severity = DomainBlockSeverity.Suspend });
        db.BlockedDomains.Add(new BlockedDomain { Domain = "limited.example", Severity = DomainBlockSeverity.Silence });
        await db.SaveChangesAsync();
        var inbox = new FakeFederationInboxService();
        var activity = $$"""{"id":"https://{{host}}/activities/1","type":"Follow","actor":"https://{{host}}/users/mod","object":"https://gallery.example/users/alice"}""";

        foreach (var shared in new[] { false, true })
        {
            var controller = BuildController(federationInboxService: inbox, trust: TestInbox.Trust(db));
            controller.HttpContext.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(activity));
            controller.HttpContext.SignedBy($"https://{host}/users/mod");

            var result = shared ? await controller.SharedInbox(CancellationToken.None) : await controller.Inbox("alice", CancellationToken.None);

            Assert.Equal(refused, result is StatusCodeResult { StatusCode: 403 });
        }

        Assert.Equal(refused, inbox.Calls.Count == 0);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("5")]
    [InlineData("not json")]
    [InlineData("""{"type":"\ud800"}""")]
    [InlineData("""{"type":"Create","object":{"tag":[{"\ud800":1}]}}""")]
    public async Task Inboxes_AnswerABodyThatIsntAnObject_With400(string body)
    {
        foreach (var shared in new[] { false, true })
        {
            var controller = BuildController();
            controller.HttpContext.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(body));
            controller.HttpContext.SignedBy("https://remote.example/users/carol");

            Assert.IsType<BadRequestObjectResult>(shared ? await controller.SharedInbox(CancellationToken.None) : await controller.Inbox("alice", CancellationToken.None));
        }
    }

    [Theory]
    [InlineData("""{"type":["Flag"],"actor":"https://remote.example/users/carol","object":5}""")]
    [InlineData("""{"type":7,"actor":{"id":"https://remote.example/users/carol"},"id":9}""")]
    public async Task SharedInbox_AcceptsTypesItDoesntKnow(string body)
    {
        var controller = BuildController();
        controller.HttpContext.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(body));
        controller.HttpContext.SignedBy("https://remote.example/users/carol");

        Assert.IsType<AcceptedResult>(await controller.SharedInbox(CancellationToken.None));
    }

    [Fact]
    public async Task Inboxes_AcceptActivitiesFromALimitedServer()
    {
        var db = TestInbox.NewDb();
        db.BlockedDomains.Add(new BlockedDomain { Domain = "limited.example", Severity = DomainBlockSeverity.Silence });
        await db.SaveChangesAsync();
        var inbox = new FakeFederationInboxService();
        var controller = BuildController(federationInboxService: inbox, trust: TestInbox.Trust(db));
        controller.HttpContext.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""{"id":"https://limited.example/activities/1","type":"Follow","actor":"https://limited.example/users/mod","object":"https://gallery.example/users/alice"}"""));
        controller.HttpContext.SignedBy("https://limited.example/users/mod");

        Assert.IsType<AcceptedResult>(await controller.Inbox("alice", CancellationToken.None));
        Assert.Single(inbox.Calls);
    }

    [Theory]
    [InlineData("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8", true)]
    [InlineData("application/activity+json", false)]
    [InlineData("application/ld+json; profile=\"https://www.w3.org/ns/activitystreams\", text/html", false)]
    [InlineData("", false)]
    public async Task Actor_SendsBrowsersToTheProfilePage(string accept, bool redirected)
    {
        var controller = BuildController();
        controller.HttpContext.Request.Headers.Accept = accept;

        var result = await controller.Actor("alice", CancellationToken.None);

        if (redirected)
        {
            Assert.Equal("/@alice", Assert.IsType<RedirectResult>(result).Url);
        }
        else
        {
            Assert.Equal("application/activity+json", Assert.IsType<JsonResult>(result).ContentType);
        }
    }

    [Fact]
    public async Task DeletedAccounts_AreGone_FromTheActorAndWebFinger()
    {
        var controller = BuildController();
        controller.HttpContext.Request.Headers.Accept = "application/activity+json";

        Assert.Equal(410, Assert.IsType<StatusCodeResult>(await controller.Actor("gone", CancellationToken.None)).StatusCode);
        Assert.Equal(410, Assert.IsType<StatusCodeResult>(await controller.WebFinger("acct:gone@gallery.example", CancellationToken.None)).StatusCode);
        Assert.IsType<JsonResult>(await controller.Actor("alice", CancellationToken.None));
    }

    [Fact]
    public async Task Post_SendsBrowsersToThePhotoPage()
    {
        var controller = BuildController();
        controller.HttpContext.Request.Headers.Accept = "text/html";
        var id = Guid.NewGuid();

        Assert.Equal($"/photo/{id}", Assert.IsType<RedirectResult>(await controller.Post(id, CancellationToken.None)).Url);
    }

    private static FederationController BuildController(
        FederationOptions? federationOptions = null,
        IImageRepository? imageRepository = null,
        IFederationInboxService? federationInboxService = null,
        ILikes? likes = null,
        IAnnounceActivityRepository? announceRepository = null,
        int likeCount = 0,
        int shareCount = 0,
        InboxTrust? trust = null)
    {
        var options = Microsoft.Extensions.Options.Options.Create(federationOptions ?? new FederationOptions());

        var controller = new FederationController(
            new ActivityPubService(options),
            new FakeActivityRepository(),
            new FakeUserRepository(),
            new FakeFollowRequestRepository(),
            federationInboxService ?? new FakeFederationInboxService(),
            imageRepository ?? new FakeImageRepository(),
            likes ?? new FakeLikes { Count = likeCount },
            announceRepository ?? new FakeAnnounceRepository { Count = shareCount },
            new NoFollows(),
            trust ?? TestInbox.Trust(),
            options);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("gallery.example");

        return controller;
    }

    private sealed class FakeFederationInboxService : IFederationInboxService
    {
        public List<(string username, string payloadJson)> Calls { get; } = [];

        public Task ProcessInboundAsync(string username, string payloadJson, CancellationToken cancellationToken = default)
        {
            Calls.Add((username, payloadJson));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeUserRepository : IUserRepository
    {
        public Task<LocalUser?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult<LocalUser?>(new LocalUser { Id = id, Username = "alice", DisplayName = "alice" });

        public Task<LocalUser?> FindByUsernameAsync(string username, CancellationToken cancellationToken = default)
            => Task.FromResult<LocalUser?>(new LocalUser { Username = username, DisplayName = username });

        // "gone" is a deleted account: hidden from FindByUsernameAsync, still there as a tombstone.
        public Task<LocalUser?> FindIncludingInactiveAsync(string username, CancellationToken cancellationToken = default)
            => Task.FromResult<LocalUser?>(new LocalUser { Username = username, DisplayName = username, DeletedUtc = username == "gone" ? DateTimeOffset.UtcNow : null });

        public Task<LocalUser?> FindByEmailAsync(string email, CancellationToken cancellationToken = default)
            => Task.FromResult<LocalUser?>(new LocalUser { Username = "alice", Email = email, DisplayName = "alice" });

        public Task<LocalUser> CreateAsync(LocalUser user, CancellationToken cancellationToken = default)
            => Task.FromResult(user);

        public Task<LocalUser> UpdateAsync(LocalUser user, CancellationToken cancellationToken = default)
            => Task.FromResult(user);

        public Task<IReadOnlyList<LocalUser>> ListAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<LocalUser>>(new List<LocalUser>());
    }

    private sealed class FakeActivityRepository : IActivityRepository
    {
        public Task<bool> RemoveOutboundAsync(string activityId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<FederatedActivity> AddInboundAsync(FederatedActivity activity, CancellationToken cancellationToken = default)
            => Task.FromResult(activity);

        public Task<FederatedActivity> AddOutboundAsync(FederatedActivity activity, CancellationToken cancellationToken = default)
            => Task.FromResult(activity);

        public Task<FederatedActivity?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult<FederatedActivity?>(null);

        public Task<IReadOnlyList<FederatedActivity>> ListOutboxAsync(string username, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FederatedActivity>>(new List<FederatedActivity>());

        public Task<IReadOnlyList<FederatedActivity>> ListPendingOutboundAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FederatedActivity>>(new List<FederatedActivity>());

        public Task<IReadOnlyList<FederatedActivity>> ListRecentAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FederatedActivity>>(new List<FederatedActivity>());

        public Task MarkDeliveredAsync(Guid id, bool success, string? statusMessage, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<FederatedActivity>> ListReadyForRetryAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FederatedActivity>>(new List<FederatedActivity>());

        public Task ScheduleRetryAsync(Guid id, int attemptNumber, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task MarkAsDeadLetterAsync(Guid id, string reason, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> RequeueDeadLetterAsync(Guid id, bool resetAttempts = false, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    private sealed class FakeFollowRequestRepository : IFollowRequestRepository
    {
        public Task<IReadOnlyList<FollowRequest>> ListApprovedPageAsync(Guid localUserId, int skip, int take, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>([]);

        public Task<int> CountApprovedForUserAsync(Guid localUserId, CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        public Task<FollowRequest> UpsertPendingAsync(FollowRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(request);

        public Task<FollowRequest?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult<FollowRequest?>(null);

        public Task<IReadOnlyList<FollowRequest>> ListPendingAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>(new List<FollowRequest>());

        public Task<IReadOnlyList<FollowRequest>> ListPendingForUserAsync(Guid localUserId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>(new List<FollowRequest>());

        public Task<FollowRequest?> ApproveAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult<FollowRequest?>(null);

        public Task<FollowRequest?> ApproveForUserAsync(Guid id, Guid localUserId, CancellationToken cancellationToken = default)
            => Task.FromResult<FollowRequest?>(null);

        public Task<FollowRequest?> RejectAsync(Guid id, string? reason, CancellationToken cancellationToken = default)
            => Task.FromResult<FollowRequest?>(null);

        public Task<FollowRequest?> RejectForUserAsync(Guid id, Guid localUserId, string? reason, CancellationToken cancellationToken = default)
            => Task.FromResult<FollowRequest?>(null);

        public Task<bool> RemoveByRemoteActorAsync(Guid localUserId, string remoteActorId, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<IReadOnlyList<FollowRequest>> ListApprovedForUserAsync(string username, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>(new List<FollowRequest>());

        public Task<IReadOnlyList<FollowRequest>> ListApprovedForUserAsync(Guid localUserId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>(new List<FollowRequest>());
    }

    private sealed class FakeImageRepository : IImageRepository
    {
        public Task UpdateAsync(ImagePost post, Func<Task>? queue = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(Guid id, Func<Task>? queue = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<PostMedia>> ListMissingExifAsync(int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetExifAsync(Guid id, PhotoExif exif, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ImagePost? Post { get; set; }

        public Task<ImagePost> AddAsync(ImagePost post, Func<Task>? queue = null, CancellationToken cancellationToken = default)
            => Task.FromResult(post);

        public Task<IReadOnlyList<ImagePost>> ListPublicAsync(int limit, string? tag = null, DateTimeOffset? before = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ImagePost>>(new List<ImagePost>());

        public Task<IReadOnlyList<ImagePost>> ListForUserAsync(string username, int limit, PostAudience audience = PostAudience.Anyone, DateTimeOffset? before = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ImagePost>>(new List<ImagePost>());

        public Task<ImagePost?> FindAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult(Post?.Id == id ? Post : null);

        public Task<(Guid? PreviousId, Guid? NextId)> FindAdjacentForOwnerAsync(ImagePost post, PostAudience audience, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<TagCount>> ListTrendingTagsAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class FakeAnnounceRepository : IAnnounceActivityRepository
    {
        public int Count { get; set; }

        public Task<AnnounceActivity> AddAsync(AnnounceActivity announce, CancellationToken cancellationToken = default)
            => Task.FromResult(announce);

        public Task<IReadOnlyList<AnnounceActivity>> GetByPostAsync(Guid postId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AnnounceActivity>>(new List<AnnounceActivity>());

        public Task<int> CountByPostAsync(Guid postId, CancellationToken cancellationToken = default)
            => Task.FromResult(Count);

        public Task<bool> RemoveAsync(Guid postId, string remoteActorId, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }
}



