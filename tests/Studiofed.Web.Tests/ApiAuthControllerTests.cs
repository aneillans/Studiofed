using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Studiofed.Web.Tests;

public sealed class ApiAuthControllerTests
{
    private static readonly AuthUser Alice = new(Guid.NewGuid(), "alice", "a@example.com", UserRole.User, null);

    [Theory]
    [InlineData("", "a@example.com", "pw")]
    [InlineData("alice", " ", "pw")]
    [InlineData("alice", "a@example.com", "")]
    public async Task Register_RequiresUsernameEmailAndPassword(string username, string email, string password)
    {
        var (controller, db) = BuildWithRegistrations();

        var result = await controller.Register(new RegisterRequest(username, email, password, null, Agreement: true), CancellationToken.None);

        Assert.IsType<ObjectResult>(result);
        Assert.Empty(db.LocalUsers);
    }

    [Fact]
    public async Task Register_ReturnsTokenAndUser_OnSuccess()
    {
        var (controller, _) = BuildWithRegistrations();

        var result = await controller.Register(new RegisterRequest("alice", "a@example.com", "correct-horse-battery", null, Agreement: true), CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Contains("signed-in", ok.Value!.ToString());
        Assert.Contains("token", ok.Value.ToString());
    }

    [Fact]
    public async Task Register_ReturnsBadRequest_WithServiceError()
    {
        var (controller, _) = BuildWithRegistrations();
        await controller.Register(new RegisterRequest("alice", "a@example.com", "correct-horse-battery", null, Agreement: true), CancellationToken.None);

        var result = await controller.Register(new RegisterRequest("alice", "b@example.com", "correct-horse-battery", null, Agreement: true), CancellationToken.None);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains("already taken", bad.Value!.ToString());
    }

    [Fact]
    public async Task Register_ReportsWhatHappensNext_WhenApprovalIsNeeded()
    {
        var (controller, db) = BuildWithRegistrations(new RegistrationOptions { Mode = RegistrationMode.Approval });

        var result = await controller.Register(new RegisterRequest("alice", "a@example.com", "correct-horse-battery", null, "I take photos", Agreement: true), CancellationToken.None);

        var accepted = Assert.IsType<AcceptedResult>(result);
        Assert.Contains("pending-approval", accepted.Value!.ToString());
        Assert.Empty(db.LocalUsers);
    }

    [Fact]
    public async Task Login_ReturnsForbiddenWithCode_ForASignUpThatCantSignInYet()
    {
        var auth = new StubAuth { Result = new AuthResult(false, "waiting", null, null, SignUpCodes.PendingApproval) };

        var result = await Build(auth).Login(new LoginRequest("alice", "pw"), CancellationToken.None);

        var forbidden = Assert.IsType<ObjectResult>(result);
        Assert.Equal(403, forbidden.StatusCode);
        Assert.Contains(SignUpCodes.PendingApproval, forbidden.Value!.ToString());
    }

    [Fact]
    public async Task Login_RequiresBothFields()
    {
        var auth = new StubAuth();

        var result = await Build(auth).Login(new LoginRequest("alice", " "), CancellationToken.None);

        Assert.IsType<ObjectResult>(result);
        Assert.False(auth.LoginCalled);
    }

    [Fact]
    public async Task Login_ReturnsUnauthorized_OnBadCredentials_AndOkOnSuccess()
    {
        var failing = Build(new StubAuth { Result = new AuthResult(false, "nope", null, null) });
        var succeeding = Build(new StubAuth { Result = new AuthResult(true, null, "tok", Alice) });

        Assert.IsType<UnauthorizedObjectResult>(await failing.Login(new LoginRequest("alice", "pw"), CancellationToken.None));
        Assert.IsType<OkObjectResult>(await succeeding.Login(new LoginRequest("alice", "pw"), CancellationToken.None));
    }

    [Fact]
    public async Task Me_ReturnsUnauthorized_WithoutValidToken_AndTheUserWithOne()
    {
        var anonymous = Build(new StubAuth());
        var signedIn = Build(new StubAuth { Bearer = Alice });
        signedIn.Request.Headers.Authorization = "Bearer tok";

        Assert.IsType<UnauthorizedResult>(await anonymous.Me(CancellationToken.None));
        var ok = Assert.IsType<OkObjectResult>(await signedIn.Me(CancellationToken.None));
        Assert.Same(Alice, ok.Value);
    }

    [Fact]
    public async Task ForgotPassword_NeverRevealsWhetherAccountExists_ByDefault()
    {
        var known = Build(new StubAuth { ResetToken = "secret" });
        var unknown = Build(new StubAuth { ResetToken = null });

        var a = Assert.IsType<AcceptedResult>(await known.ForgotPassword(new ForgotPasswordRequest("alice"), CancellationToken.None));
        var b = Assert.IsType<AcceptedResult>(await unknown.ForgotPassword(new ForgotPasswordRequest("nobody"), CancellationToken.None));

        Assert.Equal(a.Value!.ToString(), b.Value!.ToString());
        Assert.DoesNotContain("secret", a.Value.ToString());
    }

    [Fact]
    public async Task ForgotPassword_ReturnsToken_OnlyWhenExposureEnabled()
    {
        var controller = Build(new StubAuth { ResetToken = "secret" }, new AuthOptions { ExposePasswordResetTokenInResponse = true });

        var result = Assert.IsType<AcceptedResult>(await controller.ForgotPassword(new ForgotPasswordRequest("alice"), CancellationToken.None));

        Assert.Contains("secret", result.Value!.ToString());
    }

    [Fact]
    public async Task ForgotPassword_RequiresIdentifier()
    {
        Assert.IsType<ObjectResult>(await Build(new StubAuth()).ForgotPassword(new ForgotPasswordRequest(""), CancellationToken.None));
    }

    [Fact]
    public async Task ResetPassword_ValidatesInput_AndMapsServiceResult()
    {
        Assert.IsType<ObjectResult>(await Build(new StubAuth()).ResetPassword(new ResetPasswordRequest("", "pw"), CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await Build(new StubAuth { ResetOk = false }).ResetPassword(new ResetPasswordRequest("t", "pw"), CancellationToken.None));
        Assert.IsType<OkObjectResult>(await Build(new StubAuth { ResetOk = true }).ResetPassword(new ResetPasswordRequest("t", "pw"), CancellationToken.None));
    }

    private static ApiAuthController Build(StubAuth auth, AuthOptions? options = null)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        return new(auth, BuildRegistrations(db, null), Microsoft.Extensions.Options.Options.Create(options ?? new AuthOptions()), TwoFactorFor(db))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private static TwoFactor TwoFactorFor(AppDbContext db)
        => new(db, new PublicUrls(InteractionKit.Options()), Microsoft.Extensions.Options.Options.Create(new AuthOptions()));

    private static (ApiAuthController Controller, AppDbContext Db) BuildWithRegistrations(RegistrationOptions? options = null)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var controller = new ApiAuthController(new StubAuth(), BuildRegistrations(db, options), Microsoft.Extensions.Options.Options.Create(new AuthOptions()), TwoFactorFor(db))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        return (controller, db);
    }

    private static Registrations BuildRegistrations(AppDbContext db, RegistrationOptions? options)
        => new(
            db,
            new PostgresUserRepository(db),
            Microsoft.Extensions.Options.Options.Create(new AuthOptions()),
            Microsoft.Extensions.Options.Options.Create(options ?? new RegistrationOptions { Mode = RegistrationMode.Open }),
            Microsoft.Extensions.Options.Options.Create(new EmailOptions()),
            new SignUpEmail(),
            new PublicUrls(Microsoft.Extensions.Options.Options.Create(new FederationOptions())),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Registrations>.Instance);

    private sealed class StubAuth : IAuthService
    {
        public AuthResult Result { get; set; } = new(false, "unset", null, null);
        public AuthUser? Bearer { get; set; }
        public string? ResetToken { get; set; }
        public bool ResetOk { get; set; }
        public bool LoginCalled { get; private set; }

        public Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default)
        {
            LoginCalled = true;
            return Task.FromResult(Result);
        }

        public Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default)
            => Task.FromResult(Bearer);

        public Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default)
            => Task.FromResult(ResetToken);

        public Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default)
            => Task.FromResult(ResetOk);

        public Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }
}
