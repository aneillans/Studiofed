using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;

namespace Studiofed.Web.Services;

/// <summary>Counts for the admin overview: the other servers this one knows, and the posts it holds.</summary>
public sealed record InstanceStatisticsSnapshot(
    int TotalInstances,
    int ActiveInstances,
    int TotalPosts,
    int LocalPosts,
    int TotalPostsPastDay,
    int LocalPostsPastDay);

/// <summary>
/// An instance is a domain with at least one known remote account. It is active when one of its accounts was fetched,
/// or one of its posts arrived, within <see cref="ActiveWindow"/>. Posts are local posts plus stored remote posts;
/// "past day" counts local posts by when they were made and remote posts by when they arrived here.
/// </summary>
public sealed class InstanceStatistics(AppDbContext db)
{
    public static readonly TimeSpan ActiveWindow = TimeSpan.FromDays(30);

    public async Task<InstanceStatisticsSnapshot> GetAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var dayAgo = now.AddDays(-1);
        var activeSince = now - ActiveWindow;

        var totalInstances = await db.RemoteActors.Select(x => x.Domain).Distinct().CountAsync(cancellationToken);
        var activeInstances = await db.RemoteActors
            .Where(a => a.FetchedUtc >= activeSince || db.RemotePosts.Any(p => p.RemoteActorId == a.Id && p.ReceivedUtc >= activeSince))
            .Select(a => a.Domain)
            .Distinct()
            .CountAsync(cancellationToken);

        var localPosts = await db.ImagePosts.CountAsync(cancellationToken);
        var remotePosts = await db.RemotePosts.CountAsync(cancellationToken);
        var localPastDay = await db.ImagePosts.CountAsync(x => x.CreatedUtc >= dayAgo, cancellationToken);
        var remotePastDay = await db.RemotePosts.CountAsync(x => x.ReceivedUtc >= dayAgo, cancellationToken);

        return new InstanceStatisticsSnapshot(
            totalInstances,
            activeInstances,
            localPosts + remotePosts,
            localPosts,
            localPastDay + remotePastDay,
            localPastDay);
    }
}
