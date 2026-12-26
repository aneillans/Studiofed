using Studiofed.Web.Controllers;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Studiofed.Web.Tests;

public sealed class AdminControllerTests
{
    [Fact]
    public async Task RejectFollow_QueuesRejectActivity()
    {
        var follow = new FollowRequest
        {
            Id = Guid.NewGuid(),
            LocalUserId = Guid.NewGuid(),
            LocalUser = new LocalUser { Username = "alice" },
            RemoteActorId = "https://remote.example/users/bob",
            RemoteInbox = "https://remote.example/inbox",
            ActivityId = "https://remote.example/activities/follow-1"
        };

        var followRepo = new FakeFollowRequestRepository { Rejected = follow };
        var activityRepo = new FakeActivityRepository();
        var controller = BuildController(followRepo, activityRepo);

        var result = await controller.RejectFollow(follow.Id, new RejectFollowRequest("nope"), CancellationToken.None);

        Assert.IsType<AcceptedResult>(result);
        Assert.Single(activityRepo.Outbound);
        Assert.Equal("Reject", activityRepo.Outbound[0].Type);
    }

    [Fact]
    public async Task BlockUser_CreatesBlockedUserEntry()
    {
        var blockedUserRepo = new FakeBlockedUserRepository();
        var controller = BuildController(blockedUserRepository: blockedUserRepo);

        var result = await controller.BlockUser(new BlockUserRequest("https://remote.example/users/bob", "abuse", true), CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.NotNull(ok.Value);
        Assert.Single(blockedUserRepo.Items);
        Assert.True(blockedUserRepo.Items[0].ShadowSilence);
    }

    // The newest activities are all received ones, as on a busy server.
    private static async Task<Data.AppDbContext> BusyQueueAsync()
    {
        var db = TestInbox.NewDb();
        var now = DateTimeOffset.UtcNow;
        FederatedActivity Outbound(string id, string type, string status, string? inbox) => new() { ActivityId = id, Type = type, DeliveryStatus = status, DestinationInbox = inbox, Direction = ActivityDirection.Outbound, Username = "alice", CreatedUtc = now.AddDays(-1) };
        db.FederatedActivities.AddRange(
            Outbound("fanout-1", "ProfileUpdateFanout", "pending", null),
            Outbound("dead-1", "Create", "dead_letter:http_500", "https://remote.example/inbox"),
            Outbound("failed-1", "Create", "failed:http_500", "https://remote.example/inbox"),
            Outbound("cancelled-1", "Create", "cancelled", "https://remote.example/inbox"),
            // An outbox entry, never delivered.
            Outbound("outbox-1", "Create", "pending", null));
        db.FederatedActivities.AddRange(Enumerable.Range(0, 20).Select(i => new FederatedActivity { ActivityId = $"in-{i}", Type = "Like", Direction = ActivityDirection.Inbound, Username = "alice", CreatedUtc = now }));
        await db.SaveChangesAsync();
        return db;
    }

    [Fact]
    public async Task DeadLetters_AreFound_BehindAnyNumberOfNewerActivities()
    {
        var controller = BuildController(monitor: new PostgresFederationMonitor(await BusyQueueAsync()));

        var ok = Assert.IsType<OkObjectResult>(await controller.DeadLetterActivities(limit: 5));

        Assert.Equal("dead-1", Assert.Single(Json(ok).EnumerateArray()).GetProperty("ActivityId").GetString());
    }

    [Fact]
    public async Task FederationQueue_CountsEveryDelivery_AndListsTheFanoutJobs()
    {
        var controller = BuildController(monitor: new PostgresFederationMonitor(await BusyQueueAsync()));

        var queue = Json(Assert.IsType<OkObjectResult>(await controller.FederationQueue(limit: 5)));

        int Count(string name) => queue.GetProperty(name).GetInt32();
        Assert.Equal((4, 1, 1, 1, 0), (Count("total"), Count("Pending"), Count("Failed"), Count("DeadLetter"), Count("Delivered")));
        var fanout = queue.GetProperty("profileUpdateFanout");
        Assert.Equal((1, 0), (fanout.GetProperty("Pending").GetInt32(), fanout.GetProperty("DeadLetter").GetInt32()));
        Assert.Equal("fanout-1", Assert.Single(fanout.GetProperty("jobs").EnumerateArray()).GetProperty("ActivityId").GetString());
    }

    private static System.Text.Json.JsonElement Json(OkObjectResult result)
        => System.Text.Json.JsonSerializer.SerializeToElement(result.Value);

    private static CreateUserRequest NewUser(string? password, string? email = null)
        => new("bob", "Bob", string.Empty, IsAdmin: false, Email: email, Password: password);

    [Fact]
    public async Task CreateUser_WithAPasswordThatsTooShort_LeavesNoAccount_SoItCanBeTriedAgain()
    {
        var db = TestInbox.NewDb();
        var controller = BuildController(users: new PostgresUserRepository(db));

        var refused = Assert.IsAssignableFrom<ObjectResult>(await controller.CreateUser(NewUser("short"), default));

        Assert.Contains("at least 12 characters", Assert.IsAssignableFrom<ProblemDetails>(refused.Value).Detail);
        Assert.Empty(db.LocalUsers);
        Assert.IsType<CreatedResult>(await controller.CreateUser(NewUser("correct horse battery"), default));
        Assert.True(Passwords.Verify("correct horse battery", Assert.Single(db.LocalUsers).PasswordHash!));
    }

    [Fact]
    public async Task CreateUser_WithoutAPassword_StillMakesTheAccount_AndANameOrAddressInUseIsRefused()
    {
        var db = TestInbox.NewDb();
        var controller = BuildController(users: new PostgresUserRepository(db));

        Assert.IsType<CreatedResult>(await controller.CreateUser(NewUser(password: null, email: "Bob@example.com"), default));

        Assert.True(string.IsNullOrEmpty(Assert.Single(db.LocalUsers).PasswordHash));
        Assert.IsType<ConflictObjectResult>(await controller.CreateUser(NewUser(password: null) with { Username = " BOB " }, default));
        Assert.IsType<ConflictObjectResult>(await controller.CreateUser(NewUser(password: null, email: "bob@example.com") with { Username = "robert" }, default));
        Assert.Single(db.LocalUsers);
    }

    [Fact]
    public async Task BlockingAgain_ChangesTheReason_AndWhetherItsOnlyALimit()
    {
        var db = TestInbox.NewDb();
        var blocks = TestAccountBlocks.For(db);
        var first = await blocks.AddAsync(InteractionKit.Request(), "https://remote.example/users/bob", "spam", shadowSilence: true);

        var again = await blocks.AddAsync(InteractionKit.Request(), " https://remote.example/users/bob ", "abuse", shadowSilence: false);

        Assert.Equal((first.Id, "abuse", false), (again.Id, again.Reason, again.ShadowSilence));
        Assert.Single(db.BlockedUsers);
    }

    [Fact]
    public async Task RequeueFederationJob_RequeuesDeadLetterFanoutJob()
    {
        var jobId = Guid.NewGuid();
        var activityRepo = new FakeActivityRepository
        {
            Recent =
            [
                new FederatedActivity
                {
                    Id = jobId,
                    Direction = ActivityDirection.Outbound,
                    Type = "ProfileUpdateFanout",
                    DeliveryStatus = "dead_letter:ProfileUpdateFanoutFailed:Exception"
                }
            ]
        };
        var controller = BuildController(activityRepository: activityRepo);

        var result = await controller.RequeueFederationJob(jobId, new RequeueFederationJobRequest(), CancellationToken.None);

        Assert.IsType<AcceptedResult>(result);
        Assert.Single(activityRepo.Requeued);
        Assert.Equal(jobId, activityRepo.Requeued[0].id);
    }

    [Fact]
    public async Task RequeueFederationJob_RejectsNonDeadLetterJob()
    {
        var jobId = Guid.NewGuid();
        var activityRepo = new FakeActivityRepository
        {
            Recent =
            [
                new FederatedActivity
                {
                    Id = jobId,
                    Direction = ActivityDirection.Outbound,
                    Type = "ProfileUpdateFanout",
                    DeliveryStatus = "pending"
                }
            ]
        };
        var controller = BuildController(activityRepository: activityRepo);

        var result = await controller.RequeueFederationJob(jobId, new RequeueFederationJobRequest(), CancellationToken.None);

        Assert.IsType<ConflictObjectResult>(result);
    }

    [Theory]
    [InlineData(false, null, UserRole.User)]
    [InlineData(true, null, UserRole.Admin)]
    [InlineData(false, UserRole.Moderator, UserRole.Moderator)]
    [InlineData(true, UserRole.User, UserRole.User)]
    public async Task CreateUser_GivesTheRole_PreferringRoleOverIsAdmin(bool isAdmin, UserRole? role, UserRole expected)
    {
        var users = new FakeUserRepository();
        var controller = BuildController(users: users);

        Assert.IsType<CreatedResult>(await controller.CreateUser(new CreateUserRequest("carol", "Carol", "", isAdmin, Role: role), CancellationToken.None));

        Assert.Equal(expected, Assert.Single(users.Created).Role);
    }

    [Fact]
    public void Roles_ReadAndWriteAsNames_IncludingTheOptionalRoleOfANewUser()
    {
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);

        var request = System.Text.Json.JsonSerializer.Deserialize<CreateUserRequest>("""{"username":"carol","displayName":"","summary":"","isAdmin":false,"role":"Moderator"}""", web);
        var role = System.Text.Json.JsonSerializer.Deserialize<SetRoleRequest>("""{"role":"Admin"}""", web);

        Assert.Equal(UserRole.Moderator, request!.Role);
        Assert.Equal(UserRole.Admin, role!.Role);
        Assert.Contains("\"role\":\"Moderator\"", System.Text.Json.JsonSerializer.Serialize(new { Role = UserRole.Moderator }, web));
    }

    [Fact]
    public async Task CreateUser_RejectsInvalidUsernames()
    {
        var result = await BuildController().CreateUser(new CreateUserRequest("bad name", "Bad", "", false), CancellationToken.None);

        Assert.IsType<ObjectResult>(result);
    }

    [Fact]
    public async Task RelaySubscriptions_CanBeAdded_Listed_AndRemoved()
    {
        var db = TestInbox.NewDb();
        var options = Microsoft.Extensions.Options.Options.Create(new Studiofed.Web.Options.FederationOptions { PublicBaseUrl = "https://studiofed.example" });
        var follows = new RelayFollows(db, new PostgresActivityRepository(db), new PublicUrls(options), options);
        var controller = BuildController(relayFollows: follows);

        Assert.IsType<ObjectResult>(await controller.SubscribeToRelay(new RelaySubscribeRequest("not a url"), CancellationToken.None));
        var added = Assert.IsType<AcceptedResult>(await controller.SubscribeToRelay(new RelaySubscribeRequest("https://relay.example/inbox"), CancellationToken.None));
        var id = System.Text.Json.JsonSerializer.SerializeToElement(added.Value).GetProperty("Id").GetGuid();

        var status = System.Text.Json.JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await controller.RelayStatus(cancellationToken: CancellationToken.None)).Value);
        var row = Assert.Single(status.GetProperty("subscriptions").EnumerateArray());
        Assert.Equal("pending", row.GetProperty("state").GetString());
        Assert.True(row.GetProperty("followedByUs").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, row.GetProperty("relayActorId").ValueKind);

        db.RelaySubscriptions.Add(new RelaySubscription { RelayActorId = "https://old.example/actor", RelayInbox = "https://old.example/inbox", CreatedUtc = DateTimeOffset.UtcNow.AddDays(-1) });
        await db.SaveChangesAsync();
        status = System.Text.Json.JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await controller.RelayStatus(cancellationToken: CancellationToken.None)).Value);
        var followsUs = status.GetProperty("subscriptions")[1];
        Assert.Equal("inactive", followsUs.GetProperty("state").GetString());
        Assert.IsType<NoContentResult>(await controller.UnsubscribeFromRelay(followsUs.GetProperty("Id").GetGuid(), CancellationToken.None));

        Assert.IsType<NoContentResult>(await controller.UnsubscribeFromRelay(id, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await controller.UnsubscribeFromRelay(id, CancellationToken.None));
        Assert.Empty(db.RelaySubscriptions);
    }

    private static OpsController BuildController(
        IFollowRequestRepository? followRequestRepository = null,
        IActivityRepository? activityRepository = null,
        IBlockedUserRepository? blockedUserRepository = null,
        IRelayFollows? relayFollows = null,
        IUserRepository? users = null,
        IFederationMonitor? monitor = null)
    {
        var controller = new OpsController(
            new AllowAllOpsAuthService(),
            users ?? new FakeUserRepository(),
            followRequestRepository ?? new FakeFollowRequestRepository(),
            blockedUserRepository ?? new FakeBlockedUserRepository(),
            new FakeModerationRepository(),
            new FakeRelayService(),
            new FakeRelayParticipationStore(),
            new ActivityPubService(),
            activityRepository ?? new FakeActivityRepository(),
            new FakeDeliveryRepository(),
            monitor ?? new PostgresFederationMonitor(TestInbox.NewDb()),
            Microsoft.Extensions.Options.Options.Create(new Studiofed.Web.Options.AuthOptions()),
            relayFollows);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("gallery.example");
        return controller;
    }

    private sealed class AllowAllOpsAuthService : IOpsAuthService
    {
        public Task<bool> IsAuthorizedAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> IsStaffAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class FakeUserRepository : IUserRepository
    {
        public Task<LocalUser?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult<LocalUser?>(null);

        public Task<LocalUser?> FindByUsernameAsync(string username, CancellationToken cancellationToken = default)
            => Task.FromResult<LocalUser?>(null);

        public Task<LocalUser?> FindByEmailAsync(string email, CancellationToken cancellationToken = default)
            => Task.FromResult<LocalUser?>(null);

        public List<LocalUser> Created { get; } = [];

        public Task<LocalUser> CreateAsync(LocalUser user, CancellationToken cancellationToken = default)
        {
            Created.Add(user);
            return Task.FromResult(user);
        }

        public Task<LocalUser> UpdateAsync(LocalUser user, CancellationToken cancellationToken = default)
            => Task.FromResult(user);
    }

    private sealed class FakeFollowRequestRepository : IFollowRequestRepository
    {
        public Task<IReadOnlyList<FollowRequest>> ListApprovedPageAsync(Guid localUserId, int skip, int take, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>([]);

        public Task<int> CountApprovedForUserAsync(Guid localUserId, CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        public FollowRequest? Rejected { get; set; }

        public Task<FollowRequest> UpsertPendingAsync(FollowRequest request, Func<FollowRequest, bool, Task>? beforeSave = null, CancellationToken cancellationToken = default)
            => Task.FromResult(request);

        public Task<FollowRequest?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult<FollowRequest?>(null);

        public Task<IReadOnlyList<FollowRequest>> ListPendingAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>(new List<FollowRequest>());

        public Task<IReadOnlyList<FollowRequest>> ListPendingForUserAsync(Guid localUserId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>(new List<FollowRequest>());

        public async Task<FollowRequest?> DecideAsync(Guid id, Guid? localUserId, bool approve, string? reason, Func<FollowRequest, bool, Task> beforeSave, CancellationToken cancellationToken = default)
        {
            if (approve || Rejected is null)
            {
                return null;
            }

            await beforeSave(Rejected, true);
            return Rejected;
        }

        public Task<bool> RemoveByRemoteActorAsync(Guid localUserId, string remoteActorId, Func<FollowRequest, Task>? beforeSave = null, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<IReadOnlyList<FollowRequest>> ListApprovedForUserAsync(string username, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>(new List<FollowRequest>());

        public Task<IReadOnlyList<FollowRequest>> ListApprovedForUserAsync(Guid localUserId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>(new List<FollowRequest>());
    }

    private sealed class FakeBlockedUserRepository : IBlockedUserRepository
    {
        public List<BlockedUser> Items { get; } = [];

        public Task<BlockedUser> AddAsync(HttpRequest request, string remoteActorId, string reason, bool shadowSilence, CancellationToken cancellationToken = default)
        {
            var row = new BlockedUser { RemoteActorId = remoteActorId, Reason = reason, ShadowSilence = shadowSilence };
            Items.Add(row);
            return Task.FromResult(row);
        }

        public Task<BlockedUser?> FindAsync(string remoteActorId, CancellationToken cancellationToken = default)
            => Task.FromResult<BlockedUser?>(Items.FirstOrDefault(x => x.RemoteActorId == remoteActorId));

        public Task<IReadOnlyList<BlockedUser>> ListAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<BlockedUser>>(Items.Take(limit).ToList());
    }

    private sealed class FakeModerationRepository : IModerationRepository
    {
        public Task<ModerationReport> AddReportAsync(ModerationReport report, CancellationToken cancellationToken = default)
            => Task.FromResult(report);

        public Task<IReadOnlyList<ModerationReport>> ListReportsAsync(string? status, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ModerationReport>>(new List<ModerationReport>());

        public Task<(IReadOnlySet<Guid> Posts, IReadOnlyDictionary<Guid, Comment> Comments)> FindReportedAsync(IReadOnlyCollection<ModerationReport> reports, CancellationToken cancellationToken = default)
            => Task.FromResult<(IReadOnlySet<Guid>, IReadOnlyDictionary<Guid, Comment>)>((new HashSet<Guid>(), new Dictionary<Guid, Comment>()));

        public Task<ModerationReport?> ResolveReportAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult<ModerationReport?>(null);
    }

    private sealed class FakeActivityRepository : IActivityRepository
    {
        public Task<bool> RemoveOutboundAsync(string activityId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public List<FederatedActivity> Outbound { get; } = [];
        public IReadOnlyList<FederatedActivity> Recent { get; init; } = [];
        public List<(Guid id, bool resetAttempts)> Requeued { get; } = [];

        public void QueueInbound(FederatedActivity activity)
        {
        }

        public Task<FederatedActivity> AddOutboundAsync(FederatedActivity activity, CancellationToken cancellationToken = default)
        {
            Outbound.Add(activity);
            return Task.FromResult(activity);
        }

        public Task<FederatedActivity?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult<FederatedActivity?>(Recent.FirstOrDefault(x => x.Id == id));

        public Task<IReadOnlyList<FederatedActivity>> ListOutboxAsync(string username, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FederatedActivity>>(new List<FederatedActivity>());

        public Task<IReadOnlyList<FederatedActivity>> ListPendingOutboundAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FederatedActivity>>(new List<FederatedActivity>());

        public Task<IReadOnlyList<FederatedActivity>> ListRecentAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult(Recent.Take(limit).ToList() as IReadOnlyList<FederatedActivity>);

        public Task MarkDeliveredAsync(Guid id, bool success, string? statusMessage, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<FederatedActivity>> ListReadyForRetryAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FederatedActivity>>(new List<FederatedActivity>());

        public Task ScheduleRetryAsync(Guid id, int attemptNumber, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task MarkAsDeadLetterAsync(Guid id, string reason, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> RequeueDeadLetterAsync(Guid id, bool resetAttempts = false, CancellationToken cancellationToken = default)
        {
            Requeued.Add((id, resetAttempts));
            return Task.FromResult(true);
        }
    }

    private sealed class FakeDeliveryRepository : IDeliveryRepository
    {
        public Task<DeliveryLog> LogDeliveryAttemptAsync(Guid federatedActivityId, int attemptNumber, string destinationInbox, bool success, int? httpStatusCode = null, string? errorMessage = null, long? responseTimeMs = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new DeliveryLog { FederatedActivityId = federatedActivityId, AttemptNumber = attemptNumber, DestinationInbox = destinationInbox, Success = success });

        public Task<IReadOnlyList<DeliveryLog>> ListFailedDeliveriesAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DeliveryLog>>(new List<DeliveryLog>());

        public Task<(int totalAttempts, int successCount, double avgResponseTimeMs)> GetDeliveryMetricsAsync(string? destinationInbox = null, CancellationToken cancellationToken = default)
            => Task.FromResult((0, 0, 0d));
    }

    private sealed class FakeRelayService : IRelayService
    {
        public object BuildRelayActor(HttpRequest request, string? publicKeyPem) => new { id = $"{request.Scheme}://{request.Host}/actor" };

        public Task ProcessRelayInboxAsync(HttpRequest request, string payloadJson, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<string>> ListRelayInboxesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(new List<string>());

        public Task<IReadOnlyList<RelaySubscription>> ListSubscriptionsAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RelaySubscription>>(new List<RelaySubscription>());
    }

    private sealed class FakeRelayParticipationStore : IRelayParticipationStore
    {
        public bool Enabled { get; set; }

        public Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default) => Task.FromResult(Enabled);

        public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        {
            Enabled = enabled;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeAuthService : IAuthService
    {
        public Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default)
            => Task.FromResult(new AuthResult(false, "not implemented", null, null));

        public Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default)
            => Task.FromResult<AuthUser?>(null);

        public Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);

        public Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }
}


