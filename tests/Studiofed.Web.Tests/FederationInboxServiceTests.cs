using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;

namespace Studiofed.Web.Tests;

public sealed class FederationInboxServiceTests
{
    [Theory]
    [InlineData("""{"id":1,"type":["Follow"],"actor":"https://remote.example/users/bob"}""")]
    [InlineData("""{"id":1,"type":"Undo","actor":"https://remote.example/users/bob","object":{"type":["Follow"]}}""")]
    [InlineData("""{"id":1,"type":"Accept","actor":{"id":"https://remote.example/users/bob"},"object":{"type":3,"id":4}}""")]
    [InlineData("""{"id":[],"type":"Follow","actor":{"id":"https://remote.example/users/bob"},"object":"https://studiofed.example/users/alice"}""")]
    public async Task ProcessInboundAsync_ReadsFieldsOfAnyKind(string payload)
        => await BuildService(blocked: false, autoApproveForUser: false).Instance.ProcessInboundAsync("alice", payload);

    [Fact]
    public async Task ProcessInboundAsync_BlockedDomain_DropsMessage()
    {
        var service = BuildService(blocked: true);

        await service.Instance.ProcessInboundAsync("alice", """
        {
          "id":"https://remote.example/activities/1",
          "type":"Follow",
          "actor":"https://remote.example/users/bob"
        }
        """);

        Assert.Empty(service.ActivityRepository.Inbound);
        Assert.Empty(service.FollowRequestRepository.Items);
    }

    [Fact]
    public async Task ProcessInboundAsync_FollowFromALimitedServer_WaitsForApproval_EvenWhenFollowsAreAutoApproved()
    {
        var service = BuildService(blocked: false, autoApproveForUser: true, domainRule: new BlockedDomain { Domain = "remote.example", Severity = DomainBlockSeverity.Silence });

        await service.Instance.ProcessInboundAsync("alice", """
        {
          "id":"https://remote.example/activities/2",
          "type":"Follow",
          "actor":"https://remote.example/users/bob"
        }
        """);

        var follow = Assert.Single(service.FollowRequestRepository.Items);
        Assert.False(follow.Approved);
        Assert.DoesNotContain(service.ActivityRepository.Outbound, x => x.Type == "Accept");
    }

    [Theory]
    [InlineData(DomainBlockSeverity.Silence)]
    [InlineData(DomainBlockSeverity.Noop)]
    public async Task ProcessInboundAsync_FollowFromAServerBlockedOnlyForMediaOrReports_IsStillAutoApproved_UnlessLimited(DomainBlockSeverity severity)
    {
        var service = BuildService(blocked: false, autoApproveForUser: true, domainRule: new BlockedDomain { Domain = "remote.example", Severity = severity, RejectMedia = true });

        await service.Instance.ProcessInboundAsync("alice", """
        {
          "id":"https://remote.example/activities/2",
          "type":"Follow",
          "actor":"https://remote.example/users/bob"
        }
        """);

        Assert.Equal(severity == DomainBlockSeverity.Noop, Assert.Single(service.FollowRequestRepository.Items).Approved);
    }

    [Fact]
    public async Task ProcessInboundAsync_FlagFromAServerWithRejectReports_IsIgnored()
    {
        var service = BuildService(blocked: false, domainRule: new BlockedDomain { Domain = "remote.example", Severity = DomainBlockSeverity.Noop, RejectReports = true });

        await service.Instance.ProcessInboundAsync("alice", """
        {
          "id":"https://remote.example/activities/flag-1",
          "type":"Flag",
          "actor":"https://remote.example/users/mod",
          "object":"https://remote.example/posts/123",
          "content":"spam"
        }
        """);

        Assert.Empty(service.ModerationRepository.Items);
        Assert.Empty(service.EmailNotificationService.RemoteReportCalls);
    }

    [Fact]
    public async Task ProcessInboundAsync_FollowStoresPendingRequest()
    {
        var service = BuildService(blocked: false, autoApproveForUser: false);

        await service.Instance.ProcessInboundAsync("alice", """
        {
          "id":"https://remote.example/activities/2",
          "type":"Follow",
          "actor":"https://remote.example/users/bob"
        }
        """);

        Assert.Single(service.ActivityRepository.Inbound);
        Assert.Single(service.FollowRequestRepository.Items);
        Assert.False(service.FollowRequestRepository.Items[0].Approved);
        Assert.Equal("https://remote.example/users/bob/inbox", service.FollowRequestRepository.Items[0].RemoteInbox);
    }

    [Fact]
    public async Task ProcessInboundAsync_FollowerFollowingAgain_IsAnsweredAgain_ButNotTwiceForOneFollow()
    {
        // As servers do after a Move: an existing follower sends a new Follow. The account approves by hand, but
        // this follower was approved already, so they stay a follower and get an Accept for the new Follow.
        var service = BuildService(blocked: false, autoApproveForUser: false);
        service.FollowRequestRepository.Items.Add(new FollowRequest
        {
            RemoteActorId = "https://remote.example/users/bob",
            RemoteInbox = "https://remote.example/users/bob/inbox",
            ActivityId = "https://remote.example/activities/1",
            Approved = true,
            ApprovedUtc = DateTimeOffset.UtcNow.AddDays(-1)
        });
        const string Follow = """
        {
          "id":"https://remote.example/activities/2",
          "type":"Follow",
          "actor":"https://remote.example/users/bob"
        }
        """;

        await service.Instance.ProcessInboundAsync("alice", Follow);
        await service.Instance.ProcessInboundAsync("alice", Follow);

        var follow = Assert.Single(service.FollowRequestRepository.Items);
        Assert.True(follow.Approved);
        var accept = Assert.Single(service.ActivityRepository.Outbound, x => x.Type == "Accept");
        Assert.Contains("https://remote.example/activities/2", accept.PayloadJson);
        Assert.Equal(follow.ResponseActivityId("accept"), accept.ActivityId);
    }

    [Fact]
    public async Task ProcessInboundAsync_UndoFollow_RemovesExistingFollow()
    {
        var service = BuildService(blocked: false, autoApproveForUser: false);

        await service.Instance.ProcessInboundAsync("alice", """
        {
          "id":"https://remote.example/activities/undo-1",
          "type":"Undo",
          "actor":"https://remote.example/users/bob",
          "object": {
            "type":"Follow",
            "id":"https://remote.example/activities/2"
          }
        }
        """);

        Assert.Equal(1, service.FollowRequestRepository.RemoveCalls);
    }

    [Fact]
    public async Task ProcessInboundAsync_BlockedUser_DropsMessage()
    {
        var service = BuildService(blocked: false, blockedUser: "https://remote.example/users/bob");

        await service.Instance.ProcessInboundAsync("alice", """
        {
          "id":"https://remote.example/activities/3",
          "type":"Follow",
          "actor":"https://remote.example/users/bob"
        }
        """);

        Assert.Empty(service.ActivityRepository.Inbound);
        Assert.Empty(service.FollowRequestRepository.Items);
    }

    [Fact]
    public async Task ProcessInboundAsync_AutoApproveEnabledOnUser_QueuesAcceptActivity()
    {
        var service = BuildService(blocked: false, autoApproveForUser: true);

        await service.Instance.ProcessInboundAsync("alice", """
        {
          "id":"https://remote.example/activities/4",
          "type":"Follow",
          "actor":"https://remote.example/users/bob"
        }
        """);

        Assert.Single(service.FollowRequestRepository.Items);
        Assert.True(service.FollowRequestRepository.Items[0].Approved);
        Assert.Single(service.ActivityRepository.Outbound);
        Assert.Equal("Accept", service.ActivityRepository.Outbound[0].Type);
    }

    [Fact]
    public async Task ProcessInboundAsync_Flag_CreatesModerationReportAndQueuesAdminEmail()
    {
        var service = BuildService(blocked: false, autoApproveForUser: false);

        await service.Instance.ProcessInboundAsync("alice", """
        {
          "id":"https://remote.example/activities/flag-1",
          "type":"Flag",
          "actor":"https://remote.example/users/mod",
          "object":"https://remote.example/posts/123",
          "content":"copyright violation"
        }
        """);

        Assert.Single(service.ModerationRepository.Items);
        Assert.Equal("copyright violation", service.ModerationRepository.Items[0].Reason);
        Assert.Single(service.EmailNotificationService.RemoteReportCalls);
        Assert.Equal("https://remote.example/users/mod", service.EmailNotificationService.RemoteReportCalls[0].remoteActorId);
        Assert.Equal("https://remote.example/posts/123", service.EmailNotificationService.RemoteReportCalls[0].remoteTargetId);
    }

    private static TestContext BuildService(bool blocked, bool autoApproveForUser = false, string? blockedUser = null, BlockedDomain? domainRule = null)
    {
        var userRepository = new FakeUserRepository(autoApproveForUser);
        var activityRepository = new FakeActivityRepository();
        var followRepository = new FakeFollowRequestRepository();
        var blockedRepository = new FakeBlockedDomainRepository(domainRule ?? (blocked ? new BlockedDomain { Domain = "remote.example" } : null));
        var blockedUserRepository = new FakeBlockedUserRepository(blockedUser);
        var moderationRepository = new FakeModerationRepository();
        var emailNotificationService = new FakeEmailNotificationService();
        var contextAccessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        contextAccessor.HttpContext.Request.Scheme = "https";
        contextAccessor.HttpContext.Request.Host = new HostString("studiofed.example");

        var service = new FederationInboxService(
            userRepository,
            followRepository,
            blockedRepository,
            blockedUserRepository,
            moderationRepository,
            emailNotificationService,
            activityRepository,
            new ActivityPubService(),
            contextAccessor,
            new PublicUrls(Microsoft.Extensions.Options.Options.Create(new Studiofed.Web.Options.FederationOptions())),
            new NoFollows(),
            new StubRemoteActors());

        return new TestContext(service, activityRepository, followRepository, moderationRepository, emailNotificationService);
    }

    private sealed record TestContext(
        FederationInboxService Instance,
        FakeActivityRepository ActivityRepository,
        FakeFollowRequestRepository FollowRequestRepository,
        FakeModerationRepository ModerationRepository,
        FakeEmailNotificationService EmailNotificationService);

    private sealed class FakeUserRepository : IUserRepository
    {
        private readonly bool _autoApproveForUser;

        public FakeUserRepository(bool autoApproveForUser)
        {
            _autoApproveForUser = autoApproveForUser;
        }

        public Task<LocalUser?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult<LocalUser?>(new LocalUser { Id = id, Username = "alice", DisplayName = "alice", Summary = string.Empty, AutoApproveFollows = _autoApproveForUser });

        public Task<LocalUser?> FindByUsernameAsync(string username, CancellationToken cancellationToken = default)
            => Task.FromResult<LocalUser?>(new LocalUser { Username = username, DisplayName = username, Summary = string.Empty, AutoApproveFollows = _autoApproveForUser });

        public Task<LocalUser?> FindByEmailAsync(string email, CancellationToken cancellationToken = default)
            => Task.FromResult<LocalUser?>(new LocalUser { Username = "alice", Email = email, DisplayName = "alice", Summary = string.Empty, AutoApproveFollows = _autoApproveForUser });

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

        public List<FederatedActivity> Inbound { get; } = [];
        public List<FederatedActivity> Outbound { get; } = [];

        public Task<FederatedActivity> AddInboundAsync(FederatedActivity activity, CancellationToken cancellationToken = default)
        {
            Inbound.Add(activity);
            return Task.FromResult(activity);
        }

        public Task<FederatedActivity> AddOutboundAsync(FederatedActivity activity, CancellationToken cancellationToken = default)
        {
            Outbound.Add(activity);
            return Task.FromResult(activity);
        }

        public Task<bool> HasOutboundAsync(string activityId, CancellationToken cancellationToken = default)
            => Task.FromResult(Outbound.Any(x => x.ActivityId == activityId));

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

        public List<FollowRequest> Items { get; } = [];
        public int RemoveCalls { get; private set; }

        public Task<FollowRequest?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult<FollowRequest?>(Items.FirstOrDefault(x => x.Id == id));

        public Task<FollowRequest> UpsertPendingAsync(FollowRequest request, CancellationToken cancellationToken = default)
        {
            // As the real repository: a follower who follows again stays approved. (The fake users get new ids on
            // every lookup, so this matches on the follower alone.)
            var existing = Items.FirstOrDefault(x => x.RemoteActorId == request.RemoteActorId);
            if (existing is { Approved: true, Rejected: false })
            {
                existing.ActivityId = request.ActivityId;
                return Task.FromResult(existing);
            }

            if (existing is not null)
            {
                Items.Remove(existing);
            }

            Items.Add(request);
            return Task.FromResult(request);
        }

        public Task<IReadOnlyList<FollowRequest>> ListPendingAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>(Items);

        public Task<IReadOnlyList<FollowRequest>> ListPendingForUserAsync(Guid localUserId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>(Items.Where(x => x.LocalUserId == localUserId && !x.Approved && !x.Rejected).Take(limit).ToList());

        public Task<FollowRequest?> ApproveAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult<FollowRequest?>(Items.FirstOrDefault(x => x.Id == id));

        public Task<FollowRequest?> ApproveForUserAsync(Guid id, Guid localUserId, CancellationToken cancellationToken = default)
            => Task.FromResult<FollowRequest?>(Items.FirstOrDefault(x => x.Id == id && x.LocalUserId == localUserId));

        public Task<FollowRequest?> RejectAsync(Guid id, string? reason, CancellationToken cancellationToken = default)
            => Task.FromResult<FollowRequest?>(Items.FirstOrDefault(x => x.Id == id));

        public Task<FollowRequest?> RejectForUserAsync(Guid id, Guid localUserId, string? reason, CancellationToken cancellationToken = default)
            => Task.FromResult<FollowRequest?>(Items.FirstOrDefault(x => x.Id == id && x.LocalUserId == localUserId));

        public Task<bool> RemoveByRemoteActorAsync(Guid localUserId, string remoteActorId, CancellationToken cancellationToken = default)
        {
            RemoveCalls += 1;
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<FollowRequest>> ListApprovedForUserAsync(string username, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>(Items.Where(x => x.Approved).ToList());

        public Task<IReadOnlyList<FollowRequest>> ListApprovedForUserAsync(Guid localUserId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>(Items.Where(x => x.LocalUserId == localUserId && x.Approved).Take(limit).ToList());
    }

    // The block every actor's server gets, if any.
    private sealed class FakeBlockedDomainRepository(BlockedDomain? rule) : IBlockedDomainRepository
    {
        public Task<BlockedDomain?> RuleForAsync(string hostOrUri, CancellationToken cancellationToken = default)
            => Task.FromResult(rule);

        public Task<bool> IsBlockedAsync(string hostOrUri, CancellationToken cancellationToken = default)
            => Task.FromResult(rule?.Severity == DomainBlockSeverity.Suspend);

        public Task<IReadOnlyList<BlockedDomain>> ListAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<BlockedDomain>>(new List<BlockedDomain>());
    }

    private sealed class FakeBlockedUserRepository(string? blockedActorId) : IBlockedUserRepository
    {
        public Task<BlockedUser> AddAsync(string remoteActorId, string reason, bool shadowSilence, CancellationToken cancellationToken = default)
            => Task.FromResult(new BlockedUser { RemoteActorId = remoteActorId, Reason = reason, ShadowSilence = shadowSilence });

        public Task<bool> IsBlockedAsync(string remoteActorId, CancellationToken cancellationToken = default)
            => Task.FromResult(string.Equals(remoteActorId, blockedActorId, StringComparison.Ordinal));

        public Task<BlockedUser?> FindAsync(string remoteActorId, CancellationToken cancellationToken = default)
            => Task.FromResult<BlockedUser?>(
                string.Equals(remoteActorId, blockedActorId, StringComparison.Ordinal)
                    ? new BlockedUser { RemoteActorId = remoteActorId, Reason = "blocked", ShadowSilence = false }
                    : null);

        public Task<IReadOnlyList<BlockedUser>> ListAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<BlockedUser>>(new List<BlockedUser>());
    }

    private sealed class FakeModerationRepository : IModerationRepository
    {
        public List<ModerationReport> Items { get; } = [];

        public Task<ModerationReport> AddReportAsync(ModerationReport report, CancellationToken cancellationToken = default)
        {
            Items.Add(report);
            return Task.FromResult(report);
        }

        public Task<IReadOnlyList<ModerationReport>> ListReportsAsync(string? status, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ModerationReport>>(Items);

        public Task<ModerationReport?> ResolveReportAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult<ModerationReport?>(Items.FirstOrDefault(x => x.Id == id));
    }

    private sealed class FakeEmailNotificationService : IEmailNotificationService
    {
        public Task QueueEmailConfirmationAsync(string email, string username, string confirmLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueEmailChangeAsync(string newEmail, string username, string confirmLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueEmailChangeNoticeAsync(string currentEmail, string username, string newEmail, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueSignUpForReviewAsync(SignUp signUp, bool answered, string reviewLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueSignUpApprovedAsync(string email, string username, string signInLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueSignUpRejectedAsync(string email, string username, string? message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueSignUpQuestionAsync(string email, string username, string message, string replyLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> QueuePolicyChangeAsync(string email, string username, string title, DateOnly? effectiveDate, string? changelog, string pageLink, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public List<(ModerationReport report, string remoteActorId, string? remoteTargetId)> RemoteReportCalls { get; } = [];

        public Task QueuePasswordResetAsync(LocalUser user, string resetToken, DateTimeOffset expiresUtc, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task QueueRemoteModerationReportAsync(ModerationReport report, string remoteActorId, string? remoteTargetId, CancellationToken cancellationToken = default)
        {
            RemoteReportCalls.Add((report, remoteActorId, remoteTargetId));
            return Task.CompletedTask;
        }
    }
}


