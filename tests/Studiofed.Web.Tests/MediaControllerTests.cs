using Studiofed.Web.Controllers;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Studiofed.Web.Tests;

public sealed class MediaControllerTests
{
    private static readonly byte[] Bytes = [1, 2, 3, 4];

    [Fact]
    public async Task Get_StreamsPublicPost_WithCacheHeadersAndEtag()
    {
        var post = NewPost(PostVisibility.Public, "image/png");
        var storage = new FakeMediaStorage { ContentType = "image/png", ETag = "\"abc123\"" };
        var controller = BuildController(post, storage: storage);

        var result = await controller.Get(post.Id, null, false, CancellationToken.None);

        var file = Assert.IsType<FileStreamResult>(result);
        Assert.Equal("image/png", file.ContentType);
        Assert.True(string.IsNullOrEmpty(file.FileDownloadName));
        Assert.Equal("\"abc123\"", file.EntityTag?.ToString());
        Assert.Equal("public, max-age=86400, s-maxage=60", controller.Response.Headers.CacheControl.ToString());
        Assert.Equal("nosniff", controller.Response.Headers["X-Content-Type-Options"].ToString());
        Assert.Equal(post.Cover!.ObjectKey, storage.LastKey);
    }

    [Fact]
    public async Task Get_StreamsUnlistedPost()
    {
        var post = NewPost(PostVisibility.Unlisted, "image/jpeg");
        var controller = BuildController(post, storage: new FakeMediaStorage { ContentType = "image/jpeg" });

        var result = await controller.Get(post.Id, null, false, CancellationToken.None);

        Assert.IsType<FileStreamResult>(result);
    }

    [Theory]
    [InlineData(PostVisibility.FollowersOnly)]
    [InlineData(PostVisibility.Private)]
    public async Task Get_ReturnsNotFound_ForRestrictedPost_WhenAnonymousOrNotOwner(PostVisibility visibility)
    {
        var post = NewPost(visibility, "image/png");
        var storage = new FakeMediaStorage();
        var stranger = new AuthUser(Guid.NewGuid(), "bob", null, UserRole.User, null);

        Assert.IsType<NotFoundResult>(await BuildController(post, storage: storage).Get(post.Id, null, false, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await BuildController(post, storage: storage, viewer: stranger).Get(post.Id, null, false, CancellationToken.None));
        Assert.Null(storage.LastKey);
    }

    [Theory]
    [InlineData(PostVisibility.FollowersOnly)]
    [InlineData(PostVisibility.Private)]
    public async Task Get_StreamsRestrictedPost_ToOwner_WithoutSharedCaching(PostVisibility visibility)
    {
        var post = NewPost(visibility, "image/png");
        var owner = new AuthUser(post.OwnerId, "alice", null, UserRole.User, null);
        var controller = BuildController(post, storage: new FakeMediaStorage { ContentType = "image/png" }, viewer: owner);

        var result = await controller.Get(post.Id, null, false, CancellationToken.None);

        Assert.IsType<FileStreamResult>(result);
        Assert.Equal("private, no-store", controller.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task Get_ReturnsNotFound_WhenPostMissing()
    {
        var controller = BuildController(post: null);

        var result = await controller.Get(Guid.NewGuid(), null, false, CancellationToken.None);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task Get_ReturnsNotFound_WhenObjectMissingFromStorage()
    {
        var post = NewPost(PostVisibility.Public, "image/png");
        var controller = BuildController(post, storage: new FakeMediaStorage { Missing = true });

        var result = await controller.Get(post.Id, null, false, CancellationToken.None);

        Assert.IsType<NotFoundResult>(result);
    }

    [Theory]
    [InlineData("image/svg+xml")]
    [InlineData("text/html")]
    [InlineData("application/javascript")]
    public async Task Get_ForcesDownload_ForNonRasterContentTypes(string contentType)
    {
        var post = NewPost(PostVisibility.Public, contentType);
        var controller = BuildController(post, storage: new FakeMediaStorage { ContentType = contentType });

        var result = await controller.Get(post.Id, null, false, CancellationToken.None);

        var file = Assert.IsType<FileStreamResult>(result);
        Assert.Equal("application/octet-stream", file.ContentType);
        Assert.False(string.IsNullOrEmpty(file.FileDownloadName));
    }

    [Fact]
    public async Task Get_IgnoresContentTypeParameters_WhenMatchingAllowList()
    {
        var post = NewPost(PostVisibility.Public, "image/png");
        var controller = BuildController(post, storage: new FakeMediaStorage { ContentType = "IMAGE/PNG; charset=binary" });

        var result = await controller.Get(post.Id, null, false, CancellationToken.None);

        var file = Assert.IsType<FileStreamResult>(result);
        Assert.Equal("image/png", file.ContentType);
    }

    [Theory]
    [InlineData("images/avatar.png")]
    [InlineData("/api/media/object/images/avatar.png")]
    public async Task GetAvatar_StreamsStoredObject_ForRawAndLegacyIconValues(string storedIcon)
    {
        var user = new LocalUser { Username = "alice", IconUrl = storedIcon };
        var storage = new FakeMediaStorage { ContentType = "image/png" };
        var controller = BuildController(post: null, user: user, storage: storage);

        var result = await controller.GetAvatar("alice", CancellationToken.None);

        var file = Assert.IsType<FileStreamResult>(result);
        Assert.Equal("image/png", file.ContentType);
        Assert.Equal("images/avatar.png", storage.LastKey);
        Assert.Equal("public, max-age=300", controller.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task GetHeader_StreamsTheStoredHeader_OrNotFound()
    {
        var storage = new FakeMediaStorage { ContentType = "image/webp" };
        var controller = BuildController(post: null, user: new LocalUser { Username = "alice", ImageUrl = "abc.header.webp" }, storage: storage);

        Assert.IsType<FileStreamResult>(await controller.GetHeader("alice", CancellationToken.None));
        Assert.Equal("abc.header.webp", storage.LastKey);

        var without = BuildController(post: null, user: new LocalUser { Username = "alice" }, storage: storage);
        Assert.IsType<NotFoundResult>(await without.GetHeader("alice", CancellationToken.None));
    }

    [Theory]
    [InlineData("a.av.webp", "small", "a.av-small.webp")]
    [InlineData("a.av.webp", null, "a.av.webp")]
    [InlineData("old.avatar.webp", "small", "old.avatar.webp")]
    [InlineData("lost.av.webp", "small", "lost.av.webp")]
    public async Task GetAvatar_ServesTheSmallCopy_WhenAskedAndStored(string storedIcon, string? size, string expectedKey)
    {
        var storage = new InMemoryMediaStorage();
        foreach (var key in new[] { "a.av.webp", "a.av-small.webp", "old.avatar.webp", "lost.av.webp" })
        {
            storage.Objects[key] = (System.Text.Encoding.UTF8.GetBytes(key), "image/webp");
        }

        var controller = BuildController(post: null, user: new LocalUser { Username = "alice", IconUrl = storedIcon }, storage: storage);
        controller.HttpContext.Request.QueryString = size is null ? new QueryString("?v=1") : new QueryString($"?v=1&size={size}");

        var file = Assert.IsType<FileStreamResult>(await controller.GetAvatar("alice", CancellationToken.None));

        using var reader = new StreamReader(file.FileStream);
        Assert.Equal(expectedKey, await reader.ReadToEndAsync());
        Assert.Contains("immutable", controller.Response.Headers.CacheControl.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://elsewhere.example/a.png")]
    [InlineData("/somewhere/else.png")]
    public async Task GetAvatar_ReturnsNotFound_WhenNoInternalAvatar(string? storedIcon)
    {
        var user = new LocalUser { Username = "alice", IconUrl = storedIcon };
        var storage = new FakeMediaStorage();
        var controller = BuildController(post: null, user: user, storage: storage);

        var result = await controller.GetAvatar("alice", CancellationToken.None);

        Assert.IsType<NotFoundResult>(result);
        Assert.Null(storage.LastKey);
    }

    [Fact]
    public async Task GetItem_ServesTheNamedImage_AndNotOneFromAnotherPost()
    {
        var post = NewPost(PostVisibility.Public, "image/png");
        var second = new PostMedia { Position = 1, ObjectKey = "2026/01/01/second.jpg", ContentType = "image/jpeg" };
        post.Media.Add(second);
        var storage = new InMemoryMediaStorage();
        storage.Objects[post.Cover!.ObjectKey] = (Bytes, "image/png");
        storage.Objects[second.ObjectKey] = (Bytes, "image/jpeg");

        var cover = Assert.IsType<FileStreamResult>(await BuildController(post, storage: storage).Get(post.Id, null, false, CancellationToken.None));
        var item = Assert.IsType<FileStreamResult>(await BuildController(post, storage: storage).GetItem(post.Id, second.Id, null, false, CancellationToken.None));
        var stranger = await BuildController(post, storage: storage).GetItem(post.Id, Guid.NewGuid(), null, false, CancellationToken.None);

        Assert.Equal("image/png", cover.ContentType);
        Assert.Equal("image/jpeg", item.ContentType);
        Assert.IsType<NotFoundResult>(stranger);
    }

    [Fact]
    public async Task GetItem_ChecksAccessLikeTheCover()
    {
        var post = NewPost(PostVisibility.Private, "image/png");
        var second = new PostMedia { Position = 1, ObjectKey = "2026/01/01/second.jpg", ContentType = "image/jpeg" };
        post.Media.Add(second);
        var storage = new InMemoryMediaStorage();
        storage.Objects[second.ObjectKey] = (Bytes, "image/jpeg");

        Assert.IsType<NotFoundResult>(await BuildController(post, storage: storage).GetItem(post.Id, second.Id, null, false, CancellationToken.None));
        Assert.Empty(storage.Reads);
    }

    [Fact]
    public async Task Get_WithWidth_ServesWebpRendition_AtSnappedWidth()
    {
        var post = NewPost(PostVisibility.Public, "image/png");
        var storage = new InMemoryMediaStorage();
        storage.Objects[post.Cover!.ObjectKey] = (Bytes, "image/png");
        var controller = BuildController(post, storage: storage);

        var result = await controller.Get(post.Id, 700, false, CancellationToken.None);

        var file = Assert.IsType<FileStreamResult>(result);
        Assert.Equal("image/webp", file.ContentType);
        Assert.Equal("public, max-age=86400, s-maxage=60", controller.Response.Headers.CacheControl.ToString());
        Assert.True(storage.Objects.ContainsKey($"{post.Cover!.ObjectKey}.w960.webp"));
    }

    [Theory]
    [InlineData(PostVisibility.FollowersOnly)]
    [InlineData(PostVisibility.Private)]
    public async Task Get_WithWidth_ChecksAccessBeforeRendering(PostVisibility visibility)
    {
        var post = NewPost(visibility, "image/png");
        var storage = new InMemoryMediaStorage();
        storage.Objects[post.Cover!.ObjectKey] = (Bytes, "image/png");
        var processor = new FakeImageProcessor();

        Assert.IsType<NotFoundResult>(await BuildController(post, storage: storage, processor: processor).Get(post.Id, 480, false, CancellationToken.None));
        Assert.Empty(storage.Reads);
        Assert.Empty(processor.RenderedWidths);

        var owner = new AuthUser(post.OwnerId, "alice", null, UserRole.User, null);
        var controller = BuildController(post, storage: storage, viewer: owner, processor: processor);
        Assert.IsType<FileStreamResult>(await controller.Get(post.Id, 480, false, CancellationToken.None));
        Assert.Equal("private, no-store", controller.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task Get_WithWidth_FallsBackToOriginal_WhenNotADecodableImage()
    {
        var post = NewPost(PostVisibility.Public, "image/svg+xml");
        var storage = new InMemoryMediaStorage();
        storage.Objects[post.Cover!.ObjectKey] = ("<svg/>"u8.ToArray(), "image/svg+xml");
        var controller = BuildController(post, storage: storage, processor: new FakeImageProcessor { Undecodable = true });

        var result = await controller.Get(post.Id, 480, false, CancellationToken.None);

        var file = Assert.IsType<FileStreamResult>(result);
        Assert.Equal("application/octet-stream", file.ContentType);
        Assert.Empty(storage.Writes);
    }

    [Theory]
    [InlineData(PostVisibility.Public, null, false, false)]
    [InlineData(PostVisibility.Public, 480, false, false)]
    [InlineData(PostVisibility.Public, null, false, true)]
    [InlineData(PostVisibility.Public, 480, true, true)]
    [InlineData(PostVisibility.Private, 480, false, false)]
    public async Task Get_NeverServesTheOriginal_WhenItsWatermarkedCopyCantBeMade(PostVisibility visibility, int? width, bool animated, bool isAnimated)
    {
        var post = NewPost(visibility, "image/png");
        post.Owner = new LocalUser { Id = post.OwnerId, Username = "alice", WatermarkLicense = true };
        post.Cover!.Animated = isAnimated;
        var storage = new InMemoryMediaStorage();
        storage.Objects[post.Cover!.ObjectKey] = (Bytes, "image/png");
        var owner = new AuthUser(post.OwnerId, "alice", null, UserRole.User, null);
        var controller = BuildController(post, storage: storage, viewer: owner, processor: new FakeImageProcessor { Undecodable = true });

        var result = await controller.Get(post.Id, width, animated, CancellationToken.None);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.IsType<StatusCodeResult>(result).StatusCode);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
        Assert.Equal("30", controller.Response.Headers.RetryAfter.ToString());
    }

    [Fact]
    public async Task Get_ReturnsNotFound_WhenAWatermarkedPostsObjectIsMissing()
    {
        var post = NewPost(PostVisibility.Public, "image/png");
        post.Owner = new LocalUser { Id = post.OwnerId, Username = "alice", WatermarkLicense = true };

        Assert.IsType<NotFoundResult>(await BuildController(post, storage: new FakeMediaStorage { Missing = true }).Get(post.Id, 480, false, CancellationToken.None));
    }

    [Fact]
    public async Task GetAvatar_ReturnsNotFound_WhenUserMissing()
    {
        var controller = BuildController(post: null, user: null);

        var result = await controller.GetAvatar("nobody", CancellationToken.None);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public void MediaUrls_BuildApplicationPaths_AndNeverExposeStorageKeys()
    {
        var id = Guid.NewGuid();

        Assert.Equal($"/api/media/{id}", MediaUrls.Post(id));
        Assert.Equal("/api/users/alice%20b/avatar", MediaUrls.Avatar("alice b"));
        Assert.Null(MediaUrls.ResolveAvatarUrl("alice", null));
        Assert.StartsWith("/api/users/alice/avatar?v=", MediaUrls.ResolveAvatarUrl("alice", "images/a.png"));
        Assert.NotEqual(MediaUrls.ResolveAvatarUrl("alice", "images/a.png"), MediaUrls.ResolveAvatarUrl("alice", "images/b.png"));
        Assert.Equal("https://elsewhere.example/a.png", MediaUrls.ResolveAvatarUrl("alice", "https://elsewhere.example/a.png"));
    }

    [Fact]
    public async Task ATokenThatNoLongerWorks_GetsTheSameAnswer_WhetherOrNotThePostExists()
    {
        var open = NewPost(PostVisibility.Public, "image/png");
        var hidden = NewPost(PostVisibility.FollowersOnly, "image/png");
        var storage = new FakeMediaStorage { ContentType = "image/png" };
        MediaController Expired(ImagePost? post)
        {
            var controller = BuildController(post, storage: storage);
            controller.Request.Headers.Authorization = "Bearer expired";
            return controller;
        }

        foreach (var post in new[] { hidden, null })
        {
            var refused = Assert.IsType<UnauthorizedObjectResult>(await Expired(post).Get(hidden.Id, null, false, CancellationToken.None));
            Assert.Equal("unauthenticated", Assert.IsType<Studiofed.Web.Middleware.ApiError>(refused.Value).Code);
            Assert.IsType<UnauthorizedObjectResult>(await Expired(post).GetItem(hidden.Id, Guid.NewGuid(), null, false, CancellationToken.None));
            Assert.IsType<UnauthorizedObjectResult>(await Expired(post).GetOriginal(hidden.Id, Guid.NewGuid(), CancellationToken.None));
        }

        Assert.Null(storage.LastKey);
        // A public image is still served to it.
        Assert.IsType<FileStreamResult>(await Expired(open).Get(open.Id, null, false, CancellationToken.None));
    }

    [Fact]
    public async Task ATokenThatWorks_StillGetsNotFound()
    {
        var hidden = NewPost(PostVisibility.Private, "image/png");
        var controller = BuildController(hidden, viewer: new AuthUser(Guid.NewGuid(), "bob", null, UserRole.User, null));
        controller.Request.Headers.Authorization = "Bearer token";

        Assert.IsType<NotFoundResult>(await controller.Get(hidden.Id, null, false, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await controller.Get(Guid.NewGuid(), null, false, CancellationToken.None));
    }

    [Fact]
    public async Task GetOriginal_IsForTheOwnerOnly_AndNotForApps()
    {
        var post = NewPost(PostVisibility.Public, "image/png");
        post.Media[0].Id = Guid.NewGuid();
        var storage = new FakeMediaStorage { ContentType = "image/png" };
        AuthUser Someone(Guid id) => new(id, "someone", null, UserRole.User, null);

        Assert.IsType<NotFoundResult>(await BuildController(post, storage: storage).GetOriginal(post.Id, post.Media[0].Id, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await BuildController(post, storage: storage, viewer: Someone(Guid.NewGuid())).GetOriginal(post.Id, post.Media[0].Id, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await BuildController(null, storage: storage).GetOriginal(post.Id, post.Media[0].Id, CancellationToken.None));
        var app = BuildController(post, storage: storage, viewer: Someone(post.OwnerId));
        app.Request.Headers.Authorization = $"Bearer {AppAuthorizations.AccessPrefix}abc";
        Assert.Equal(403, Assert.IsType<ObjectResult>(await app.GetOriginal(post.Id, post.Media[0].Id, CancellationToken.None)).StatusCode);
        Assert.Null(storage.LastKey);

        var controller = BuildController(post, storage: storage, viewer: Someone(post.OwnerId));
        Assert.IsType<FileStreamResult>(await controller.GetOriginal(post.Id, post.Media[0].Id, CancellationToken.None));
        Assert.Equal(post.Media[0].ObjectKey, storage.LastKey);
        Assert.Equal("private, no-store", controller.Response.Headers.CacheControl.ToString());
        Assert.IsType<NotFoundResult>(await controller.GetOriginal(post.Id, Guid.NewGuid(), CancellationToken.None));
    }

    private static ImagePost NewPost(PostVisibility visibility, string contentType) => new()
    {
        Id = Guid.NewGuid(),
        OwnerId = Guid.NewGuid(),
        Visibility = visibility,
        Media = [new PostMedia { ObjectKey = "2026/01/01/abc.png", ContentType = contentType }]
    };

    private static MediaController BuildController(ImagePost? post, LocalUser? user = null, IMediaStorage? storage = null, AuthUser? viewer = null, IImageProcessor? processor = null)
    {
        storage ??= new FakeMediaStorage();
        var renditions = new MediaRenditionService(storage, processor ?? new FakeImageProcessor(), Microsoft.Extensions.Logging.Abstractions.NullLogger<MediaRenditionService>.Instance);
        var controller = new MediaController(new FakeImageRepository(post), new FakeUserRepository(user), storage, renditions, new FakeAuthService(viewer), new NoFollows())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        return controller;
    }

    private sealed class FakeMediaStorage : IMediaStorage
    {
        public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);

        public Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public string? ContentType { get; init; }
        public string? ETag { get; init; }
        public bool Missing { get; init; }
        public string? LastKey { get; private set; }

        public Task<string> SaveAsync(IFormFile file, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task SaveObjectAsync(string objectKey, byte[] content, string contentType, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<MediaObject?> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default)
        {
            LastKey = objectKey;
            return Task.FromResult<MediaObject?>(Missing
                ? null
                : new MediaObject(new MemoryStream(Bytes), ContentType, Bytes.Length, ETag, DateTimeOffset.UnixEpoch));
        }
    }

    private sealed class FakeImageRepository(ImagePost? post) : IImageRepository
    {
        public Task<ImagePost?> UpdateAsync(Guid id, Func<ImagePost, Task> edit, Func<ImagePost, Task>? queue = null, Func<Task>? first = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(Guid id, Func<ImagePost, Task>? queue = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<PostMedia>> ListMissingExifAsync(int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetExifAsync(Guid id, PhotoExif exif, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ImagePost> AddAsync(ImagePost post, Func<Task>? queue = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<ImagePost>> ListPublicAsync(int limit, string? tag = null, DateTimeOffset? before = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<ImagePost>> ListForUserAsync(string username, int limit, PostAudience audience = PostAudience.Anyone, DateTimeOffset? before = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImagePost?> FindAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult(post is not null && post.Id == id ? post : null);

        public Task<(Guid? PreviousId, Guid? NextId)> FindAdjacentForOwnerAsync(ImagePost post, PostAudience audience, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<TagCount>> ListTrendingTagsAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class FakeUserRepository(LocalUser? user) : IUserRepository
    {
        public Task<LocalUser?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<LocalUser?> FindByUsernameAsync(string username, CancellationToken cancellationToken = default)
            => Task.FromResult(user is not null && user.Username == username ? user : null);

        public Task<LocalUser?> FindByEmailAsync(string email, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<LocalUser> CreateAsync(LocalUser user, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<LocalUser> UpdateAsync(LocalUser user, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class FakeAuthService(AuthUser? viewer) : IAuthService
    {
        public Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default)
            => Task.FromResult(viewer);

        public Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
