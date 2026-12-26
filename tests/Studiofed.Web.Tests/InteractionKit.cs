using System.Text.Json;
using System.Text.Json.Nodes;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Studiofed.Web.Tests;

/// <summary>
/// Shared setup for likes and comments tests: a server at https://studiofed.example, local users and posts, and
/// carol (remote.example, stored) and dave (other.example, never stored) elsewhere.
/// </summary>
internal static class InteractionKit
{
    public const string Base = "https://studiofed.example";
    public const string Carol = "https://remote.example/users/carol";
    public const string Dave = "https://other.example/users/dave";

    public static LocalUser AddUser(AppDbContext db, string username)
    {
        var user = new LocalUser { Username = username };
        db.LocalUsers.Add(user);
        db.SaveChanges();
        return user;
    }

    public static ImagePost AddPost(AppDbContext db, LocalUser owner, PostVisibility visibility = PostVisibility.Public)
    {
        var post = new ImagePost
        {
            OwnerId = owner.Id,
            Caption = "A photo",
            Visibility = visibility,
            Media = [new PostMedia { ObjectKey = $"{Guid.NewGuid():N}.jpg", ContentType = "image/jpeg" }]
        };
        db.ImagePosts.Add(post);
        db.SaveChanges();
        return post;
    }

    public static RemoteActor AddCarol(AppDbContext db)
    {
        var carol = db.RemoteActors.FirstOrDefault(x => x.Uri == Carol);
        if (carol is not null)
        {
            return carol;
        }

        carol = new RemoteActor
        {
            Uri = Carol,
            Username = "carol",
            Domain = "remote.example",
            DisplayName = "Carol",
            Inbox = $"{Carol}/inbox",
            ProfileUrl = "https://remote.example/@carol",
            AvatarUrl = "https://media.remote.example/carol.png"
        };
        db.RemoteActors.Add(carol);
        db.SaveChanges();
        return carol;
    }

    public static RemotePost AddRemotePost(AppDbContext db, RemotePostVisibility visibility = RemotePostVisibility.Public)
    {
        var carol = AddCarol(db);
        var post = new RemotePost
        {
            Uri = $"https://remote.example/notes/{Guid.NewGuid():N}",
            RemoteActorId = carol.Id,
            RemoteActor = carol,
            Content = "Remote photo",
            Visibility = visibility,
            PublishedUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
            Media = [new RemotePostMedia { Url = "https://media.remote.example/0.jpg", Kind = RemoteMediaKind.Image }]
        };
        db.RemotePosts.Add(post);
        db.SaveChanges();
        return post;
    }

    /// <summary>A remote actor following <paramref name="user"/>, approved, with an inbox at their URI plus /inbox.</summary>
    public static void AddRemoteFollower(AppDbContext db, LocalUser user, string actor, bool approved = true)
    {
        db.FollowRequests.Add(new FollowRequest { LocalUserId = user.Id, RemoteActorId = actor, RemoteInbox = $"{actor}/inbox", ActivityId = $"follow:{Guid.NewGuid():N}", Approved = approved });
        db.SaveChanges();
    }

    public static string PostUri(ImagePost post) => $"{Base}/posts/{post.Id}";

    public static JsonElement Activity(string type, string actor, JsonNode? obj, string? id = null, string[]? to = null)
    {
        var activity = new JsonObject
        {
            ["id"] = id ?? $"{actor}#{type.ToLowerInvariant()}-{Guid.NewGuid():N}",
            ["type"] = type,
            ["actor"] = actor
        };
        if (to is not null)
        {
            activity["to"] = new JsonArray([.. to.Select(x => (JsonNode?)x)]);
        }

        if (obj is not null)
        {
            activity["object"] = obj;
        }

        return JsonSerializer.SerializeToElement(activity);
    }

    public static AuthUser Viewer(LocalUser user) => new(user.Id, user.Username, null, UserRole.User, null);

    public static HttpRequest Request() => Context().HttpContext.Request;

    public static ControllerContext Context()
    {
        var context = new ControllerContext { HttpContext = new DefaultHttpContext() };
        context.HttpContext.Request.Scheme = "https";
        context.HttpContext.Request.Host = new HostString("studiofed.example");
        return context;
    }

    public static Microsoft.Extensions.Options.IOptions<FederationOptions> Options()
        => Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = Base });

    public static Comments CommentsFor(AppDbContext db)
        => new(db, new ActivityPubService(Options()), new PostgresActivityRepository(db), new PostgresFollowRequestRepository(db), new PublicUrls(Options()), new Mentions(db, new StubRemoteActors(), new PublicUrls(Options()), NullLogger<Mentions>.Instance), NullLogger<Comments>.Instance);

    public static Follows FollowsFor(AppDbContext db)
        => new(db, new StubRemoteActors(), new ActivityPubService(Options()), new PostgresActivityRepository(db), new PublicUrls(Options()));

    public static RemotePosts RemotePostsFor(AppDbContext db, StubRemoteActors? remote = null)
        => new(db, remote ?? new StubRemoteActors(), Options(), NullLogger<RemotePosts>.Instance);

    public static Boosts BoostsFor(AppDbContext db, StubRemoteActors? remote = null)
        => new(db, RemotePostsFor(db, remote), new PublicUrls(Options()));

    /// <summary>
    /// The federation endpoints over <paramref name="db"/>, with <paramref name="body"/> as the request body; posts
    /// they fetch come from <paramref name="remote"/>.
    /// </summary>
    public static FederationController Federation(AppDbContext db, string body = "{}", StubRemoteActors? remote = null, IRelayFollows? relayFollows = null, IRelayParticipationStore? relayParticipation = null, RemoteReports? reports = null, AccountMoves? moves = null)
    {
        var controller = new FederationController(
            new ActivityPubService(Options()),
            new PostgresActivityRepository(db),
            new PostgresUserRepository(db),
            new PostgresFollowRequestRepository(db),
            new NoInbox(),
            new PostgresImageRepository(db),
            TestLikes.For(db),
            new PostgresAnnounceActivityRepository(db),
            new NoFollows(),
            TestInbox.Trust(db),
            Options(),
            remotePosts: RemotePostsFor(db, remote),
            comments: CommentsFor(db),
            boosts: BoostsFor(db, remote),
            relayFollows: relayFollows,
            relayParticipation: relayParticipation,
            localBoosts: TestBoosts.For(db),
            forwarded: new ForwardedActivities(remote ?? new StubRemoteActors(), NullLogger<ForwardedActivities>.Instance),
            reports: reports,
            moves: moves)
        {
            ControllerContext = Context()
        };
        controller.HttpContext.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(body));
        return controller;
    }

    public static JsonElement Json(IActionResult result) => result switch
    {
        ObjectResult value => JsonSerializer.SerializeToElement(value.Value, JsonSerializerOptions.Web),
        JsonResult json => JsonSerializer.SerializeToElement(json.Value, JsonSerializerOptions.Web),
        _ => throw new Xunit.Sdk.XunitException($"Expected a JSON result, got {result.GetType().Name}.")
    };

    public static List<JsonElement> JsonArray(IActionResult result) => [.. Json(result).EnumerateArray()];

    public sealed class NoInbox : IFederationInboxService
    {
        public Task ProcessInboundAsync(string username, string payloadJson, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    public sealed class NoPosting : IImagePostingService
    {
        public Task<ImagePost> CreatePostAsync(HttpRequest request, string username, string caption, IReadOnlyList<NewMedia> media, PostVisibility visibility = PostVisibility.Public, IReadOnlyList<string>? tags = null, PostSensitivity? sensitivity = null, PhotoLicense? license = null, Action<Guid>? saving = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ImagePost?> UpdatePostAsync(HttpRequest request, ImagePost post, PostEdits edits, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeletePostAsync(HttpRequest request, ImagePost post, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>Signs every request in as <paramref name="viewer"/>, or nobody.</summary>
    public sealed class Viewers(LocalUser? viewer) : IAuthService
    {
        public Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default)
            => Task.FromResult(viewer is null ? null : Viewer(viewer));

        public Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
