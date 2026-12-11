using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;

namespace Studiofed.Web.Tests;

public sealed class RelayServiceTests
{
    [Fact]
    public async Task ProcessRelayInboxAsync_Follow_AddsSubscription_AndQueuesAccept()
    {
        var repo = new FakeRelaySubscriptionRepository();
        var activityRepo = new FakeActivityRepository();
        var service = BuildService(repo, activityRepo, enabled: true);
        var request = BuildRequest();

        await service.ProcessRelayInboxAsync(request, """
        {
          "id": "https://relay.example/activities/1",
          "type": "Follow",
          "actor": "https://relay.example/actor",
          "object": "https://gallery.example/actor",
          "inbox": "https://relay.example/inbox"
        }
        """);

        Assert.Single(repo.Subscriptions);
        Assert.Equal("https://relay.example/inbox", repo.Subscriptions[0].RelayInbox);
        Assert.Single(activityRepo.Outbound);
        Assert.Equal("Accept", activityRepo.Outbound[0].Type);
    }

    [Fact]
    public async Task ProcessRelayInboxAsync_Undo_RemovesSubscription()
    {
        var repo = new FakeRelaySubscriptionRepository();
        repo.Subscriptions.Add(new RelaySubscription { RelayActorId = "https://relay.example/actor", RelayInbox = "https://relay.example/inbox" });
        var service = BuildService(repo, new FakeActivityRepository(), enabled: true);
        var request = BuildRequest();

        await service.ProcessRelayInboxAsync(request, """
        {
          "type": "Undo",
          "actor": "https://relay.example/actor"
        }
        """);

        Assert.Empty(repo.Subscriptions);
    }

    [Fact]
    public async Task ListRelayInboxesAsync_MergesConfiguredAndSubscribed_WhenEnabled()
    {
        var repo = new FakeRelaySubscriptionRepository();
        repo.Subscriptions.Add(new RelaySubscription { RelayActorId = "https://relay-a.example/actor", RelayInbox = "https://relay-a.example/inbox" });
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

        return new RelayService(options, new TestRelayParticipationStore { Enabled = enabled }, repo, activityRepo);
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

        public Task<RelaySubscription> UpsertAsync(string relayActorId, string relayInbox, CancellationToken cancellationToken = default)
        {
            var existing = Subscriptions.FirstOrDefault(x => x.RelayActorId == relayActorId);
            if (existing is not null)
            {
                existing.RelayInbox = relayInbox;
                return Task.FromResult(existing);
            }

            var row = new RelaySubscription { RelayActorId = relayActorId, RelayInbox = relayInbox, Approved = true };
            Subscriptions.Add(row);
            return Task.FromResult(row);
        }

        public Task<bool> RemoveAsync(string relayActorId, CancellationToken cancellationToken = default)
        {
            var removed = Subscriptions.RemoveAll(x => x.RelayActorId == relayActorId);
            return Task.FromResult(removed > 0);
        }

        public Task<IReadOnlyList<RelaySubscription>> ListApprovedAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RelaySubscription>>(Subscriptions.Take(limit).ToList());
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

