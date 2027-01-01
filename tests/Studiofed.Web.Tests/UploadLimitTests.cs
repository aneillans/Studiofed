using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Studiofed.Web.Controllers;
using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

public sealed class UploadLimitTests
{
    [Fact]
    public async Task PastTheLimit_UploadsGet429_ForThatAccountOnly()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddControllers().AddApplicationPart(typeof(UploadSamplesController).Assembly);
        builder.Services.AddSingleton<IAuthService, ByToken>();
        builder.Services.Configure<PostOptions>(x => x.UploadsPerHalfHour = 5);
        builder.Services.AddSingleton<UploadLimits>();
        await using var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        async Task<HttpResponseMessage> SendAsync(string? account, int files)
        {
            var form = new MultipartFormDataContent { { new StringContent("hi"), "caption" } };
            for (var i = 0; i < files; i++)
            {
                form.Add(new ByteArrayContent([1]), "files", $"{i}.png");
            }

            var request = new HttpRequestMessage(HttpMethod.Post, "/upload-samples") { Content = form };
            if (account is not null)
            {
                request.Headers.Authorization = new("Bearer", account);
            }

            return await client.SendAsync(request);
        }

        Assert.Equal(HttpStatusCode.OK, (await SendAsync("alice", 3)).StatusCode);
        using var refused = await SendAsync("alice", 3);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.InRange(refused.Headers.RetryAfter!.Delta!.Value, TimeSpan.FromMinutes(1), UploadLimits.Window);
        Assert.Equal("rate_limited", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        // What was refused didn't count, and a form without files doesn't.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync("alice", 2)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync("alice", 0)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync("alice", 1)).StatusCode);

        // Others aren't affected. Signed out, the action itself refuses.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync("bob", 1)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(null, 9)).StatusCode);
    }

    [Fact]
    public void APostLargerThanTheLimit_CanStillBeMade_Once()
    {
        using var limits = new UploadLimits(Microsoft.Extensions.Options.Options.Create(new PostOptions { UploadsPerHalfHour = 5 }));
        var user = Guid.NewGuid();

        Assert.Null(limits.Add(user, 10));
        Assert.NotNull(limits.Add(user, 1));
    }

    [Fact]
    public void WithoutALimit_NothingIsRefused()
    {
        using var limits = new UploadLimits(Microsoft.Extensions.Options.Options.Create(new PostOptions { UploadsPerHalfHour = 0 }));
        var user = Guid.NewGuid();

        Assert.All(Enumerable.Range(0, 500), _ => Assert.Null(limits.Add(user, 50)));
    }

    [Theory]
    [InlineData(typeof(ApiImagesController), nameof(ApiImagesController.Upload))]
    [InlineData(typeof(MastodonMediaController), nameof(MastodonMediaController.Upload))]
    [InlineData(typeof(ApiProfileController), nameof(ApiProfileController.UploadProfileImage))]
    [InlineData(typeof(ApiProfileController), nameof(ApiProfileController.UploadHeader))]
    [InlineData(typeof(MastodonAccountsController), nameof(MastodonAccountsController.UpdateCredentials))]
    [InlineData(typeof(OpsBrandingController), nameof(OpsBrandingController.UploadLogo))]
    public void EveryImageUpload_IsLimited(Type controller, string action)
        => Assert.Equal(typeof(UploadLimitFilter), controller.GetMethod(action)!.GetCustomAttribute<TypeFilterAttribute>()?.ImplementationType);

    private sealed class ByToken : IAuthService
    {
        private readonly Dictionary<string, Guid> _ids = [];

        public Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(authorizationHeader))
            {
                return Task.FromResult<AuthUser?>(null);
            }

            if (!_ids.TryGetValue(authorizationHeader, out var id))
            {
                id = _ids[authorizationHeader] = Guid.NewGuid();
            }

            return Task.FromResult<AuthUser?>(new AuthUser(id, "someone", null, UserRole.User, null));
        }

        public Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}

[ApiController]
[Route("upload-samples")]
public sealed class UploadSamplesController : ControllerBase
{
    [HttpPost]
    [TypeFilter<UploadLimitFilter>]
    public IActionResult Upload([FromForm] string? caption, [FromForm] List<IFormFile>? files) => Ok(new { caption, files?.Count });
}
