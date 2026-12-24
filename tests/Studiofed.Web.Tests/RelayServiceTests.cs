using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;

namespace Studiofed.Web.Tests;

public sealed class RelayServiceTests
{
    [Theory]
    [InlineData(true, "Accept")]
    [InlineData(false, "Reject")]
    public async Task ProcessRelayInboxAsync_AnswersAFollow_AndRecordsNothing(bool followed, string answer)
    {
        var repo = new FakeRelaySubscriptionRepository();
        if (followed)
        {
            repo.Subscriptions.Add(new RelaySubscription { RelayActorId = "https://relay.example/actor", RelayInbox = "https://relay.example/inbox", FollowActivityId = "relay-follow" });
        }

        var activityRepo = new FakeActivityRepository();
        var service = BuildService(repo, activityRepo, enabled: true);

        // The inbox it names isn't used: the actor's own is.
        await service.ProcessRelayInboxAsync(BuildRequest(), """
        {
          "id": "https://relay.example/activities/1",
          "type": "Follow",
          "actor": "https://relay.example/actor",
          "object": "https://gallery.example/actor",
          "inbox": "https://elsewhere.example/inbox"
        }
        """);

        Assert.Equal(followed ? 1 : 0, repo.Subscriptions.Count);
        var sent = Assert.Single(activityRepo.Outbound);
        Assert.Equal((answer, "https://relay.example/actor/inbox"), (sent.Type, sent.DestinationInbox));
        Assert.Contains("https://relay.example/activities/1", sent.PayloadJson);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("relay-follow", 1)]
    public async Task ProcessRelayInboxAsync_Undo_RemovesOnlyARelayWeDontFollow(string? followId, int left)
    {
        var repo = new FakeRelaySubscriptionRepository();
        repo.Subscriptions.Add(new RelaySubscription { RelayActorId = "https://relay.example/actor", RelayInbox = "https://relay.example/inbox", FollowActivityId = followId });
        var service = BuildService(repo, new FakeActivityRepository(), enabled: true);

        await service.ProcessRelayInboxAsync(BuildRequest(), """
        {
          "type": "Undo",
          "actor": "https://relay.example/actor"
        }
        """);

        Assert.Equal(left, repo.Subscriptions.Count);
    }

    [Fact]
    public async Task ListRelayInboxesAsync_MergesConfiguredAndSubscribed_WhenEnabled()
    {
        var repo = new FakeRelaySubscriptionRepository();
        repo.Subscriptions.Add(new RelaySubscription { RelayActorId = "https://relay-a.example/actor", RelayInbox = "https://relay-a.example/inbox", FollowActivityId = "relay-follow" });
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions
        {
            DefaultAdminUsername = "admin",
            RelayEnabled = true,
            RelayInboxes = ["https://relay-b.example/inbox", "https://relay-a.example/inbox"]
        });

        var service = new RelayService(options, new TestRelayParticipationStore { Enabled = true }, repo, new FakeActivityRepository());

        var inboxes = await service.ListRelayInboxesAsync();

        Assert.Equal(2, inboxes.Count);
        Assert.Contains("https://relay-a.example/inbox", inboxes);
        Assert.Contains("https://relay-b.example/inbox", inboxes);
    }

    private static RelayService BuildService(FakeRelaySubscriptionRepository repo, FakeActivityRepository activityRepo, bool enabled)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions
        {
            DefaultAdminUsername = "admin",
            RelayEnabled = enabled,
            RelayInboxes = []
        });

        return new RelayService(options, new TestRelayParticipationStore { Enabled = enabled }, repo, activityRepo, new StubRemoteActors());
    }

    private static HttpRequest BuildRequest()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("gallery.example");
        return context.Request;
    }

    private sealed class TestRelayParticipationStore : IRelayParticipationStore
    {
        public bool Enabled { get; set; }

        public Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default) => Task.FromResult(Enabled);

        public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        {
            Enabled = enabled;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRelaySubscriptionRepository : IRelaySubscriptionRepository
    {
        public List<RelaySubscription> Subscriptions { get; } = [];

        public Task<bool> IsFollowedAsync(string actorId, CancellationToken cancellationToken = default)
            => Task.FromResult(Subscriptions.Any(x => x.RelayActorId == actorId && x.FollowActivityId is not null));

        public Task<IReadOnlyList<string>> ListUnusedInboxesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> RemoveFollowerAsync(string relayActorId, CancellationToken cancellationToken = default)
            => Task.FromResult(Subscriptions.RemoveAll(x => x.RelayActorId == relayActorId && x.FollowActivityId is null) > 0);

        public Task<IReadOnlyList<RelaySubscription>> ListActiveAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RelaySubscription>>([.. Subscriptions.AsQueryable().Where(RelaySubscription.IsActive).Take(limit)]);
    }

    private sealed class FakeActivityRepository : IActivityRepository
    {
        public Task<bool> RemoveOutboundAsync(string activityId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public List<FederatedActivity> Outbound { get; } = [];

        public Task<FederatedActivity> AddInboundAsync(FederatedActivity activity, CancellationToken cancellationToken = default)
            => Task.FromResult(activity);

        public Task<FederatedActivity> AddOutboundAsync(FederatedActivity activity, CancellationToken cancellationToken = default)
        {
            Outbound.Add(activity);
            return Task.FromResult(activity);
        }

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
}

