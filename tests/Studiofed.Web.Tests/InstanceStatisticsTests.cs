using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Tests;

public sealed class InstanceStatisticsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task EmptyServer_CountsNothing()
    {
        var stats = await new InstanceStatistics(NewDb()).GetAsync(Now);

        Assert.Equal(new InstanceStatisticsSnapshot(0, 0, 0, 0, 0, 0), stats);
    }

    [Fact]
    public async Task Instances_AreDistinctDomains_ActiveWhenHeardFromInTheWindow()
    {
        var db = NewDb();
        // Two accounts on one domain count once; the fresh one makes it active.
        Actor(db, "busy.example", fetched: Now.AddDays(-2));
        Actor(db, "busy.example", fetched: Now.AddDays(-90));
        // Fetched long ago, but a post arrived recently.
        var poster = Actor(db, "posting.example", fetched: Now.AddDays(-90));
        RemotePost(db, poster, received: Now.AddDays(-3));
        // Nothing from it within 30 days.
        var quiet = Actor(db, "quiet.example", fetched: Now.AddDays(-31));
        RemotePost(db, quiet, received: Now.AddDays(-40));
        await db.SaveChangesAsync();

        var stats = await new InstanceStatistics(db).GetAsync(Now);

        Assert.Equal(3, stats.TotalInstances);
        Assert.Equal(2, stats.ActiveInstances);
    }

    [Fact]
    public async Task Posts_CountLocalAndRemote_PastDayByCreationOrArrival()
    {
        var db = NewDb();
        LocalPost(db, created: Now.AddHours(-1));
        LocalPost(db, created: Now.AddHours(-23));
        LocalPost(db, created: Now.AddDays(-2));
        var actor = Actor(db, "remote.example", fetched: Now);
        RemotePost(db, actor, received: Now.AddHours(-5));
        // Published long ago but only just arrived (a backfill): counts as arriving today.
        RemotePost(db, actor, received: Now.AddMinutes(-10), published: Now.AddYears(-1));
        RemotePost(db, actor, received: Now.AddDays(-3));
        RemotePost(db, actor, received: Now.AddHours(-25));
        await db.SaveChangesAsync();

        var stats = await new InstanceStatistics(db).GetAsync(Now);

        Assert.Equal(7, stats.TotalPosts);
        Assert.Equal(3, stats.LocalPosts);
        Assert.Equal(4, stats.TotalPostsPastDay);
        Assert.Equal(2, stats.LocalPostsPastDay);
    }

    [Fact]
    public async Task Posts_LeaveOutSuspendedAccounts()
    {
        var db = NewDb();
        LocalPost(db, created: Now.AddHours(-1));
        LocalPost(db, created: Now.AddHours(-1), owner: db.LocalUsers.Add(new LocalUser { Username = "gone", SuspendedUtc = Now }).Entity);
        await db.SaveChangesAsync();

        var stats = await new InstanceStatistics(db).GetAsync(Now);

        Assert.Equal(1, stats.LocalPosts);
        Assert.Equal(1, stats.LocalPostsPastDay);
    }

    [Fact]
    public async Task Endpoint_NeedsStaff()
    {
        var result = await Controller(NewDb(), staff: false).Get();

        Assert.IsType<UnauthorizedResult>(result);
    }

    [Fact]
    public async Task Endpoint_ReturnsTheStatistics_ToModerators()
    {
        var db = NewDb();
        LocalPost(db, created: DateTimeOffset.UtcNow);
        Actor(db, "remote.example", fetched: DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();

        var ok = Assert.IsType<OkObjectResult>(await Controller(db, staff: true).Get());
        var stats = Assert.IsType<InstanceStatisticsSnapshot>(ok.Value);

        Assert.Equal(new InstanceStatisticsSnapshot(1, 1, 1, 1, 1, 1), stats);
    }

    private static RemoteActor Actor(AppDbContext db, string domain, DateTimeOffset fetched)
    {
        var name = $"user{db.RemoteActors.Local.Count}";
        var actor = new RemoteActor { Uri = $"https://{domain}/users/{name}", Username = name, Domain = domain, FetchedUtc = fetched };
        db.RemoteActors.Add(actor);
        return actor;
    }

    private static void RemotePost(AppDbContext db, RemoteActor actor, DateTimeOffset received, DateTimeOffset? published = null)
        => db.RemotePosts.Add(new RemotePost
        {
            Uri = $"https://{actor.Domain}/posts/{Guid.NewGuid()}",
            RemoteActorId = actor.Id,
            PublishedUtc = published ?? received,
            ReceivedUtc = received
        });

    private static void LocalPost(AppDbContext db, DateTimeOffset created, LocalUser? owner = null)
    {
        owner ??= db.LocalUsers.Local.FirstOrDefault() ?? db.LocalUsers.Add(new LocalUser { Username = "alice" }).Entity;
        db.ImagePosts.Add(new ImagePost { OwnerId = owner.Id, CreatedUtc = created });
    }

    private static OpsStatsController Controller(AppDbContext db, bool staff)
        => new(new StaffAuth(staff), new InstanceStatistics(db)) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    private static AppDbContext NewDb()
        => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private sealed class StaffAuth(bool staff) : IOpsAuthService
    {
        public Task<bool> IsAuthorizedAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> IsStaffAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(staff);
    }
}
