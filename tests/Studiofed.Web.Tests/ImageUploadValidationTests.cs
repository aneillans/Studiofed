using Studiofed.Web.Controllers;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Studiofed.Web.Tests;

public sealed class ImageUploadValidationTests
{
    private static readonly AuthUser Alice = new(Guid.NewGuid(), "alice", null, UserRole.User, null);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Upload_RejectsBlankCaption_WithoutSaving(string caption)
    {
        var posting = new RecordingPosting();

        var result = await Build(posting).Upload(caption, File(10), null, null, null, null, null, null, null, null, null, null, null, CancellationToken.None);

        Assert.IsType<ObjectResult>(result);
        Assert.Equal(0, posting.Calls);
    }

    [Fact]
    public async Task Upload_RejectsEmptyFile_WithoutSaving()
    {
        var posting = new RecordingPosting();

        var result = await Build(posting).Upload("caption", File(0), null, null, null, null, null, null, null, null, null, null, null, CancellationToken.None);

        Assert.IsType<ObjectResult>(result);
        Assert.Equal(0, posting.Calls);
    }

    [Fact]
    public async Task Upload_TrimsCaption_AndForwardsMetadata()
    {
        var posting = new RecordingPosting();

        var result = await Build(posting).Upload("  hello  ", File(10), null, "alt", null, 800, 600, "LKO2", null, null, null, null, null, CancellationToken.None);

        var created = Assert.IsType<CreatedAtActionResult>(result);
        Assert.Equal(nameof(ApiImagesController.GetById), created.ActionName);
        Assert.Equal("alice", posting.Username);
        Assert.Equal("hello", posting.Caption);
        Assert.Equal((800, 600, "LKO2", "alt"), (posting.Width, posting.Height, posting.BlurHash, posting.AltText));
    }

    [Fact]
    public async Task Upload_ChecksAuthenticationBeforeValidation()
    {
        var posting = new RecordingPosting();

        var result = await Build(posting, signedIn: false).Upload("", File(0), null, null, null, null, null, null, null, null, null, null, null, CancellationToken.None);

        Assert.IsType<UnauthorizedObjectResult>(result);
        Assert.Equal(0, posting.Calls);
    }

    [Fact]
    public async Task Upload_ReturnsThePost_AsGetGivesIt_NotStorageDetails()
    {
        // Regression: the 201 held only the id, so clients read the post back, which an app token without the read
        // scope can't do for anyone else's post (PostyFox failed every delivery after posting).
        var result = await Build(new RecordingPosting()).Upload("c", File(10), null, null, null, null, null, null, null, null, null, null, null, CancellationToken.None);

        var created = Assert.IsType<CreatedAtActionResult>(result);
        var names = created.Value!.GetType().GetProperties().Select(p => p.Name).ToList();
        Assert.Contains("Id", names);
        Assert.Contains("username", names);
        Assert.Contains("media", names);
        Assert.Contains("mediaUrl", names);
        Assert.DoesNotContain(names, n => n.Contains("Storage", StringComparison.OrdinalIgnoreCase) || n.Contains("Key", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Upload_TakesSeveralFiles_InOrder_WithTheirAltTexts()
    {
        var posting = new RecordingPosting();
        var files = new List<IFormFile> { File(10, "a.png"), File(10, "b.png"), File(10, "c.png") };

        var result = await Build(posting).Upload("c", null, files, null, ["first", "", "third"], 800, 600, "LKO2", null, null, null, null, null, CancellationToken.None);

        Assert.IsType<CreatedAtActionResult>(result);
        Assert.Equal(["a.png", "b.png", "c.png"], posting.Media.Select(m => m.File.FileName));
        Assert.Equal(["first", "", "third"], posting.Media.Select(m => m.AltText));
        // The client's size and blurhash describe one image, so they're dropped for several.
        Assert.All(posting.Media, m => Assert.Null(m.Width));
    }

    [Fact]
    public async Task Upload_RefusesMoreImagesThanTheLimit()
    {
        var posting = new RecordingPosting();
        var files = Enumerable.Range(0, 4).Select(i => File(10, $"{i}.png")).ToList();

        var result = await Build(posting).Upload("c", null, files, null, null, null, null, null, null, null, null, null, null, CancellationToken.None);

        var problem = Assert.IsType<ObjectResult>(result);
        Assert.Contains("at most 3 images", Detail(problem));
        Assert.Equal(0, posting.Calls);
    }

    [Fact]
    public async Task Upload_RefusesAFileOverTheSizeLimit_AndOneEmptyFileAmongSeveral()
    {
        var posting = new RecordingPosting();

        var tooBig = await Build(posting).Upload("c", null, [File(10), File(101, "big.png")], null, null, null, null, null, null, null, null, null, null, CancellationToken.None);
        var empty = await Build(posting).Upload("c", null, [File(10), File(0)], null, null, null, null, null, null, null, null, null, null, CancellationToken.None);

        Assert.Contains("big.png", Detail(Assert.IsType<ObjectResult>(tooBig)));
        Assert.IsType<ObjectResult>(empty);
        Assert.Equal(0, posting.Calls);
    }

    [Fact]
    public async Task Upload_RefusesMoreAltTextsThanFiles()
    {
        var posting = new RecordingPosting();

        var result = await Build(posting).Upload("c", null, [File(10)], null, ["a", "b"], null, null, null, null, null, null, null, null, CancellationToken.None);

        Assert.IsType<ObjectResult>(result);
        Assert.Equal(0, posting.Calls);
    }

    [Fact]
    public void Limits_ReportsTheConfiguredImageCountAndSize()
    {
        var limits = System.Text.Json.JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(Build(new RecordingPosting()).Limits()).Value);

        Assert.Equal(3, limits.GetProperty("MaxImagesPerPost").GetInt32());
        Assert.Equal(100, limits.GetProperty("MaxFileBytes").GetInt64());
        Assert.Equal(PostLimits.MaxAltTextLength, limits.GetProperty("MaxAltTextLength").GetInt32());
    }

    private static string Detail(ObjectResult result) => Assert.IsType<ValidationProblemDetails>(result.Value).Detail ?? string.Empty;

    private static ApiImagesController Build(RecordingPosting posting, bool signedIn = true)
        => new(new NoImages(), posting, new FakeLikes(), null!, new BearerAuth(signedIn ? Alice : null), new NoFollows(), Microsoft.Extensions.Options.Options.Create(new Studiofed.Web.Options.PostOptions { MaxImagesPerPost = 3, MaxFileBytes = 100 }), new NoBoosts(), new SubmissionKeys(TestInbox.NewDb()))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

    private static IFormFile File(int length, string name = "p.png")
        => new FormFile(new MemoryStream(new byte[length]), 0, length, "file", name) { Headers = new HeaderDictionary(), ContentType = "image/png" };

    private sealed class RecordingPosting : IImagePostingService
    {
        public Task<ImagePost?> UpdatePostAsync(HttpRequest request, ImagePost post, PostEdits edits, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeletePostAsync(HttpRequest request, ImagePost post, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public int Calls { get; private set; }
        public string? Username { get; private set; }
        public string? Caption { get; private set; }
        public IReadOnlyList<NewMedia> Media { get; private set; } = [];
        public string? AltText => Media.FirstOrDefault()?.AltText;
        public int? Width => Media.FirstOrDefault()?.Width;
        public int? Height => Media.FirstOrDefault()?.Height;
        public string? BlurHash => Media.FirstOrDefault()?.BlurHash;

        public Task<ImagePost> CreatePostAsync(HttpRequest request, string username, string caption, IReadOnlyList<NewMedia> media, PostVisibility visibility = PostVisibility.Public, IReadOnlyList<string>? tags = null, PostSensitivity? sensitivity = null, PhotoLicense? license = null, Action<Guid>? saving = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            (Username, Caption, Media) = (username, caption, media);
            return Task.FromResult(new ImagePost());
        }
    }

    private sealed class NoImages : IImageRepository
    {
        public Task<ImagePost?> UpdateAsync(Guid id, Func<ImagePost, Task> edit, Func<ImagePost, Task>? queue = null, Func<Task>? first = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(Guid id, Func<ImagePost, Task>? queue = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<PostMedia>> ListMissingExifAsync(int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetExifAsync(Guid id, PhotoExif exif, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ImagePost> AddAsync(ImagePost post, Func<Task>? queue = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ImagePost>> ListPublicAsync(int limit, string? tag = null, DateTimeOffset? before = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ImagePost>> ListForUserAsync(string username, int limit, PostAudience audience = PostAudience.Anyone, DateTimeOffset? before = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ImagePost?> FindAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(Guid? PreviousId, Guid? NextId)> FindAdjacentForOwnerAsync(ImagePost post, PostAudience audience, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TagCount>> ListTrendingTagsAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class BearerAuth(AuthUser? viewer) : IAuthService
    {
        public Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default) => Task.FromResult(viewer);
        public Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
