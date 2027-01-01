using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace Studiofed.Web.Controllers;

/// <summary>Who the signed-in user follows: people here and on other servers.</summary>
[AppScopes(Read = AppScopes.Read, Write = AppScopes.WriteFollows)]
[ApiController]
[Route("api/follows")]
public sealed class ApiFollowsController(
    IAuthService authService,
    IUserRepository users,
    IFollows follows,
    PublicUrls urls) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var viewer = await ViewerAsync(cancellationToken);
        if (viewer is null)
        {
            return Unauthorized();
        }

        var following = await follows.ListFollowingAsync(viewer.Id, cancellationToken);
        return Ok(following.Select(f => Card(f.Target, f.State)));
    }

    /// <summary>Finds an account by handle (@user@server, @user) or URL without following it.</summary>
    [HttpGet("lookup")]
    public async Task<IActionResult> Lookup([FromQuery] string q, CancellationToken cancellationToken)
    {
        var viewer = await ViewerAsync(cancellationToken);
        if (viewer is null)
        {
            return Unauthorized();
        }

        var target = string.IsNullOrWhiteSpace(q) ? null : await follows.ResolveAsync(q, Request, cancellationToken);
        if (target is null)
        {
            return NotFound(ApiErrors.NotFound("No account found for that handle."));
        }

        var state = target.Local?.Id == viewer.Id ? (FollowState?)null : await follows.StateAsync(viewer.Id, target, cancellationToken);
        return Ok(Card(target, state));
    }

    [HttpPost]
    public async Task<IActionResult> Follow([FromBody] FollowRequestBody body, CancellationToken cancellationToken)
    {
        var viewer = await ViewerAsync(cancellationToken);
        if (viewer is null)
        {
            return Unauthorized();
        }

        var target = string.IsNullOrWhiteSpace(body.Handle) ? null : await follows.ResolveAsync(body.Handle, Request, cancellationToken);
        if (target is null)
        {
            return NotFound(ApiErrors.NotFound("No account found for that handle."));
        }

        if (target.Local?.Id == viewer.Id)
        {
            return BadRequest(new { error = "You can't follow yourself." });
        }

        var state = await follows.FollowAsync(Request, viewer, target, cancellationToken);
        return Ok(Card(target, state));
    }

    [HttpDelete]
    public async Task<IActionResult> Unfollow([FromQuery] string handle, CancellationToken cancellationToken)
    {
        var viewer = await ViewerAsync(cancellationToken);
        if (viewer is null)
        {
            return Unauthorized();
        }

        var target = string.IsNullOrWhiteSpace(handle) ? null : await follows.ResolveAsync(handle, Request, cancellationToken);
        if (target is null)
        {
            return NotFound(ApiErrors.NotFound("No account found for that handle."));
        }

        await follows.UnfollowAsync(Request, viewer, target, cancellationToken);
        return Ok(Card(target, FollowState.None));
    }

    // In @studiofed/client it's AccountCard, in types.ts.
    private object Card(FollowTarget target, FollowState? state)
    {
        var local = target.Local;
        var remote = target.Remote;
        return new
        {
            kind = local is not null ? "local" : "remote",
            handle = target.Handle(urls.HandleDomain(Request)),
            username = local?.Username ?? remote!.Username,
            displayName = local is not null
                ? (string.IsNullOrWhiteSpace(local.DisplayName) ? local.Username : local.DisplayName)
                : remote!.DisplayName,
            summary = local?.Summary ?? remote!.Summary,
            // Handles in the bio and who they are, since a bare @name in a remote bio is someone on that server.
            mentions = RemoteMentions.View(local?.SummaryMentions ?? remote!.SummaryMentions),
            // The custom emoji in the name and bio.
            emojis = EmojiView.From(local?.Emojis ?? remote!.Emojis),
            avatarUrl = local is not null ? MediaUrls.ResolveAvatarUrl(local.Username, local.IconUrl) : remote!.AvatarUrl,
            headerUrl = local is not null ? MediaUrls.ResolveHeaderUrl(local.Username, local.ImageUrl) : remote!.HeaderUrl,
            // Local people open their page here; remote people open theirs on their server.
            profileUrl = local is not null ? $"/@{local.Username}" : remote!.ProfileUrl,
            manuallyApprovesFollowers = local is not null ? !local.AutoApproveFollows : remote!.ManuallyApprovesFollowers,
            state = state?.ToString().ToLowerInvariant()
        };
    }

    private async Task<LocalUser?> ViewerAsync(CancellationToken cancellationToken)
    {
        var authUser = await authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);
        return authUser is null ? null : await users.FindByIdAsync(authUser.Id, cancellationToken);
    }
}

public sealed record FollowRequestBody(string Handle);
