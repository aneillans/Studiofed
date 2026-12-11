using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;

namespace Studiofed.Web.Tests;

public sealed class OpsAuthServiceTests
{
    [Fact]
    public async Task IsAuthorized_ReturnsTrue_ForValidToken()
    {
        var service = BuildService();
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Ops-Token"] = "secret-token";

        Assert.True(await service.IsAuthorizedAsync(context.Request));
    }

    [Fact]
    public async Task IsAuthorized_ReturnsFalse_ForInvalidToken()
    {
        var service = BuildService();
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Ops-Token"] = "wrong-token";

        Assert.False(await service.IsAuthorizedAsync(context.Request));
    }

    [Fact]
    public async Task IsAuthorized_DoesNotFallBackToBearer_WhenOpsTokenIsWrong()
    {
        var service = BuildService(new AuthUser(Guid.NewGuid(), "admin", null, true, null));
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Ops-Token"] = "wrong-token";
        context.Request.Headers.Authorization = "Bearer valid";

        Assert.False(await service.IsAuthorizedAsync(context.Request));
    }

    [Fact]
    public async Task IsAuthorized_ReturnsTrue_ForAdminBearer()
    {
        var service = BuildService(new AuthUser(Guid.NewGuid(), "admin", null, true, null));
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = "Bearer valid";

        Assert.True(await service.IsAuthorizedAsync(context.Request));
    }

    [Fact]
    public async Task IsAuthorized_ReturnsFalse_ForNonAdminBearer()
    {
        var service = BuildService(new AuthUser(Guid.NewGuid(), "alice", null, false, null));
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = "Bearer valid";

        Assert.False(await service.IsAuthorizedAsync(context.Request));
    }

    [Fact]
    public async Task IsAuthorized_ReturnsFalse_ForNoCredentials()
    {
        var service = BuildService();

        Assert.False(await service.IsAuthorizedAsync(new DefaultHttpContext().Request));
    }

    private static OpsAuthService BuildService(AuthUser? bearerUser = null)
        => new(Microsoft.Extensions.Options.Options.Create(new OpsOptions { ApiToken = "secret-token" }), new StubAuthService(bearerUser));

    private sealed class StubAuthService(AuthUser? user) : IAuthService
    {
        public Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default)
            => Task.FromResult(string.IsNullOrEmpty(authorizationHeader) ? null : user);

        public Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
