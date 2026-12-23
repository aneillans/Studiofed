using Studiofed.Web.Models;
using Studiofed.Web.Middleware;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace Studiofed.Web.Controllers;

/// <summary>Public profiles, for the /@username page.</summary>
[AppScopes(Read = AppScopes.Read)]
[ApiController]
[Route("api/users")]
public sealed class ApiUsersController(
    IPublicProfiles profiles,
    IAuthService authService,
    IUserRepository users,
    IFollows follows,
    PublicUrls urls,
    AccountMoves? moves = null) : ControllerBase
{
    [HttpGet("{username}")]
    public async Task<IActionResult> Get(string username, CancellationToken cancellationToken)
    {
        var viewer = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        var audience = await follows.AudienceAsync(username, viewer, cancellationToken);
        var isSelf = audience == Models.PostAudience.Owner;

        var profile = await profiles.FindAsync(username, audience, cancellationToken);
        var user = profile is null ? null : await users.FindByUsernameAsync(profile.Username, cancellationToken);
        if (profile is null || user is null)
        {
            return NotFound();
        }

        // Whether the signed-in viewer follows them: none, pending or following. Null for yourself and signed-out visitors.
        string? viewerFollowState = null;
        if (viewer is not null && !isSelf)
        {
            viewerFollowState = (await follows.StateAsync(viewer.Id, new FollowTarget(user, null), cancellationToken)).ToString().ToLowerInvariant();
        }

        return Ok(new
        {
            profile.Username,
            profile.DisplayName,
            profile.Summary,
            Emojis = EmojiView.From(user.Emojis),
            profile.AvatarUrl,
            HeaderUrl = MediaUrls.ResolveHeaderUrl(user.Username, user.ImageUrl),
            profile.CreatedUtc,
            profile.Posts,
            profile.Followers,
            Following = await follows.CountFollowingAsync(user.Id, cancellationToken),
            profile.ManuallyApprovesFollowers,
            ViewerFollowState = viewerFollowState,
            // What people search for or follow from another server.
            Handle = $"@{profile.Username}@{urls.HandleDomain(Request)}",
            ActorUrl = urls.Absolute(Request, $"/users/{profile.Username}"),
            IsSelf = isSelf,
            // Where the account moved (handle, profileUrl), or null.
            MovedTo = user.MovedToUri is { } movedTo && moves is not null ? await moves.DescribeAsync(Request, movedTo, cancellationToken) : null
        });
    }
}
