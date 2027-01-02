using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

public sealed record PublicProfile(
    string Username,
    string DisplayName,
    string Summary,
    string? AvatarUrl,
    DateTimeOffset CreatedUtc,
    int Posts,
    int Followers,
    bool ManuallyApprovesFollowers);

public interface IPublicProfiles
{
    /// <summary>
    /// A person's public profile, or null when there's no such user. The post count matches what
    /// <paramref name="audience"/> sees listed on it.
    /// </summary>
    Task<PublicProfile?> FindAsync(string username, PostAudience audience, CancellationToken cancellationToken = default);
}

public sealed class PostgresPublicProfiles(AppDbContext db) : IPublicProfiles
{
    public async Task<PublicProfile?> FindAsync(string username, PostAudience audience, CancellationToken cancellationToken = default)
    {
        var lowered = username.ToLowerInvariant();
        var user = await db.LocalUsers.AsNoTracking().FirstOrDefaultAsync(x => x.Username.ToLower() == lowered, cancellationToken);
        if (user is null)
        {
            return null;
        }

        var postCount = await db.ImagePosts.Where(x => x.OwnerId == user.Id).ListedFor(audience).CountAsync(cancellationToken);
        var followerCount = await db.FollowRequests.CountAsync(x => x.LocalUserId == user.Id && x.Approved && !x.Rejected, cancellationToken);

        return new PublicProfile(
            user.Username,
            string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName,
            user.Summary,
            MediaUrls.ResolveAvatarUrl(user.Username, user.IconUrl),
            user.CreatedUtc,
            postCount,
            followerCount,
            !user.AutoApproveFollows);
    }
}
