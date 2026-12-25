using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

/// <summary>
/// What keeps several replicas from doing the same work twice: delivery claims and the cluster lock. The Postgres
/// versions (FOR UPDATE SKIP LOCKED, advisory locks) are checked against a real database by hand; these cover the
/// shared rules through the in-memory provider.
/// </summary>
public sealed class ScalingTests
{
    [Fact]
    public async Task Claim_TakesWhatsDueAndFree_AndASecondWorkerGetsNothing()
    {
        await using var db = TestInbox.NewDb();
        var now = DateTimeOffset.UtcNow;
        var fresh = Outbound("fresh");
        var dueRetry = Outbound("due-retry", status: "failed:500", attempts: 1, nextRetry: now.AddMinutes(-1));
        var expiredClaim = Outbound("expired-claim", claimedUntil: now.AddMinutes(-1));
        var notYet = Outbound("not-yet", nextRetry: now.AddMinutes(5));
        var retryLater = Outbound("retry-later", status: "failed:500", attempts: 1, nextRetry: now.AddMinutes(5));
        var givenUp = Outbound("given-up", status: "failed:500", attempts: DeliveryRetries.MaxAttempts, nextRetry: now.AddMinutes(-1));
        var held = Outbound("held", claimedUntil: now.AddMinutes(5));
        var delivered = Outbound("delivered", status: "delivered");
        var outboxEntry = Outbound("outbox", inbox: null);
        db.FederatedActivities.AddRange(fresh, dueRetry, expiredClaim, notYet, retryLater, givenUp, held, delivered, outboxEntry);
        await db.SaveChangesAsync();
        var repository = new PostgresActivityRepository(db);

        var first = await repository.ClaimOutboundAsync(25, TimeSpan.FromMinutes(20));
        var second = await repository.ClaimOutboundAsync(25, TimeSpan.FromMinutes(20));

        Assert.Equal(["due-retry", "expired-claim", "fresh"], first.Select(x => x.ActivityId).Order());
        Assert.Empty(second);
        Assert.All(first, x => Assert.True(x.ClaimedUntilUtc > now.AddMinutes(19)));
    }

    [Fact]
    public async Task Claim_LeavesRoomForOtherServers_WhenOneHasALotWaiting()
    {
        await using var db = TestInbox.NewDb();
        for (var i = 0; i < 60; i++)
        {
            var row = Outbound($"dead-{i}", inbox: $"https://dead.example/users/{i}/inbox", nextRetry: DateTimeOffset.UtcNow.AddHours(-1));
            db.FederatedActivities.Add(row);
        }

        db.FederatedActivities.Add(Outbound("other", inbox: "https://up.example/inbox"));
        await db.SaveChangesAsync();
        var repository = new PostgresActivityRepository(db);

        var first = await repository.ClaimOutboundAsync(50, TimeSpan.FromMinutes(20));

        Assert.Equal(11, first.Count);
        Assert.Contains(first, x => x.ActivityId == "other");
        // The rest isn't held back for long.
        Assert.Equal(10, (await repository.ClaimOutboundAsync(50, TimeSpan.FromMinutes(20))).Count);
    }

    [Fact]
    public async Task RecordingAnAttempt_ReleasesTheClaim()
    {
        await using var db = TestInbox.NewDb();
        db.FederatedActivities.AddRange(Outbound("ok"), Outbound("failed"), Outbound("dead"));
        await db.SaveChangesAsync();
        var repository = new PostgresActivityRepository(db);
        var claimed = await repository.ClaimOutboundAsync(25, TimeSpan.FromMinutes(20));

        await repository.MarkDeliveredAsync(claimed.Single(x => x.ActivityId == "ok").Id, true, "202");
        await repository.MarkDeliveredAsync(claimed.Single(x => x.ActivityId == "failed").Id, false, "500");
        await repository.MarkAsDeadLetterAsync(claimed.Single(x => x.ActivityId == "dead").Id, "gone");

        Assert.All(await db.FederatedActivities.AsNoTracking().ToListAsync(), x => Assert.Null(x.ClaimedUntilUtc));
    }

    [Fact]
    public async Task LocalLock_IsHeldUntilReleased()
    {
        var clusterLock = new LocalClusterLock();

        var first = await clusterLock.TryAcquireAsync("sweep");
        Assert.NotNull(first);
        Assert.Null(await clusterLock.TryAcquireAsync("sweep"));
        await using (await clusterLock.TryAcquireAsync("other"))
        {
        }

        var waiting = clusterLock.AcquireAsync("sweep");
        Assert.False(waiting.IsCompleted);
        await first!.DisposeAsync();
        await using var second = await waiting;
        Assert.Null(await clusterLock.TryAcquireAsync("sweep"));
    }

    [Fact]
    public void LockKeys_AreStable_AndDifferByName()
    {
        Assert.Equal(PostgresClusterLock.KeyFor("migrate-and-seed"), PostgresClusterLock.KeyFor("migrate-and-seed"));
        Assert.NotEqual(PostgresClusterLock.KeyFor("migrate-and-seed"), PostgresClusterLock.KeyFor("rendition-sweep"));
    }

    private static FederatedActivity Outbound(
        string id,
        string status = "pending",
        int attempts = 0,
        DateTimeOffset? nextRetry = null,
        DateTimeOffset? claimedUntil = null,
        string? inbox = "https://remote.example/inbox") => new()
        {
            ActivityId = id,
            Username = "alice",
            Type = "Create",
            Direction = ActivityDirection.Outbound,
            DestinationInbox = inbox,
            DeliveryStatus = status,
            DeliveryAttempts = attempts,
            NextRetryUtc = nextRetry,
            ClaimedUntilUtc = claimedUntil
        };
}
