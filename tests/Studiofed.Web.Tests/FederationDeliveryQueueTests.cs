using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

// The delivery worker sends a batch in parallel, within the Federation:Delivery* limits. It used to send 25 at a time,
// one after another, and wait 10 s between batches even with a backlog: a post to 359 inboxes took over two minutes.
public sealed class FederationDeliveryQueueTests
{
    [Theory]
    [InlineData("Create")]
    [InlineData("Update")]
    public async Task ADeliveryTakenDuringAnEdit_GoesOutAsThePostIsNow_IfItsTriedAgain(string type)
    {
        var db = TestInbox.NewDb();
        var taken = DateTimeOffset.UtcNow.AddMinutes(5);
        db.FederatedActivities.Add(new FederatedActivity
        {
            ActivityId = "a",
            Username = "alice",
            Type = type,
            ObjectKey = "post",
            PayloadJson = "old",
            Direction = ActivityDirection.Outbound,
            DestinationInbox = "https://remote.example/inbox",
            DeliveryStatus = "failed:503",
            DeliveryAttempts = 3,
            ClaimedUntilUtc = taken
        });
        await db.SaveChangesAsync();

        var refreshed = await new PostgresActivityRepository(db).RefreshWaitingAsync("post", "new Create", "new Update");
        await db.SaveChangesAsync();

        // The old one may be on its way, so an Update still has to follow.
        Assert.Empty(refreshed);
        var row = await db.FederatedActivities.AsNoTracking().SingleAsync();
        Assert.Equal(($"new {type}", 3, taken, "failed:503"), (row.PayloadJson, row.DeliveryAttempts, row.ClaimedUntilUtc!.Value, row.DeliveryStatus));
    }

    [Fact]
    public async Task DeliverAll_KeepsWithinTheOverallAndPerServerLimits()
    {
        var activities = Enumerable.Range(0, 40).Select(i => Activity($"https://server{i % 4}.example/users/u{i}/inbox")).ToList();
        var running = 0;
        var peak = 0;
        var perHost = new ConcurrentDictionary<string, int>();
        var perHostPeak = new ConcurrentDictionary<string, int>();

        var delivered = await FederationDeliveryBackgroundService.DeliverAllAsync(activities, 5, 2, async (activity, _) =>
        {
            var host = new Uri(activity.DestinationInbox!).Host;
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref peak, now);
            var onHost = perHost.AddOrUpdate(host, 1, (_, n) => n + 1);
            perHostPeak.AddOrUpdate(host, onHost, (_, n) => Math.Max(n, onHost));
            await Task.Delay(10, CancellationToken.None);
            perHost.AddOrUpdate(host, 0, (_, n) => n - 1);
            Interlocked.Decrement(ref running);
            return true;
        }, CancellationToken.None);

        Assert.Equal(40, delivered);
        Assert.InRange(peak, 2, 5);
        Assert.All(perHostPeak.Values, n => Assert.InRange(n, 1, 2));
    }

    [Fact]
    public async Task DeliverAll_SendsToOneInbox_OneAtATime_InOrder()
    {
        const string inbox = "https://social.example/users/bob/inbox";
        var activities = new[] { "Create", "Update", "Delete" }.Select(type => Activity(inbox, type))
            .Concat(Enumerable.Range(0, 6).Select(i => Activity($"https://social.example/users/u{i}/inbox")))
            .ToList();
        var seen = new ConcurrentQueue<string>();
        var onInbox = 0;
        var overlapped = false;

        await FederationDeliveryBackgroundService.DeliverAllAsync(activities, 8, 4, async (activity, _) =>
        {
            if (activity.DestinationInbox == inbox)
            {
                overlapped |= Interlocked.Increment(ref onInbox) > 1;
                seen.Enqueue(activity.Type);
                await Task.Delay(15, CancellationToken.None);
                Interlocked.Decrement(ref onInbox);
            }

            return true;
        }, CancellationToken.None);

        Assert.False(overlapped);
        Assert.Equal(["Create", "Update", "Delete"], seen);
    }

    [Fact]
    public async Task DeliverAll_CountsOnlyAccepted_AndHandlesNothingToDo()
    {
        Assert.Equal(0, await FederationDeliveryBackgroundService.DeliverAllAsync([], 8, 2, (_, _) => Task.FromResult(true), CancellationToken.None));

        var activities = Enumerable.Range(0, 6).Select(i => Activity($"https://a.example/users/u{i}/inbox")).ToList();
        var delivered = await FederationDeliveryBackgroundService.DeliverAllAsync(activities, 8, 2,
            (activity, _) => Task.FromResult(activities.IndexOf(activity) % 2 == 0), CancellationToken.None);
        Assert.Equal(3, delivered);
    }

    [Fact]
    public async Task ClaimPending_ComesBackOldestFirst_AndHeld()
    {
        var db = TestInbox.NewDb();
        var start = DateTimeOffset.UtcNow.AddMinutes(-10);
        foreach (var (type, minutes) in new[] { ("Delete", 3), ("Create", 1), ("Update", 2) })
        {
            var activity = Activity("https://social.example/users/bob/inbox", type);
            activity.CreatedUtc = start.AddMinutes(minutes);
            db.FederatedActivities.Add(activity);
        }

        await db.SaveChangesAsync();
        var delivery = new FederationDeliveryService(new PostgresActivityRepository(db), null!, null!, null!, null!, null!, null!, null!,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FederationDeliveryService>.Instance, null!);

        var claimed = await delivery.ClaimPendingAsync(15, 2);

        Assert.Equal(["Create", "Update", "Delete"], claimed.Select(x => x.Type));
        Assert.All(claimed, x => Assert.True(x.ClaimedUntilUtc > DateTimeOffset.UtcNow.AddMinutes(19)));
        Assert.Empty(await delivery.ClaimPendingAsync(15, 2));
    }

    [Theory]
    [InlineData(25, 1, 20)]   // the old serial batch: 25 × 30 s × 1.5 is under the 20 minute floor
    [InlineData(50, 2, 20)]
    [InlineData(500, 1, 375)] // one server, all timing out: 500 × 30 s × 1.5
    public void Lease_OutlastsTheWorstCase(int batch, int perHost, int minutes)
        => Assert.Equal(TimeSpan.FromMinutes(minutes), FederationDeliveryService.Lease(batch, perHost));

    [Fact]
    public void Defaults_AreFasterThanBefore()
    {
        var options = new FederationOptions();
        Assert.Equal((50, 8, 2, 10), (options.DeliveryBatchSize, options.DeliveryConcurrency, options.DeliveryPerHostConcurrency, options.DeliveryIdleSeconds));
    }

    [Theory]
    [InlineData("DeliveryBatchSize", "0")]
    [InlineData("DeliveryBatchSize", "501")]
    [InlineData("DeliveryConcurrency", "65")]
    [InlineData("DeliveryPerHostConcurrency", "0")]
    [InlineData("DeliveryIdleSeconds", "301")]
    public void OutOfRangeSettings_AreRefusedAtStart(string key, string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [$"Federation:{key}"] = value })
            .Build();
        using var provider = new ServiceCollection().AddFederationOptions(configuration).BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<FederationOptions>>().Value);
        Assert.Contains("Federation:DeliveryBatchSize must be 1-500", error.Message);
    }

    private static FederatedActivity Activity(string inbox, string type = "Create") => new()
    {
        ActivityId = Guid.NewGuid().ToString(),
        Username = "alice",
        Type = type,
        PayloadJson = "{}",
        Direction = ActivityDirection.Outbound,
        DestinationInbox = inbox
    };

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
