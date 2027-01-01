using System.Globalization;
using Studiofed.Web.Middleware;
using Microsoft.AspNetCore.Mvc;
using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Controllers;

/// <summary>Albums: reading them (anyone, seeing the posts they may see) and managing your own (Bearer token).</summary>
[AppScopes(Read = AppScopes.Read, Write = AppScopes.WriteAlbums)]
[ApiController]
[Route("api/albums")]
public sealed class ApiAlbumsController(Albums albums, IUserRepository users, IFollows follows, ILikes likes, IAuthService authService, ILocalBoosts boosts) : ControllerBase
{
    /// <summary>
    /// An account's albums, newest first. Others only see albums holding something they may see; the owner sees all.
    /// </summary>
    [HttpGet("user/{username}")]
    public async Task<IActionResult> ListForUser(string username, CancellationToken cancellationToken)
    {
        var owner = await users.FindByUsernameAsync(username, cancellationToken);
        if (owner is null)
        {
            return NotFound();
        }

        var viewer = await ViewerAsync(cancellationToken);
        var audience = await follows.AudienceAsync(owner.Id, viewer?.Id, cancellationToken);
        var views = await albums.ListAsync(owner.Id, audience, includeEmpty: audience == PostAudience.Owner, cancellationToken);
        return Ok(await ToResponsesAsync(views, viewer, cancellationToken));
    }

    /// <summary>The signed-in account's hand-filled albums, each with whether it holds <paramref name="postId"/>.</summary>
    [HttpGet("mine")]
    public async Task<IActionResult> Mine([FromQuery] Guid postId, CancellationToken cancellationToken)
    {
        var viewer = await ViewerAsync(cancellationToken);
        if (viewer is null)
        {
            return Unauthorized();
        }

        var rows = await albums.ManualForPostAsync(viewer.Id, postId, cancellationToken);
        return Ok(rows.Select(x => new { x.Album.Id, x.Album.Title, containsPost = x.Contains }));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        var (album, viewer, audience) = await ReadableAsync(id, cancellationToken);
        if (album is null)
        {
            return NotFound();
        }

        var view = await albums.ViewAsync(album, audience, cancellationToken);
        return Ok((await ToResponsesAsync([view], viewer, cancellationToken))[0]);
    }

    /// <summary>
    /// A page of the album's posts. Tag albums page with <c>before</c> (a post's createdUtc); hand-filled ones with
    /// <c>after</c> (a post's albumPosition).
    /// </summary>
    [HttpGet("{id:guid}/posts")]
    public async Task<IActionResult> Posts(Guid id, [FromQuery] int limit = 30, [FromQuery] DateTimeOffset? before = null, [FromQuery] int? after = null, CancellationToken cancellationToken = default)
    {
        var (album, viewer, audience) = await ReadableAsync(id, cancellationToken);
        if (album is null)
        {
            return NotFound();
        }

        limit = Math.Clamp(limit, 1, 100);
        var (found, positions) = await albums.PostsAsync(album, audience, limit + 1, before, after, cancellationToken);
        var posts = found.Take(limit).ToList();
        if (found.Count > limit)
        {
            if (positions.TryGetValue(posts[^1].Id, out var last))
            {
                NextPage.SetLink(Request, "after", last.ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                NextPage.SetLink(Request, posts[^1].CreatedUtc);
            }
        }

        var stats = await likes.ForPostsAsync([.. posts.Select(p => p.Id)], viewer?.Id, cancellationToken);
        var boostStats = await boosts.ForPostsAsync([.. posts.Select(p => p.Id)], viewer?.Id, cancellationToken);
        var domain = Watermarks.HandleDomain(Request);
        return Ok(posts.Select(p => new
        {
            post = ApiImagesController.ToResponse(p, stats.GetValueOrDefault(p.Id), domain, boostStats.GetValueOrDefault(p.Id)),
            albumPosition = positions.TryGetValue(p.Id, out var position) ? position : (int?)null
        }).Select(x => Flatten(x.post, x.albumPosition)));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] AlbumRequest body, CancellationToken cancellationToken)
    {
        var viewer = await ViewerAsync(cancellationToken);
        if (viewer is null)
        {
            return Unauthorized();
        }

        var (album, error) = await albums.CreateAsync(viewer.Id, body.ToInput(), cancellationToken);
        if (album is null)
        {
            return BadRequest(new { error });
        }

        album.Owner = await users.FindByIdAsync(viewer.Id, cancellationToken);
        var view = await albums.ViewAsync(album, PostAudience.Owner, cancellationToken);
        return Created($"/api/albums/{album.Id}", (await ToResponsesAsync([view], viewer, cancellationToken))[0]);
    }

    [HttpPut("{id:guid}")]
    public Task<IActionResult> Update(Guid id, [FromBody] AlbumRequest body, CancellationToken cancellationToken)
        => AsOwnerAsync(id, async (album, viewer) =>
        {
            if (await albums.UpdateAsync(album, body.ToInput(), cancellationToken) is { } error)
            {
                return BadRequest(new { error });
            }

            var view = await albums.ViewAsync(album, PostAudience.Owner, cancellationToken);
            return Ok((await ToResponsesAsync([view], viewer, cancellationToken))[0]);
        }, cancellationToken);

    [HttpDelete("{id:guid}")]
    public Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
        => AsOwnerAsync(id, async (album, _) =>
        {
            await albums.DeleteAsync(album, cancellationToken);
            return NoContent();
        }, cancellationToken);

    [HttpPost("{id:guid}/posts")]
    public Task<IActionResult> AddPost(Guid id, [FromBody] AlbumPostRequest body, CancellationToken cancellationToken)
        => AsOwnerAsync(id, async (album, _) =>
            await albums.AddAsync(album, body.PostId, cancellationToken) is { } error ? BadRequest(new { error }) : NoContent(), cancellationToken);

    [HttpDelete("{id:guid}/posts/{postId:guid}")]
    public Task<IActionResult> RemovePost(Guid id, Guid postId, CancellationToken cancellationToken)
        => AsOwnerAsync(id, async (album, _) =>
        {
            await albums.RemoveAsync(album, postId, cancellationToken);
            return NoContent();
        }, cancellationToken);

    [HttpPut("{id:guid}/order")]
    public Task<IActionResult> Reorder(Guid id, [FromBody] AlbumOrderRequest body, CancellationToken cancellationToken)
        => AsOwnerAsync(id, async (album, _) =>
            await albums.ReorderAsync(album, body.PostIds, cancellationToken) is { } error ? BadRequest(new { error }) : NoContent(), cancellationToken);

    private async Task<(Album? Album, AuthUser? Viewer, PostAudience Audience)> ReadableAsync(Guid id, CancellationToken cancellationToken)
    {
        var album = await albums.FindAsync(id, cancellationToken);
        if (album is null)
        {
            return (null, null, PostAudience.Anyone);
        }

        var viewer = await ViewerAsync(cancellationToken);
        return (album, viewer, await follows.AudienceAsync(album.OwnerId, viewer?.Id, cancellationToken));
    }

    // Someone else's album is reported as missing to changes, as posts are.
    private async Task<IActionResult> AsOwnerAsync(Guid id, Func<Album, AuthUser, Task<IActionResult>> action, CancellationToken cancellationToken)
    {
        var viewer = await ViewerAsync(cancellationToken);
        if (viewer is null)
        {
            return Unauthorized();
        }

        var album = await albums.FindAsync(id, cancellationToken);
        return album is null || album.OwnerId != viewer.Id ? NotFound() : await action(album, viewer);
    }

    private Task<AuthUser?> ViewerAsync(CancellationToken cancellationToken)
        => authService.GetUserFromBearerTokenAsync(Request.Headers.Authorization.ToString(), cancellationToken);

    private async Task<List<object>> ToResponsesAsync(IReadOnlyList<AlbumView> views, AuthUser? viewer, CancellationToken cancellationToken)
    {
        var covers = views.Where(x => x.Cover is not null).Select(x => x.Cover!.Id).ToList();
        var stats = await likes.ForPostsAsync(covers, viewer?.Id, cancellationToken);
        var boostStats = await boosts.ForPostsAsync(covers, viewer?.Id, cancellationToken);
        var domain = Watermarks.HandleDomain(Request);
        return [.. views.Select(x => (object)new
        {
            x.Album.Id,
            username = x.Album.Owner?.Username,
            x.Album.Title,
            x.Album.Description,
            kind = x.Album.Kind == AlbumKind.Tags ? "tags" : "manual",
            x.Album.Tags,
            x.PostCount,
            cover = x.Cover is null ? null : ApiImagesController.ToResponse(x.Cover, stats.GetValueOrDefault(x.Cover.Id), domain, boostStats.GetValueOrDefault(x.Cover.Id)),
            isOwner = viewer?.Id == x.Album.OwnerId,
            x.Album.CreatedUtc,
            x.Album.UpdatedUtc
        })];
    }

    // The post as every list returns it, plus where it sits in a hand-filled album.
    private static Dictionary<string, object?> Flatten(object post, int? albumPosition)
    {
        var fields = System.Text.Json.JsonSerializer.SerializeToElement(post, JsonDefaults)
            .EnumerateObject()
            .ToDictionary(p => p.Name, p => (object?)p.Value);
        fields["albumPosition"] = albumPosition;
        return fields;
    }

    private static readonly System.Text.Json.JsonSerializerOptions JsonDefaults = new(System.Text.Json.JsonSerializerDefaults.Web);
}

public sealed record AlbumRequest(string? Title, string? Description, string? Kind, IReadOnlyList<string>? Tags)
{
    public AlbumInput ToInput() => new(Title, Description, Kind, Tags);
}

public sealed record AlbumPostRequest(Guid PostId);

public sealed record AlbumOrderRequest(IReadOnlyList<Guid>? PostIds);
