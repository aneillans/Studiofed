using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Studiofed.Web.Tests;

public sealed class AuthServiceTests
{
    private const string GoodPassword = "correct-horse-battery";

    [Fact]
    public async Task SignedInUser_CarriesTheirHeader_AsItsServedAddress()
    {
        var h = new Harness();
        await h.RegisterAsync("alice", "alice@example.com", GoodPassword, null);
        var alice = await h.Db.LocalUsers.SingleAsync(x => x.Username == "alice");

        Assert.Null((await h.Service.LoginAsync("alice", GoodPassword)).User!.HeaderUrl);

        alice.ImageUrl = "b.header.webp";
        await h.Db.SaveChangesAsync();
        var signedIn = await h.Service.LoginAsync("alice", GoodPassword);
        var me = await h.Service.GetUserFromBearerTokenAsync($"Bearer {signedIn.AccessToken}");

        Assert.StartsWith("/api/users/alice/header?v=", me!.HeaderUrl);
    }

    // ---- registration ----

    [Fact]
    public async Task Register_CreatesNonAdminUser_WithHashedPassword_AndSession()
    {
        var h = new Harness();

        var result = await h.RegisterAsync("  alice  ", "  Alice@Example.COM ", GoodPassword, null);

        Assert.True(result.Success);
        Assert.False(string.IsNullOrEmpty(result.AccessToken));
        Assert.Equal("alice", result.User!.Username);
        Assert.Equal("alice@example.com", result.User.Email);
        Assert.False(result.User.IsAdmin);

        var stored = await h.Db.LocalUsers.SingleAsync();
        Assert.NotEqual(GoodPassword, stored.PasswordHash);
        Assert.DoesNotContain(GoodPassword, stored.PasswordHash);
        Assert.StartsWith("PBKDF2-SHA256$", stored.PasswordHash);
    }

    [Theory]
    [InlineData("al")]
    [InlineData("alice smith")]
    [InlineData("alice/../admin")]
    [InlineData("alice.b")]
    [InlineData("explore")]
    [InlineData("Profile")]
    public async Task Register_RejectsUsernamesThatDontWorkAsHandlesOrClashWithPages(string username)
    {
        var h = new Harness();

        var result = await h.RegisterAsync(username, "x@example.com", GoodPassword, null);

        Assert.False(result.Success);
        Assert.Empty(h.Db.LocalUsers);
    }

    [Fact]
    public async Task Register_CreatesAnAccountThatAcceptsFollowersStraightAway()
    {
        var h = new Harness();

        Assert.True((await h.RegisterAsync("alice", "a@example.com", GoodPassword, null)).Success);

        Assert.True((await h.Db.LocalUsers.SingleAsync()).AutoApproveFollows);
        Assert.True(new CreateUserRequest("bob", "Bob", "", false).AutoApproveFollows);
    }

    [Fact]
    public async Task Register_RejectsAUsernameTakenInAnotherCase()
    {
        var h = new Harness();
        Assert.True((await h.RegisterAsync("alice", "a@example.com", GoodPassword, null)).Success);

        var result = await h.RegisterAsync("Alice", "b@example.com", GoodPassword, null);

        Assert.False(result.Success);
        Assert.Equal("Username is already taken.", result.Error);
    }

    [Fact]
    public async Task Register_StoresOnlyAHashOfTheSessionToken()
    {
        var h = new Harness();

        var result = await h.RegisterAsync("alice", "a@example.com", GoodPassword, null);

        var session = await h.Db.UserSessions.SingleAsync();
        Assert.NotEqual(result.AccessToken, session.TokenHash);
        Assert.DoesNotContain(result.AccessToken!, session.TokenHash);
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("  a ")]
    public async Task Register_RejectsShortUsername(string username)
    {
        var h = new Harness();

        Assert.False((await h.RegisterAsync(username, "a@example.com", GoodPassword, null)).Success);
    }

    [Fact]
    public async Task Register_RejectsOverlongUsername()
    {
        var h = new Harness();

        Assert.False((await h.RegisterAsync(new string('a', 65), "a@example.com", GoodPassword, null)).Success);
    }

    [Fact]
    public async Task Register_RejectsPasswordBelowMinimumLength()
    {
        var h = new Harness(new AuthOptions { MinPasswordLength = 12 });

        var result = await h.RegisterAsync("alice", "a@example.com", "short", null);

        Assert.False(result.Success);
        Assert.Empty(h.Db.LocalUsers);
    }

    [Fact]
    public async Task Register_RejectsDuplicateUsername_AndEmail_CaseInsensitively()
    {
        var h = new Harness();
        await h.RegisterAsync("alice", "alice@example.com", GoodPassword, null);

        var sameName = await h.RegisterAsync("alice", "other@example.com", GoodPassword, null);
        var sameEmail = await h.RegisterAsync("bob", "ALICE@example.com", GoodPassword, null);

        Assert.Equal("Username is already taken.", sameName.Error);
        Assert.Equal("Email is already registered.", sameEmail.Error);
        Assert.Single(h.Db.LocalUsers);
    }

    // ---- login ----

    [Fact]
    public async Task Login_Succeeds_ByUsername_AndByEmail()
    {
        var h = new Harness();
        await h.RegisterAsync("alice", "alice@example.com", GoodPassword, null);

        var byName = await h.Service.LoginAsync("alice", GoodPassword);
        var byEmail = await h.Service.LoginAsync(" Alice@Example.com ", GoodPassword);

        Assert.True(byName.Success);
        Assert.True(byEmail.Success);
        Assert.NotEqual(byName.AccessToken, byEmail.AccessToken);
    }

    [Fact]
    public async Task Login_Fails_ForWrongPassword_UnknownUser_AndUserWithoutPassword_WithSameError()
    {
        var h = new Harness();
        await h.RegisterAsync("alice", "alice@example.com", GoodPassword, null);
        h.Db.LocalUsers.Add(new LocalUser { Username = "actor-only" });
        await h.Db.SaveChangesAsync();

        var wrong = await h.Service.LoginAsync("alice", "not-the-password!!");
        var unknown = await h.Service.LoginAsync("nobody", GoodPassword);
        var noPassword = await h.Service.LoginAsync("actor-only", GoodPassword);

        Assert.All(new[] { wrong, unknown, noPassword }, r =>
        {
            Assert.False(r.Success);
            Assert.Null(r.AccessToken);
            Assert.Equal("Invalid username/email or password.", r.Error);
        });
    }

    [Fact]
    public async Task Login_AcceptsAPixelfedPassword_AndMovesItToOurHash()
    {
        var h = new Harness();
        // Pixelfed (Laravel) writes bcrypt hashes with the $2y$ prefix.
        var pixelfedHash = BCrypt.Net.BCrypt.HashPassword(GoodPassword, workFactor: 4).Replace("$2a$", "$2y$");
        h.Db.LocalUsers.Add(new LocalUser { Username = "andy", PasswordHash = pixelfedHash });
        await h.Db.SaveChangesAsync();

        Assert.False((await h.Service.LoginAsync("andy", "not-the-password!!")).Success);
        Assert.Equal(pixelfedHash, h.Db.LocalUsers.Single().PasswordHash);

        Assert.True((await h.Service.LoginAsync("andy", GoodPassword)).Success);
        var upgraded = h.Db.LocalUsers.Single().PasswordHash!;
        Assert.StartsWith("PBKDF2-SHA256$", upgraded);
        Assert.True((await h.Service.LoginAsync("andy", GoodPassword)).Success);
    }

    [Theory]
    [InlineData(100_000, true)]
    [InlineData(Passwords.Pbkdf2Iterations + 1000, false)]
    public async Task Login_ReplacesAHashWithFewerRounds_ButNeverOneWithMore(int rounds, bool replaced)
    {
        var h = new Harness();
        var salt = new byte[16];
        var stored = $"PBKDF2-SHA256${rounds}${Convert.ToBase64String(salt)}${Convert.ToBase64String(System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(GoodPassword, salt, rounds, System.Security.Cryptography.HashAlgorithmName.SHA256, 32))}";
        h.Db.LocalUsers.Add(new LocalUser { Username = "andy", PasswordHash = stored });
        await h.Db.SaveChangesAsync();

        Assert.False((await h.Service.LoginAsync("andy", "not-the-password!!")).Success);
        Assert.Equal(stored, h.Db.LocalUsers.Single().PasswordHash);

        Assert.True((await h.Service.LoginAsync("andy", GoodPassword)).Success);
        var after = h.Db.LocalUsers.Single().PasswordHash!;
        Assert.Equal(replaced, after != stored);
        Assert.StartsWith($"PBKDF2-SHA256${(replaced ? Passwords.Pbkdf2Iterations : rounds)}$", after);

        Assert.True((await h.Service.LoginAsync("andy", GoodPassword)).Success);
        Assert.Equal(after, h.Db.LocalUsers.Single().PasswordHash);
    }

    [Fact]
    public async Task Login_RefusesAMalformedBcryptHash()
    {
        var h = new Harness();
        h.Db.LocalUsers.Add(new LocalUser { Username = "andy", PasswordHash = "$2y$10$tooshort" });
        await h.Db.SaveChangesAsync();

        Assert.False((await h.Service.LoginAsync("andy", GoodPassword)).Success);
    }

    // ---- bearer tokens ----

    [Fact]
    public async Task Bearer_ResolvesUser_ForValidToken_CaseInsensitiveScheme()
    {
        var h = new Harness();
        var token = (await h.RegisterAsync("alice", "a@example.com", GoodPassword, null)).AccessToken;

        var user = await h.Service.GetUserFromBearerTokenAsync($"bearer {token}");

        Assert.Equal("alice", user!.Username);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Bearer ")]
    [InlineData("Basic abc")]
    [InlineData("Bearer not-a-real-token")]
    public async Task Bearer_ReturnsNull_ForMissingMalformedOrUnknownTokens(string? header)
    {
        var h = new Harness();
        await h.RegisterAsync("alice", "a@example.com", GoodPassword, null);

        Assert.Null(await h.Service.GetUserFromBearerTokenAsync(header));
    }

    [Fact]
    public async Task Bearer_ReturnsNull_ForExpiredAndRevokedSessions()
    {
        var h = new Harness();
        var expiredToken = (await h.RegisterAsync("alice", "a@example.com", GoodPassword, null)).AccessToken;
        var revokedToken = (await h.Service.LoginAsync("alice", GoodPassword)).AccessToken;
        var sessions = await h.Db.UserSessions.OrderBy(x => x.CreatedUtc).ToListAsync();
        sessions[0].ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        sessions[1].RevokedUtc = DateTimeOffset.UtcNow;
        await h.Db.SaveChangesAsync();

        Assert.Null(await h.Service.GetUserFromBearerTokenAsync($"Bearer {expiredToken}"));
        Assert.Null(await h.Service.GetUserFromBearerTokenAsync($"Bearer {revokedToken}"));
    }

    [Fact]
    public async Task Bearer_ReportsAdminFlag_AndAvatarPath()
    {
        var h = new Harness();
        var token = (await h.RegisterAsync("alice", "a@example.com", GoodPassword, null)).AccessToken;
        var user = await h.Db.LocalUsers.SingleAsync();
        user.Role = UserRole.Admin;
        user.IconUrl = "2026/01/01/abc.png";
        await h.Db.SaveChangesAsync();

        var resolved = await h.Service.GetUserFromBearerTokenAsync($"Bearer {token}");

        Assert.True(resolved!.IsAdmin);
        Assert.StartsWith("/api/users/alice/avatar?v=", resolved.IconUrl);
    }

    // ---- password reset ----

    [Fact]
    public async Task RequestReset_ReturnsNullAndSendsNothing_ForUnknownAccount()
    {
        var h = new Harness(new AuthOptions { ExposePasswordResetTokenInResponse = true });

        Assert.Null(await h.Service.RequestPasswordResetAsync("nobody"));
        Assert.Empty(h.Email.Sent);
    }

    [Fact]
    public async Task RequestReset_QueuesEmail_AndOnlyExposesTokenWhenConfigured()
    {
        var hidden = new Harness();
        await hidden.RegisterAsync("alice", "a@example.com", GoodPassword, null);
        var hiddenResult = await hidden.Service.RequestPasswordResetAsync("alice");

        var exposed = new Harness(new AuthOptions { ExposePasswordResetTokenInResponse = true });
        await exposed.RegisterAsync("alice", "a@example.com", GoodPassword, null);
        var exposedResult = await exposed.Service.RequestPasswordResetAsync("a@example.com");

        Assert.Null(hiddenResult);
        Assert.Single(hidden.Email.Sent);
        Assert.False(string.IsNullOrEmpty(exposedResult));
        Assert.Equal(exposedResult, Assert.Single(exposed.Email.Sent));
    }

    [Fact]
    public async Task ResetPassword_ChangesPassword_OnceOnly()
    {
        var h = new Harness(new AuthOptions { ExposePasswordResetTokenInResponse = true });
        await h.RegisterAsync("alice", "a@example.com", GoodPassword, null);
        var token = (await h.Service.RequestPasswordResetAsync("alice"))!;
        var session = (await h.Service.LoginAsync("alice", GoodPassword)).AccessToken!;

        Assert.True(await h.Service.ResetPasswordAsync(token, "a-brand-new-password"));

        Assert.Null(await h.Service.GetUserFromBearerTokenAsync($"Bearer {session}"));

        Assert.False((await h.Service.LoginAsync("alice", GoodPassword)).Success);
        Assert.True((await h.Service.LoginAsync("alice", "a-brand-new-password")).Success);
        Assert.False(await h.Service.ResetPasswordAsync(token, "yet-another-password!"));
    }

    [Fact]
    public async Task ResetPassword_Rejects_UnknownExpiredAndBlankTokens_AndShortPasswords()
    {
        var h = new Harness(new AuthOptions { ExposePasswordResetTokenInResponse = true });
        await h.RegisterAsync("alice", "a@example.com", GoodPassword, null);
        var token = (await h.Service.RequestPasswordResetAsync("alice"))!;

        Assert.False(await h.Service.ResetPasswordAsync("bogus", "a-brand-new-password"));
        Assert.False(await h.Service.ResetPasswordAsync("  ", "a-brand-new-password"));
        Assert.False(await h.Service.ResetPasswordAsync(token, "short"));

        (await h.Db.PasswordResetTokens.SingleAsync()).ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        await h.Db.SaveChangesAsync();
        Assert.False(await h.Service.ResetPasswordAsync(token, "a-brand-new-password"));
        Assert.True((await h.Service.LoginAsync("alice", GoodPassword)).Success);
    }

    [Fact]
    public async Task ResetToken_IsStoredHashed()
    {
        var h = new Harness(new AuthOptions { ExposePasswordResetTokenInResponse = true });
        await h.RegisterAsync("alice", "a@example.com", GoodPassword, null);

        var token = await h.Service.RequestPasswordResetAsync("alice");

        Assert.NotEqual(token, (await h.Db.PasswordResetTokens.SingleAsync()).TokenHash);
    }

    // ---- ops password set ----

    [Fact]
    public async Task SetPassword_EnforcesMinimumLength_AndKnownUser()
    {
        var h = new Harness();
        await h.RegisterAsync("alice", "a@example.com", GoodPassword, null);
        var id = (await h.Db.LocalUsers.SingleAsync()).Id;

        Assert.False(await h.Service.SetPasswordAsync(id, "short"));
        Assert.False(await h.Service.SetPasswordAsync(Guid.NewGuid(), "a-brand-new-password"));
        var session = (await h.Service.LoginAsync("alice", GoodPassword)).AccessToken!;
        Assert.True(await h.Service.SetPasswordAsync(id, "a-brand-new-password"));
        Assert.True((await h.Service.LoginAsync("alice", "a-brand-new-password")).Success);
        Assert.Null(await h.Service.GetUserFromBearerTokenAsync($"Bearer {session}"));
    }

    // ---- logout and password change ----

    [Fact]
    public async Task Logout_EndsOnlyThatSession()
    {
        var h = new Harness();
        await h.RegisterAsync("alice", "a@example.com", GoodPassword, null);
        var first = (await h.Service.LoginAsync("alice", GoodPassword)).AccessToken!;
        var second = (await h.Service.LoginAsync("alice", GoodPassword)).AccessToken!;

        await h.Service.LogoutAsync($"Bearer {first}");
        await h.Service.LogoutAsync("Bearer not-a-session");
        await h.Service.LogoutAsync(null);

        Assert.Null(await h.Service.GetUserFromBearerTokenAsync($"Bearer {first}"));
        Assert.NotNull(await h.Service.GetUserFromBearerTokenAsync($"Bearer {second}"));
    }

    [Fact]
    public async Task EndSession_TakesTheTokensHash_WhichCantSignIn()
    {
        var h = new Harness();
        await h.RegisterAsync("alice", "a@example.com", GoodPassword, null);
        var token = (await h.Service.LoginAsync("alice", GoodPassword)).AccessToken!;
        var other = (await h.Service.LoginAsync("alice", GoodPassword)).AccessToken!;
        // As the web app works it out.
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

        Assert.Null(await h.Service.GetUserFromBearerTokenAsync($"Bearer {hash}"));
        await h.Service.EndSessionAsync(null);
        await h.Service.EndSessionAsync(token);
        Assert.NotNull(await h.Service.GetUserFromBearerTokenAsync($"Bearer {token}"));

        await h.Service.EndSessionAsync(hash);
        Assert.Null(await h.Service.GetUserFromBearerTokenAsync($"Bearer {token}"));
        Assert.NotNull(await h.Service.GetUserFromBearerTokenAsync($"Bearer {other}"));
    }

    [Fact]
    public async Task ChangePassword_NeedsTheCurrentOne_AndTheMinimumLength()
    {
        var h = new Harness();
        await h.RegisterAsync("alice", "a@example.com", GoodPassword, null);
        var id = (await h.Db.LocalUsers.SingleAsync()).Id;

        Assert.NotNull(await h.Service.ChangePasswordAsync(id, "wrong-password", "a-brand-new-password"));
        Assert.NotNull(await h.Service.ChangePasswordAsync(id, GoodPassword, "short"));
        Assert.NotNull(await h.Service.ChangePasswordAsync(Guid.NewGuid(), GoodPassword, "a-brand-new-password"));
        Assert.True((await h.Service.LoginAsync("alice", GoodPassword)).Success);

        var current = (await h.Service.LoginAsync("alice", GoodPassword)).AccessToken!;
        var other = (await h.Service.LoginAsync("alice", GoodPassword)).AccessToken!;

        Assert.Null(await h.Service.ChangePasswordAsync(id, GoodPassword, "a-brand-new-password", $"Bearer {current}"));

        Assert.NotNull(await h.Service.GetUserFromBearerTokenAsync($"Bearer {current}"));
        Assert.Null(await h.Service.GetUserFromBearerTokenAsync($"Bearer {other}"));
        Assert.False((await h.Service.LoginAsync("alice", GoodPassword)).Success);
        Assert.True((await h.Service.LoginAsync("alice", "a-brand-new-password")).Success);
    }

    [Fact]
    public async Task Register_ReportsTheNameTaken_WhenAnotherSignUpWinsTheRace()
    {
        // Both sign-ups passed the lookup; the database's unique index refuses the second.
        var h = new Harness(users: new LosingRace());

        var result = await h.RegisterAsync("Alice", "a@example.com", GoodPassword, null);

        Assert.False(result.Success);
        Assert.Equal("Username or email is already taken.", result.Error);
    }

    [Fact]
    public async Task Login_SaysWhenAnAccountIsSuspended_AndRefusesDeletedOnes()
    {
        var h = new Harness();
        await h.RegisterAsync("alice", "alice@example.com", GoodPassword, null);
        await h.RegisterAsync("bob", "bob@example.com", GoodPassword, null);
        var alice = await h.Db.LocalUsers.SingleAsync(x => x.Username == "alice");
        var bob = await h.Db.LocalUsers.SingleAsync(x => x.Username == "bob");
        alice.SuspendedUtc = DateTimeOffset.UtcNow;
        bob.DeletedUtc = DateTimeOffset.UtcNow;
        await h.Db.SaveChangesAsync();

        Assert.Equal("This account has been suspended.", (await h.Service.LoginAsync("alice", GoodPassword)).Error);
        Assert.Equal("This account has been suspended.", (await h.Service.LoginAsync("alice@example.com", GoodPassword)).Error);
        Assert.Equal("Invalid username/email or password.", (await h.Service.LoginAsync("alice", "wrong password!")).Error);
        Assert.Equal("Invalid username/email or password.", (await h.Service.LoginAsync("bob", GoodPassword)).Error);
        Assert.Null(await h.Service.RequestPasswordResetAsync("alice@example.com"));
    }

    [Fact]
    public async Task Register_RefusesADeletedAccountsUsername()
    {
        var h = new Harness();
        await h.RegisterAsync("alice", "alice@example.com", GoodPassword, null);
        var alice = await h.Db.LocalUsers.SingleAsync();
        alice.DeletedUtc = DateTimeOffset.UtcNow;
        alice.Email = null;
        await h.Db.SaveChangesAsync();

        var again = await h.RegisterAsync("Alice", "new@example.com", GoodPassword, null);

        Assert.False(again.Success);
    }

    private sealed class LosingRace : IUserRepository
    {
        public Task<LocalUser?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<LocalUser?>(null);
        public Task<LocalUser?> FindByUsernameAsync(string username, CancellationToken cancellationToken = default) => Task.FromResult<LocalUser?>(null);
        public Task<LocalUser?> FindByEmailAsync(string email, CancellationToken cancellationToken = default) => Task.FromResult<LocalUser?>(null);
        public Task<LocalUser> CreateAsync(LocalUser user, CancellationToken cancellationToken = default) => throw new DbUpdateException("duplicate key value violates unique constraint \"IX_LocalUsers_Username_Lower\"");
        public Task<LocalUser> UpdateAsync(LocalUser user, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<LocalUser>> ListAsync(int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Harness
    {
        public Harness(AuthOptions? options = null, IUserRepository? users = null)
        {
            Db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options);
            Service = new AuthService(
                Db,
                users ?? new PostgresUserRepository(Db),
                Microsoft.Extensions.Options.Options.Create(options ?? new AuthOptions()),
                Email,
                NullLogger<AuthService>.Instance);
            Registrations = new Registrations(
                Db,
                users ?? new PostgresUserRepository(Db),
                Microsoft.Extensions.Options.Options.Create(options ?? new AuthOptions()),
                Microsoft.Extensions.Options.Options.Create(new RegistrationOptions { Mode = RegistrationMode.Open }),
                Microsoft.Extensions.Options.Options.Create(new EmailOptions()),
                Email,
                new PublicUrls(Microsoft.Extensions.Options.Options.Create(new FederationOptions())),
                NullLogger<Registrations>.Instance);
        }

        public AppDbContext Db { get; }
        public RecordingEmail Email { get; } = new();
        public AuthService Service { get; }
        public Registrations Registrations { get; }

        // Open registration without email delivery: accounts are created at once, as before invites and approval.
        public Task<RegisterResult> RegisterAsync(string username, string email, string password, string? inviteCode)
            => Registrations.RegisterAsync(new DefaultHttpContext().Request, new NewSignUp(username, email, password, inviteCode, null, true));
    }

    private sealed class RecordingEmail : IEmailNotificationService
    {
        public Task QueueEmailConfirmationAsync(string email, string username, string confirmLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueEmailChangeAsync(string newEmail, string username, string confirmLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueEmailChangeNoticeAsync(string currentEmail, string username, string newEmail, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueSignUpForReviewAsync(SignUp signUp, bool answered, string reviewLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueSignUpApprovedAsync(string email, string username, string signInLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueSignUpRejectedAsync(string email, string username, string? message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueSignUpQuestionAsync(string email, string username, string message, string replyLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueuePolicyChangeAsync(string email, string username, string title, DateOnly? effectiveDate, string? changelog, string pageLink, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public List<string> Sent { get; } = [];

        public Task QueuePasswordResetAsync(LocalUser user, string resetToken, DateTimeOffset expiresUtc, CancellationToken cancellationToken = default)
        {
            Sent.Add(resetToken);
            return Task.CompletedTask;
        }

        public Task QueueRemoteModerationReportAsync(string remoteActorId, IReadOnlyList<ReportNotice> reports, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
