using System.Formats.Cbor;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

public sealed class TwoFactorTests
{
    private const string Password = "correct horse battery";

    // ---- TOTP (RFC 6238) ----

    [Fact]
    public void Totp_MatchesTheRfcTestVectors()
    {
        // RFC 6238 appendix B, SHA-1, the last six of its eight digits.
        var key = Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal("287082", Totp.Code(key, 59 / 30));
        Assert.Equal("081804", Totp.Code(key, 1111111109 / 30));
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", Totp.ToBase32(key));
        Assert.Equal(key, Totp.FromBase32("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ"));
    }

    [Fact]
    public void Totp_AcceptsTheStepsAround_ButNotFurther_AndNotTwice()
    {
        var secret = Totp.NewSecret();
        var now = DateTimeOffset.UtcNow;
        var step = now.ToUnixTimeSeconds() / 30;

        Assert.Equal(step, Totp.Verify(secret, CodeAt(secret, step), null, now));
        Assert.Equal(step - 1, Totp.Verify(secret, CodeAt(secret, step - 1), null, now));
        Assert.Equal(step + 1, Totp.Verify(secret, CodeAt(secret, step + 1), null, now));
        Assert.Null(Totp.Verify(secret, CodeAt(secret, step - 2), null, now));
        Assert.Null(Totp.Verify(secret, CodeAt(secret, step), step, now));
        Assert.Equal(step, Totp.Verify(secret, $"{CodeAt(secret, step)[..3]} {CodeAt(secret, step)[3..]}", null, now));
        Assert.Null(Totp.Verify(secret, "12345", null, now));
        Assert.StartsWith("otpauth://totp/studiofed.example%3Aalice?secret=", Totp.OtpAuthUri("studiofed.example", "alice", secret));
    }

    // ---- setting up the app ----

    [Fact]
    public async Task SettingUpTheApp_NeedsAGoodCode_AndGivesTenRecoveryCodesOnce()
    {
        var kit = new Kit();
        var alice = kit.User("alice");

        var (secret, uri) = (await kit.TwoFactor.BeginTotpAsync(Request(), alice.Id))!.Value;
        Assert.Contains($"secret={secret}", uri);
        Assert.False((await kit.TwoFactor.StatusAsync(alice.Id)).Enabled);

        Assert.Null(await kit.TwoFactor.ConfirmTotpAsync(alice.Id, "000000"));
        var codes = await kit.TwoFactor.ConfirmTotpAsync(alice.Id, Now(secret));

        Assert.Equal(10, codes!.Count);
        Assert.All(codes, c => Assert.Matches("^[a-z2-7]{5}-[a-z2-7]{5}$", c));
        var status = await kit.TwoFactor.StatusAsync(alice.Id);
        Assert.True(status.Enabled);
        Assert.True(status.TotpEnabled);
        Assert.Equal(10, status.RecoveryCodesLeft);
        Assert.Null(await kit.TwoFactor.BeginTotpAsync(Request(), alice.Id));
    }

    [Fact]
    public async Task TurningTheAppOff_NeedsThePasswordAndASecondFactor_AndWithNothingLeftTheRecoveryCodesGo()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        await kit.EnableTotpAsync(alice);

        Assert.NotNull(await kit.TwoFactor.DisableTotpAsync(Request(), alice.Id, "wrong", await kit.StepUpAsync(alice, kit.RecoveryCodes[0])));
        // A stolen session that knows the password still can't: it needs the app or a recovery code too.
        Assert.NotNull(await kit.TwoFactor.DisableTotpAsync(Request(), alice.Id, Password, null));
        Assert.NotNull(await kit.TwoFactor.DisableTotpAsync(Request(), alice.Id, Password, await kit.StepUpAsync(alice, "000000")));
        Assert.True((await kit.TwoFactor.StatusAsync(alice.Id)).TotpEnabled);

        Assert.Null(await kit.TwoFactor.DisableTotpAsync(Request(), alice.Id, Password, await kit.StepUpAsync(alice, kit.RecoveryCodes[1])));

        var status = await kit.TwoFactor.StatusAsync(alice.Id);
        Assert.False(status.Enabled);
        Assert.Equal(0, status.RecoveryCodesLeft);
        Assert.True((await kit.Auth.LoginAsync("alice", Password)).Success);
    }

    // ---- signing in ----

    [Fact]
    public async Task APassword_NoLongerSignsInAlone()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        await kit.EnableTotpAsync(alice);

        var result = await kit.Auth.LoginAsync("alice", Password);

        Assert.False(result.Success);
        Assert.Null(result.AccessToken);
        Assert.Equal(SignUpCodes.TwoFactorRequired, result.Code);
        Assert.Empty(kit.Db.UserSessions);

        var answer = Assert.IsType<ObjectResult>(await kit.AuthApi().Login(new LoginRequest("alice", Password), CancellationToken.None));
        Assert.Equal(403, answer.StatusCode);
        var body = JsonSerializer.SerializeToElement(answer.Value, JsonSerializerOptions.Web);
        Assert.Equal("two_factor_required", body.GetProperty("code").GetString());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("challenge").GetString()));
        Assert.Equal(["totp", "recovery_code"], body.GetProperty("methods").EnumerateArray().Select(x => x.GetString()));
        Assert.False(body.TryGetProperty("user", out _));
        Assert.False(body.TryGetProperty("token", out _));
    }

    [Fact]
    public async Task TheAppsCode_FinishesSigningIn_ButNotTwice()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var secret = await kit.EnableTotpAsync(alice, skipCurrentStep: true);

        var code = Now(secret);
        var signedIn = await kit.TwoFactor.FinishSecondFactorAsync(Request(), await kit.ChallengeAsync(alice), code, null);
        Assert.True(signedIn.Success);
        Assert.Equal(alice.Id, (await kit.Auth.GetUserFromBearerTokenAsync($"Bearer {signedIn.AccessToken}"))!.Id);

        var replay = await kit.TwoFactor.FinishSecondFactorAsync(Request(), await kit.ChallengeAsync(alice), code, null);
        Assert.False(replay.Success);
    }

    [Fact]
    public async Task ARecoveryCode_SignsInOnce()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        await kit.EnableTotpAsync(alice);
        var code = kit.RecoveryCodes[0];

        Assert.True((await kit.TwoFactor.FinishSecondFactorAsync(Request(), await kit.ChallengeAsync(alice), code.ToUpperInvariant(), null)).Success);
        Assert.False((await kit.TwoFactor.FinishSecondFactorAsync(Request(), await kit.ChallengeAsync(alice), code, null)).Success);
        Assert.Equal(9, (await kit.TwoFactor.StatusAsync(alice.Id)).RecoveryCodesLeft);
    }

    [Fact]
    public async Task AChallenge_TakesFiveWrongAnswers_ThenEnds()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var secret = await kit.EnableTotpAsync(alice, skipCurrentStep: true);
        var challenge = await kit.ChallengeAsync(alice);

        for (var i = 0; i < 5; i++)
        {
            Assert.False((await kit.TwoFactor.FinishSecondFactorAsync(Request(), challenge, "000000", null)).Success);
        }

        Assert.False((await kit.TwoFactor.FinishSecondFactorAsync(Request(), challenge, Now(secret), null)).Success);
        Assert.False((await kit.TwoFactor.FinishSecondFactorAsync(Request(), "made-up", Now(secret), null)).Success);
    }

    [Fact]
    public async Task NewRecoveryCodes_NeedThePasswordAndASecondFactor_AndReplaceTheOldOnes()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        await kit.EnableTotpAsync(alice);
        var old = kit.RecoveryCodes[0];

        Assert.NotNull((await kit.TwoFactor.NewRecoveryCodesAsync(Request(), alice.Id, "wrong", await kit.StepUpAsync(alice, kit.RecoveryCodes[1]))).Error);
        Assert.NotNull((await kit.TwoFactor.NewRecoveryCodesAsync(Request(), alice.Id, Password, null)).Error);
        var (fresh, error) = await kit.TwoFactor.NewRecoveryCodesAsync(Request(), alice.Id, Password, await kit.StepUpAsync(alice, kit.RecoveryCodes[2]));

        Assert.Null(error);
        Assert.Equal(10, fresh!.Count);
        Assert.False((await kit.TwoFactor.FinishSecondFactorAsync(Request(), await kit.ChallengeAsync(alice), old, null)).Success);
        Assert.True((await kit.TwoFactor.FinishSecondFactorAsync(Request(), await kit.ChallengeAsync(alice), fresh[0], null)).Success);
    }

    // ---- passkeys ----

    [Fact]
    public async Task APasskey_IsRegisteredUnderTheServersBrandedName()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        Assert.Equal("Studiofed", RpName(await kit.TwoFactor.BeginPasskeyRegistrationAsync(Request(), alice.Id)));

        await new Branding(kit.Db).SaveAsync(new BrandingEdit("Fox Photos", LandingModes.Default, null, null));

        Assert.Equal("Fox Photos", RpName(await kit.TwoFactor.BeginPasskeyRegistrationAsync(Request(), alice.Id)));

        static string? RpName(ChallengeStart start) => start.PasskeyOptions!.Value.GetProperty("rp").GetProperty("name").GetString();
    }

    [Fact]
    public async Task APasskey_CanBeRegistered_ThenAnswersTheSecondStep_AndSignsInAlone()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var device = new SoftwareAuthenticator();

        var registration = await kit.TwoFactor.BeginPasskeyRegistrationAsync(Request(), alice.Id);
        var (passkey, codes, error) = await kit.TwoFactor.FinishPasskeyRegistrationAsync(Request(), alice.Id, registration.Challenge, "Laptop", device.Create(registration.PasskeyOptions!.Value), Password, null);
        Assert.Null(error);
        Assert.Equal("Laptop", passkey!.Name);
        Assert.Equal(10, codes.Count);
        Assert.True((await kit.TwoFactor.StatusAsync(alice.Id)).Enabled);

        // The password now needs the passkey too.
        var prompt = await kit.TwoFactor.BeginSecondFactorAsync(Request(), alice.Id);
        Assert.Equal(["passkey", "recovery_code"], prompt.Methods);
        var second = await kit.TwoFactor.FinishSecondFactorAsync(Request(), prompt.Challenge, null, device.Get(prompt.PasskeyOptions!.Value));
        Assert.True(second.Success, second.Error);

        // And the passkey signs in by itself, naming the account.
        var start = await kit.TwoFactor.BeginPasskeySignInAsync(Request());
        var alone = await kit.TwoFactor.FinishPasskeySignInAsync(Request(), start.Challenge, device.Get(start.PasskeyOptions!.Value));
        Assert.True(alone.Success, alone.Error);
        Assert.Equal("alice", alone.User!.Username);

        var stored = await kit.Db.Passkeys.SingleAsync();
        Assert.Equal(2, stored.SignCount);
        Assert.NotNull(stored.LastUsedUtc);
    }

    [Fact]
    public async Task APasskey_FromAnotherSite_OrAnsweringAnotherChallenge_IsRefused()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var device = new SoftwareAuthenticator();
        var registration = await kit.TwoFactor.BeginPasskeyRegistrationAsync(Request(), alice.Id);
        await kit.TwoFactor.FinishPasskeyRegistrationAsync(Request(), alice.Id, registration.Challenge, "Laptop", device.Create(registration.PasskeyOptions!.Value), Password, null);

        var start = await kit.TwoFactor.BeginPasskeySignInAsync(Request());
        var phished = await kit.TwoFactor.FinishPasskeySignInAsync(Request(), start.Challenge, device.Get(start.PasskeyOptions!.Value, origin: "https://studiofed.evil"));
        Assert.False(phished.Success);

        var first = await kit.TwoFactor.BeginPasskeySignInAsync(Request());
        var second = await kit.TwoFactor.BeginPasskeySignInAsync(Request());
        Assert.False((await kit.TwoFactor.FinishPasskeySignInAsync(Request(), second.Challenge, device.Get(first.PasskeyOptions!.Value))).Success);
    }

    [Fact]
    public async Task AnotherAccountsPasskey_DoesNotAnswerYourSecondStep()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var bob = kit.User("bob");
        await kit.EnableTotpAsync(alice);
        var bobsDevice = new SoftwareAuthenticator();
        var registration = await kit.TwoFactor.BeginPasskeyRegistrationAsync(Request(), bob.Id);
        await kit.TwoFactor.FinishPasskeyRegistrationAsync(Request(), bob.Id, registration.Challenge, "Bob's", bobsDevice.Create(registration.PasskeyOptions!.Value), Password, null);

        // A challenge for alice carries no passkey options, so borrow a sign-in one for the signature.
        var options = (await kit.TwoFactor.BeginPasskeySignInAsync(Request())).PasskeyOptions!.Value;
        var result = await kit.TwoFactor.FinishSecondFactorAsync(Request(), await kit.ChallengeAsync(alice), null, bobsDevice.Get(options));

        Assert.False(result.Success);
    }

    [Fact]
    public async Task RemovingTheLastPasskey_NeedsThePasswordAndThePasskey_AndTurnsTwoFactorOff()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var device = new SoftwareAuthenticator();
        var registration = await kit.TwoFactor.BeginPasskeyRegistrationAsync(Request(), alice.Id);
        var (passkey, _, _) = await kit.TwoFactor.FinishPasskeyRegistrationAsync(Request(), alice.Id, registration.Challenge, "Laptop", device.Create(registration.PasskeyOptions!.Value), Password, null);

        Assert.NotNull(await kit.TwoFactor.RemovePasskeyAsync(Request(), alice.Id, passkey!.Id, "wrong", null));
        Assert.NotNull(await kit.TwoFactor.RemovePasskeyAsync(Request(), alice.Id, passkey.Id, Password, null));

        var stepUp = await kit.TwoFactor.BeginStepUpAsync(Request(), alice.Id);
        Assert.Equal(["passkey", "recovery_code"], stepUp.Methods);
        var answer = new StepUp(stepUp.Challenge, null, device.Get(stepUp.PasskeyOptions!.Value));
        Assert.Null(await kit.TwoFactor.RemovePasskeyAsync(Request(), alice.Id, passkey.Id, Password, answer));

        Assert.False((await kit.TwoFactor.StatusAsync(alice.Id)).Enabled);
        Assert.Empty(kit.Db.Passkeys);
        Assert.Empty(kit.Db.RecoveryCodes);
    }

    [Fact]
    public async Task AddingAPasskey_NeedsThePassword()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var device = new SoftwareAuthenticator();
        var registration = await kit.TwoFactor.BeginPasskeyRegistrationAsync(Request(), alice.Id);

        var (passkey, _, error) = await kit.TwoFactor.FinishPasskeyRegistrationAsync(Request(), alice.Id, registration.Challenge, "Laptop", device.Create(registration.PasskeyOptions!.Value), "wrong", null);

        Assert.Null(passkey);
        Assert.NotNull(error);
        Assert.Empty(kit.Db.Passkeys);
    }

    [Fact]
    public async Task AddingAPasskey_WithTwoFactorOn_NeedsASecondFactor()
    {
        // A passkey signs in by itself: a stolen session adding one would keep the account even after a password change.
        var kit = new Kit();
        var alice = kit.User("alice");
        await kit.EnableTotpAsync(alice);
        var device = new SoftwareAuthenticator();

        var first = await kit.TwoFactor.BeginPasskeyRegistrationAsync(Request(), alice.Id);
        var (refused, _, error) = await kit.TwoFactor.FinishPasskeyRegistrationAsync(Request(), alice.Id, first.Challenge, "Thief", device.Create(first.PasskeyOptions!.Value), Password, null);
        Assert.Null(refused);
        Assert.NotNull(error);

        var second = await kit.TwoFactor.BeginPasskeyRegistrationAsync(Request(), alice.Id);
        var (added, _, _) = await kit.TwoFactor.FinishPasskeyRegistrationAsync(
            Request(), alice.Id, second.Challenge, "Laptop", device.Create(second.PasskeyOptions!.Value), Password, await kit.StepUpAsync(alice, kit.RecoveryCodes[0]));
        Assert.NotNull(added);
    }

    [Fact]
    public async Task AStepUpChallenge_IsOnlyForItsOwnAccount()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var bob = kit.User("bob");
        await kit.EnableTotpAsync(alice);
        var aliceCodes = kit.RecoveryCodes;
        await kit.EnableTotpAsync(bob);

        // Bob's challenge, answered with alice's code, doesn't change alice's settings.
        var bobs = await kit.TwoFactor.BeginStepUpAsync(Request(), bob.Id);
        Assert.NotNull(await kit.TwoFactor.DisableTotpAsync(Request(), alice.Id, Password, new StepUp(bobs.Challenge, aliceCodes[0], null)));
        // Nor does a sign-in challenge stand in for a step-up one.
        Assert.NotNull(await kit.TwoFactor.DisableTotpAsync(Request(), alice.Id, Password, new StepUp(await kit.ChallengeAsync(alice), aliceCodes[0], null)));
        Assert.True((await kit.TwoFactor.StatusAsync(alice.Id)).TotpEnabled);
    }

    [Fact]
    public async Task WrongCodes_AreCountedPerAccount_AcrossChallenges()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var secret = await kit.EnableTotpAsync(alice, skipCurrentStep: true);

        // Two challenges' worth of wrong codes, as from signing in again with the password each time.
        for (var i = 0; i < TwoFactor.MaxFailuresPerWindow; i++)
        {
            var challenge = await kit.ChallengeAsync(alice);
            Assert.False((await kit.TwoFactor.FinishSecondFactorAsync(Request(), challenge, "000000", null)).Success);
        }

        var locked = await kit.TwoFactor.FinishSecondFactorAsync(Request(), await kit.ChallengeAsync(alice), Now(secret), null);
        Assert.False(locked.Success);
        Assert.Contains("15 minutes", locked.Error);
        Assert.NotNull(await kit.TwoFactor.DisableTotpAsync(Request(), alice.Id, Password, await kit.StepUpAsync(alice, Now(secret))));

        // Once the window has passed, the right code works again.
        foreach (var challenge in kit.Db.AuthChallenges)
        {
            challenge.CreatedUtc -= TwoFactor.FailureWindow;
        }

        await kit.Db.SaveChangesAsync();
        Assert.True((await kit.TwoFactor.FinishSecondFactorAsync(Request(), await kit.ChallengeAsync(alice), Now(secret), null)).Success);
    }

    [Fact]
    public async Task TurningTwoFactorOn_SignsOutOtherSessions()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var current = await Passwords.CreateSessionAsync(kit.Db, alice.Id, 7, CancellationToken.None);
        var other = await Passwords.CreateSessionAsync(kit.Db, alice.Id, 7, CancellationToken.None);

        var (secret, _) = (await kit.TwoFactor.BeginTotpAsync(Request(), alice.Id))!.Value;
        Assert.NotNull(await kit.TwoFactor.ConfirmTotpAsync(alice.Id, Now(secret), $"Bearer {current}"));

        Assert.NotNull(await kit.Auth.GetUserFromBearerTokenAsync($"Bearer {current}"));
        Assert.Null(await kit.Auth.GetUserFromBearerTokenAsync($"Bearer {other}"));
    }

    [Fact]
    public async Task OneCode_RacedFromTwoRequests_SignsInOnce()
    {
        var name = Guid.NewGuid().ToString();
        var setup = new Kit(name);
        var alice = setup.User("alice");
        var secret = await setup.EnableTotpAsync(alice, skipCurrentStep: true);
        var first = await setup.ChallengeAsync(alice);
        var second = await setup.ChallengeAsync(alice);

        // Two requests, each with its own context, both reading the account before either saves.
        var a = new Kit(name);
        var b = new Kit(name);
        _ = await a.Db.LocalUsers.FirstAsync(x => x.Id == alice.Id);
        _ = await b.Db.LocalUsers.FirstAsync(x => x.Id == alice.Id);

        var code = Now(secret);
        var results = new[]
        {
            await a.TwoFactor.FinishSecondFactorAsync(Request(), first, code, null),
            await b.TwoFactor.FinishSecondFactorAsync(Request(), second, code, null)
        };

        Assert.Single(results, r => r.Success);
    }

    // ---- admins ----

    [Fact]
    public async Task OpsReset_TurnsEverythingOff()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        await kit.EnableTotpAsync(alice);

        Assert.True(await kit.TwoFactor.ResetAsync(alice.Id));
        Assert.False(await kit.TwoFactor.ResetAsync(Guid.NewGuid()));

        Assert.False((await kit.TwoFactor.StatusAsync(alice.Id)).Enabled);
        Assert.True((await kit.Auth.LoginAsync("alice", Password)).Success);
    }

    [Theory]
    [InlineData(true, false, "GET", "/api/feed", true)]
    [InlineData(true, false, "POST", "/api/images", true)]
    [InlineData(true, false, "GET", "/api/ops/users", true)]
    [InlineData(true, false, "POST", "/api/auth/two-factor/totp", false)]
    [InlineData(true, false, "GET", "/api/auth/me", false)]
    [InlineData(true, false, "GET", "/api/instance", false)]
    [InlineData(true, true, "GET", "/api/feed", false)]
    [InlineData(false, false, "GET", "/api/feed", false)]
    public async Task AdminsWithoutTwoFactor_CanOnlySetItUp(bool admin, bool twoFactor, string method, string path, bool refused)
    {
        var filter = new TwoFactorEnrolmentFilter(new FixedUser(new AuthUser(Guid.NewGuid(), "alice", null, admin ? UserRole.Admin : UserRole.User, null, TwoFactorEnabled: twoFactor)));
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Path = path;
        http.Request.Headers.Authorization = "Bearer token";
        var context = new ActionExecutingContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), [], new Dictionary<string, object?>(), controller: new object());
        var ran = false;

        await filter.OnActionExecutionAsync(context, () =>
        {
            ran = true;
            return Task.FromResult(new ActionExecutedContext(context, [], controller: new object()));
        });

        Assert.Equal(!refused, ran);
        Assert.Equal(refused ? 403 : null, (context.Result as ObjectResult)?.StatusCode);
    }

    [Fact]
    public void TheSignedInUser_SaysWhetherTwoFactorIsRequired()
    {
        Assert.True(new AuthUser(Guid.NewGuid(), "admin", null, UserRole.Admin, null).TwoFactorRequired);
        Assert.False(new AuthUser(Guid.NewGuid(), "admin", null, UserRole.Admin, null, TwoFactorEnabled: true).TwoFactorRequired);
        Assert.False(new AuthUser(Guid.NewGuid(), "alice", null, UserRole.User, null).TwoFactorRequired);
        Assert.True(new AuthUser(Guid.NewGuid(), "mod", null, UserRole.Moderator, null).TwoFactorRequired);
        Assert.False(new AuthUser(Guid.NewGuid(), "mod", null, UserRole.Moderator, null, TwoFactorEnabled: true).TwoFactorRequired);
    }

    [Theory]
    [InlineData(UserRole.User, false, false)]
    [InlineData(UserRole.Moderator, false, true)]
    [InlineData(UserRole.Admin, true, true)]
    public void TheSignedInUser_SaysWhetherItIsAdminOrStaff(UserRole role, bool admin, bool staff)
    {
        var user = new AuthUser(Guid.NewGuid(), "someone", null, role, null);

        Assert.Equal((admin, staff), (user.IsAdmin, user.IsStaff));
    }

    // ---- helpers ----

    private static string Now(string secret) => CodeAt(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30);

    private static string CodeAt(string secret, long step) => Totp.Code(Totp.FromBase32(secret), step);

    private sealed class Kit
    {
        public AppDbContext Db { get; }
        public TwoFactor TwoFactor { get; }
        public AuthService Auth { get; }
        public IReadOnlyList<string> RecoveryCodes { get; private set; } = [];

        /// <param name="database">An in-memory database to share with another kit, as two requests share Postgres.</param>
        public Kit(string? database = null)
        {
            Db = new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(database ?? Guid.NewGuid().ToString()).Options);
            var auth = Microsoft.Extensions.Options.Options.Create(new AuthOptions());
            TwoFactor = new TwoFactor(Db, new PublicUrls(InteractionKit.Options()), auth);
            Auth = new AuthService(Db, new PostgresUserRepository(Db), auth, new SignUpEmail(), NullLogger<AuthService>.Instance);
        }

        public LocalUser User(string username)
        {
            var user = new LocalUser { Username = username, PasswordHash = Passwords.Hash(Password) };
            Db.LocalUsers.Add(user);
            Db.SaveChanges();
            return user;
        }

        /// <summary>
        /// Sets up the app. With <paramref name="skipCurrentStep"/>, the code used to confirm is the previous step's,
        /// so the current step's code is still unused for the test.
        /// </summary>
        public async Task<string> EnableTotpAsync(LocalUser user, bool skipCurrentStep = false)
        {
            var (secret, _) = (await TwoFactor.BeginTotpAsync(Request(), user.Id))!.Value;
            var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30 - (skipCurrentStep ? 1 : 0);
            RecoveryCodes = (await TwoFactor.ConfirmTotpAsync(user.Id, CodeAt(secret, step)))!;
            return secret;
        }

        public async Task<string> ChallengeAsync(LocalUser user) => (await TwoFactor.BeginSecondFactorAsync(Request(), user.Id)).Challenge;

        /// <summary>A step-up challenge for <paramref name="user"/>, answered with <paramref name="code"/>.</summary>
        public async Task<StepUp> StepUpAsync(LocalUser user, string code) => new((await TwoFactor.BeginStepUpAsync(Request(), user.Id)).Challenge, code, null);

        public ApiAuthController AuthApi() => new(Auth, null!, Microsoft.Extensions.Options.Options.Create(new AuthOptions()), TwoFactor)
        {
            ControllerContext = Context()
        };
    }

    private sealed class FixedUser(AuthUser user) : IAuthService
    {
        public Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default) => Task.FromResult<AuthUser?>(user);
        public Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>
    /// A passkey in software: a P-256 key that answers WebAuthn options as a browser would, with "none" attestation,
    /// for https://studiofed.example. Each signature counts up.
    /// </summary>
    private sealed class SoftwareAuthenticator
    {
        private const string Origin = Base;
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly byte[] _credentialId = RandomNumberGenerator.GetBytes(16);
        private byte[] _userHandle = [];
        private uint _counter;

        public JsonElement Create(JsonElement options)
        {
            _userHandle = Base64Url(options.GetProperty("user").GetProperty("id").GetString()!);
            var clientData = ClientData("webauthn.create", options.GetProperty("challenge").GetString()!, Origin);

            var parameters = _key.ExportParameters(false);
            var cose = new CborWriter();
            cose.WriteStartMap(5);
            cose.WriteInt32(1); cose.WriteInt32(2);      // kty: EC2
            cose.WriteInt32(3); cose.WriteInt32(-7);     // alg: ES256
            cose.WriteInt32(-1); cose.WriteInt32(1);     // crv: P-256
            cose.WriteInt32(-2); cose.WriteByteString(parameters.Q.X!);
            cose.WriteInt32(-3); cose.WriteByteString(parameters.Q.Y!);
            cose.WriteEndMap();

            var authData = AuthData(0x45, [.. new byte[16], (byte)(_credentialId.Length >> 8), (byte)_credentialId.Length, .. _credentialId, .. cose.Encode()]);
            var attestation = new CborWriter();
            attestation.WriteStartMap(3);
            attestation.WriteTextString("fmt"); attestation.WriteTextString("none");
            attestation.WriteTextString("attStmt"); attestation.WriteStartMap(0); attestation.WriteEndMap();
            attestation.WriteTextString("authData"); attestation.WriteByteString(authData);
            attestation.WriteEndMap();

            return JsonSerializer.SerializeToElement(new
            {
                id = Base64Url(_credentialId),
                rawId = Base64Url(_credentialId),
                type = "public-key",
                response = new { attestationObject = Base64Url(attestation.Encode()), clientDataJSON = Base64Url(clientData), transports = new[] { "internal" } },
                clientExtensionResults = new { }
            });
        }

        public JsonElement Get(JsonElement options, string origin = Origin)
        {
            var clientData = ClientData("webauthn.get", options.GetProperty("challenge").GetString()!, origin);
            var authData = AuthData(0x05, []);
            var signature = _key.SignData([.. authData, .. SHA256.HashData(clientData)], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return JsonSerializer.SerializeToElement(new
            {
                id = Base64Url(_credentialId),
                rawId = Base64Url(_credentialId),
                type = "public-key",
                response = new
                {
                    authenticatorData = Base64Url(authData),
                    clientDataJSON = Base64Url(clientData),
                    signature = Base64Url(signature),
                    userHandle = Base64Url(_userHandle)
                },
                clientExtensionResults = new { }
            });
        }

        // rpIdHash, flags (UP, UV, and AT when registering), the counter, then whatever follows.
        private byte[] AuthData(byte flags, byte[] rest)
        {
            var counter = _counter++;
            return [.. SHA256.HashData(Encoding.UTF8.GetBytes("studiofed.example")), flags, (byte)(counter >> 24), (byte)(counter >> 16), (byte)(counter >> 8), (byte)counter, .. rest];
        }

        private static byte[] ClientData(string type, string challenge, string origin)
            => JsonSerializer.SerializeToUtf8Bytes(new { type, challenge, origin, crossOrigin = false });

        private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static byte[] Base64Url(string text)
        {
            var padded = text.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(padded + new string('=', (4 - padded.Length % 4) % 4));
        }
    }
}
