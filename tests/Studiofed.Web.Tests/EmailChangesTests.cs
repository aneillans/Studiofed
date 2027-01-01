using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

public sealed class EmailChangesTests
{
    private const string Password = "correct horse battery";
    private const string Old = "old@example.com";
    private const string New = "new@example.com";

    [Fact]
    public async Task Change_WaitsForTheLinkSentToTheNewAddress_AndTellsTheOldOne()
    {
        var kit = new Kit();
        var alice = kit.User();
        kit.Db.PasswordResetTokens.Add(new PasswordResetToken { LocalUserId = alice.Id, TokenHash = "sent-to-old", ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) });
        await kit.Db.SaveChangesAsync();

        Assert.Equal(new EmailChangeResult(null, EmailChangeOutcome.ConfirmEmail), await kit.RequestAsync($" {New.ToUpperInvariant()} "));

        Assert.Equal((Old, New), await kit.Changes.StatusAsync(alice.Id));
        Assert.Equal((Old, New), Assert.Single(kit.Email.ChangeNotices));
        var (sentTo, link) = Assert.Single(kit.Email.Changes);
        Assert.Equal(New, sentTo);
        Assert.StartsWith($"{Base}/confirm-new-email?token=", link);
        Assert.Null((await kit.Db.PasswordResetTokens.SingleAsync()).UsedUtc);

        Assert.Null(await kit.Changes.ConfirmAsync(kit.Token));

        Assert.Equal((New, null), await kit.Changes.StatusAsync(alice.Id));
        Assert.NotNull((await kit.Db.PasswordResetTokens.SingleAsync()).UsedUtc);
        Assert.NotNull(await kit.Changes.ConfirmAsync(kit.Token));
    }

    [Theory]
    [InlineData("wrong password", New)]
    [InlineData(null, New)]
    [InlineData(Password, "nonsense")]
    [InlineData(Password, Old)]
    [InlineData(Password, "taken@example.com")]
    [InlineData(Password, "suspended@example.com")]
    [InlineData(Password, "signing-up@example.com")]
    public async Task Change_IsRefused(string? password, string email)
    {
        var kit = new Kit();
        var alice = kit.User();
        kit.Db.AddRange(
            new LocalUser { Username = "bob", Email = "taken@example.com" },
            new LocalUser { Username = "eve", Email = "suspended@example.com", SuspendedUtc = DateTimeOffset.UtcNow },
            new SignUp { Username = "sam", NormalizedUsername = "sam", Email = "signing-up@example.com", EmailConfirmedUtc = DateTimeOffset.UtcNow });
        await kit.Db.SaveChangesAsync();

        Assert.NotNull((await kit.RequestAsync(email, password)).Error);

        Assert.Equal((Old, null), await kit.Changes.StatusAsync(alice.Id));
        Assert.Empty(kit.Email.Changes);
    }

    [Fact]
    public async Task Change_WithTwoFactorOn_NeedsASecondFactor()
    {
        var kit = new Kit();
        var alice = kit.User();
        var codes = await kit.EnableTotpAsync(alice);

        Assert.NotNull((await kit.RequestAsync(New)).Error);
        Assert.Empty(kit.Email.Changes);

        var challenge = (await kit.TwoFactor.BeginStepUpAsync(Request(), alice.Id)).Challenge;
        Assert.Null((await kit.RequestAsync(New, stepUp: new StepUp(challenge, codes[0], null))).Error);
        Assert.Single(kit.Email.Changes);
    }

    [Fact]
    public async Task Change_AppliesAtOnce_WhereNoEmailIsSent()
    {
        var kit = new Kit(sendsEmail: false);
        var alice = kit.User();

        Assert.NotNull((await kit.RequestAsync(New, "wrong password")).Error);
        Assert.Equal(new EmailChangeResult(null, EmailChangeOutcome.Changed), await kit.RequestAsync(New));

        Assert.Equal((New, null), await kit.Changes.StatusAsync(alice.Id));
        Assert.Empty(kit.Email.Changes);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("cancelled")]
    [InlineData("replaced")]
    [InlineData("taken")]
    [InlineData("password changed")]
    [InlineData("password reset")]
    [InlineData("password set")]
    [InlineData("two-factor turned on")]
    public async Task ALink_StopsWorking(string why)
    {
        var kit = new Kit();
        var alice = kit.User();
        await kit.RequestAsync(New);
        var token = kit.Token;
        switch (why)
        {
            case "expired":
                alice.EmailChangeExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
                break;
            case "cancelled":
                await kit.Changes.CancelAsync(alice.Id);
                break;
            case "replaced":
                await kit.WaitAsync();
                await kit.RequestAsync("other@example.com");
                break;
            case "taken":
                kit.Db.LocalUsers.Add(new LocalUser { Username = "bob", Email = New });
                break;
            case "password changed":
                Assert.Null(await kit.Auth.ChangePasswordAsync(alice.Id, Password, "another long password"));
                break;
            case "password reset":
                kit.Db.PasswordResetTokens.Add(new PasswordResetToken { LocalUserId = alice.Id, TokenHash = Passwords.HashToken("reset"), ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) });
                await kit.Db.SaveChangesAsync();
                Assert.True(await kit.Auth.ResetPasswordAsync("reset", "another long password"));
                break;
            case "password set":
                Assert.True(await kit.Auth.SetPasswordAsync(alice.Id, "another long password"));
                break;
            case "two-factor turned on":
                await kit.EnableTotpAsync(alice);
                break;
        }

        await kit.Db.SaveChangesAsync();

        Assert.NotNull(await kit.Changes.ConfirmAsync(token));

        Assert.Equal(Old, (await kit.Changes.StatusAsync(alice.Id)).Email);
    }

    // Two requests at once: each read the account before the other saved.
    [Theory]
    [InlineData("reset")]
    [InlineData("set")]
    [InlineData("two-factor")]
    public async Task AChangeAskedForMeanwhile_EndsWithTheOldPassword(string how)
    {
        var name = Guid.NewGuid().ToString();
        var kit = new Kit(name);
        var alice = kit.User();
        kit.Db.PasswordResetTokens.Add(new PasswordResetToken { LocalUserId = alice.Id, TokenHash = Passwords.HashToken("reset"), ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) });
        await kit.Db.SaveChangesAsync();
        var asking = new Kit(name);
        await asking.RequestAsync(New);

        // The first kit still has the account as it was before that.
        switch (how)
        {
            case "reset":
                Assert.True(await kit.Auth.ResetPasswordAsync("reset", "another long password"));
                break;
            case "set":
                Assert.True(await kit.Auth.SetPasswordAsync(alice.Id, "another long password"));
                break;
            case "two-factor":
                await kit.EnableTotpAsync(alice);
                break;
        }

        // Nor can one be started or confirmed from what was read before it.
        await asking.WaitAsync();
        Assert.NotNull((await asking.RequestAsync("other@example.com")).Error);
        Assert.NotNull(await asking.Changes.ConfirmAsync(asking.Token));
        Assert.Equal((Old, null), await kit.Changes.StatusAsync(alice.Id));
    }

    // The account was read before its password was replaced, so the old one still matches what was read.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChange_IsRefused_WhenThePasswordWasReplacedWhileItWasChecked(bool sendsEmail)
    {
        var name = Guid.NewGuid().ToString();
        var kit = new Kit(name);
        var alice = kit.User();
        await kit.Db.SaveChangesAsync();
        var asking = new Kit(name, sendsEmail);
        await asking.Db.LocalUsers.SingleAsync(x => x.Id == alice.Id);

        Assert.True(await kit.Auth.SetPasswordAsync(alice.Id, "another long password"));

        Assert.NotNull((await asking.RequestAsync(New)).Error);
        Assert.Equal((Old, null), await kit.Changes.StatusAsync(alice.Id));
        Assert.Empty(asking.Email.Changes);
    }

    // Each reads the account, and then something else changes it before it saves.
    [Theory]
    [InlineData("request")]
    [InlineData("spend")]
    [InlineData("change")]
    [InlineData("sign in")]
    public async Task WhatWasReadBefore_IsCheckedAgain(string what)
    {
        const string theirs = "another long password";
        var name = Guid.NewGuid().ToString();
        var kit = new Kit(name);
        var alice = kit.User();
        if (what == "sign in")
        {
            alice.PasswordHash = BCrypt.Net.BCrypt.HashPassword(Password, 4);
        }

        if (what != "request")
        {
            kit.Db.PasswordResetTokens.Add(new PasswordResetToken { LocalUserId = alice.Id, TokenHash = Passwords.HashToken("reset"), ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) });
        }

        await kit.Db.SaveChangesAsync();
        if (what is "request" or "spend")
        {
            await kit.RequestAsync(New);
        }

        var slow = new Kit(name, meanwhile: async () =>
        {
            if (what is "request" or "spend")
            {
                Assert.Null(await kit.Changes.ConfirmAsync(kit.Token));
            }
            else
            {
                Assert.True(await kit.Auth.ResetPasswordAsync("reset", theirs));
            }
        });
        switch (what)
        {
            case "request":
                await slow.Auth.RequestPasswordResetAsync(Old);
                Assert.Empty(kit.Db.PasswordResetTokens);
                return;
            case "spend":
                Assert.False(await slow.Auth.ResetPasswordAsync("reset", "a third long password"));
                break;
            case "change":
                Assert.NotNull(await slow.Auth.ChangePasswordAsync(alice.Id, Password, "a third long password"));
                break;
            case "sign in":
                Assert.False((await slow.Auth.LoginAsync("alice", Password)).Success);
                break;
        }

        var after = await new Kit(name).Db.LocalUsers.SingleAsync();
        Assert.True(Passwords.Verify(what == "spend" ? Password : theirs, after.PasswordHash!));
    }

    // Two first sign-ins of an account from Pixelfed: the password is the same, whichever stores its new hash.
    [Theory]
    [InlineData("sign in")]
    [InlineData("change password")]
    [InlineData("change email")]
    public async Task TheRightPassword_StillWorks_WhenItsHashIsReplacedMeanwhile(string what)
    {
        var name = Guid.NewGuid().ToString();
        var kit = new Kit(name);
        var alice = kit.User();
        alice.PasswordHash = BCrypt.Net.BCrypt.HashPassword(Password, 4);
        await kit.Db.SaveChangesAsync();
        var slow = new Kit(name, meanwhile: async () => Assert.True((await kit.Auth.LoginAsync("alice", Password)).Success));
        if (what == "change email")
        {
            await slow.Db.LocalUsers.SingleAsync();
            Assert.True((await kit.Auth.LoginAsync("alice", Password)).Success);
        }

        Assert.True(what switch
        {
            "sign in" => (await slow.Auth.LoginAsync("alice", Password)).Success,
            "change password" => await slow.Auth.ChangePasswordAsync(alice.Id, Password, "another long password") is null,
            _ => (await slow.RequestAsync(New)).Error is null
        });
    }

    [Theory]
    [InlineData("reset")]
    [InlineData("change")]
    [InlineData("set")]
    public async Task EveryResetLink_StopsWorking_WhenThePasswordChanges(string how)
    {
        var kit = new Kit();
        var alice = kit.User();
        foreach (var token in new[] { "earlier", "later" })
        {
            kit.Db.PasswordResetTokens.Add(new PasswordResetToken { LocalUserId = alice.Id, TokenHash = Passwords.HashToken(token), ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) });
        }

        await kit.Db.SaveChangesAsync();

        Assert.True(how switch
        {
            "reset" => await kit.Auth.ResetPasswordAsync("later", "another long password"),
            "change" => await kit.Auth.ChangePasswordAsync(alice.Id, Password, "another long password") is null,
            _ => await kit.Auth.SetPasswordAsync(alice.Id, "another long password")
        });

        Assert.False(await kit.Auth.ResetPasswordAsync("earlier", "a third long password"));
    }

    [Fact]
    public async Task Links_AreSentOnceInAWhile()
    {
        var kit = new Kit();
        var alice = kit.User();
        await kit.RequestAsync(New);

        await kit.Changes.CancelAsync(alice.Id);
        Assert.NotNull((await kit.RequestAsync("other@example.com")).Error);
        Assert.Single(kit.Email.Changes);

        await kit.WaitAsync();
        Assert.Null((await kit.RequestAsync("other@example.com")).Error);
        Assert.Equal(2, kit.Email.Changes.Count);
    }

    [Fact]
    public async Task ASignUpNobodyConfirmed_DoesntHoldTheAddress()
    {
        var kit = new Kit();
        var alice = kit.User();
        await kit.RequestAsync(New);
        kit.Db.SignUps.Add(new SignUp { Username = "sam", NormalizedUsername = "sam", Email = New });
        await kit.Db.SaveChangesAsync();

        Assert.Null(await kit.Changes.ConfirmAsync(kit.Token));

        Assert.Equal(New, (await kit.Changes.StatusAsync(alice.Id)).Email);
    }

    // Saving a profile can take a while, as it looks up who the bio mentions.
    [Fact]
    public async Task AProfileSavedMeanwhile_DoesntPutTheOldAddressBack()
    {
        var name = Guid.NewGuid().ToString();
        var kit = new Kit(name);
        var alice = kit.User();
        await kit.RequestAsync(New);
        await using var other = Kit.Context(name);
        var users = new PostgresUserRepository(other);
        var saving = (await users.FindByIdAsync(alice.Id))!;

        Assert.Null(await kit.Changes.ConfirmAsync(kit.Token));
        saving.DisplayName = "Alice";
        await users.UpdateAsync(saving);

        kit.Db.ChangeTracker.Clear();
        var saved = await kit.Db.LocalUsers.SingleAsync();
        Assert.Equal((New, null, "Alice"), (saved.Email, saved.PendingEmail, saved.DisplayName));
    }

    [Fact]
    public async Task Api_ChangesConfirmsAndCancels()
    {
        var kit = new Kit();
        var alice = kit.User();
        var api = kit.Api(alice);
        Assert.IsType<BadRequestObjectResult>(await api.Change(new ChangeEmailRequest(New, "wrong password"), CancellationToken.None));
        Assert.IsType<AcceptedResult>(await api.Change(new ChangeEmailRequest(New, Password), CancellationToken.None));
        var status = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await api.Get(CancellationToken.None)).Value);
        Assert.Equal((Old, New), (status.GetProperty("email").GetString(), status.GetProperty("pendingEmail").GetString()));

        Assert.IsType<NoContentResult>(await api.Cancel(CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await api.Confirm(new TokenRequest(kit.Token), CancellationToken.None));

        await kit.WaitAsync();
        await api.Change(new ChangeEmailRequest(New, Password), CancellationToken.None);
        var signedOut = kit.Api(null);
        Assert.IsType<UnauthorizedResult>(await signedOut.Get(CancellationToken.None));
        Assert.IsType<UnauthorizedResult>(await signedOut.Change(new ChangeEmailRequest(New, Password), CancellationToken.None));
        Assert.IsType<UnauthorizedResult>(await signedOut.Cancel(CancellationToken.None));
        Assert.IsType<NoContentResult>(await signedOut.Confirm(new TokenRequest(kit.Token), CancellationToken.None));
        Assert.Equal(New, alice.Email);
    }

    /// <summary>Lets something else happen once an account has been read.</summary>
    public class Interrupted : System.Reflection.DispatchProxy
    {
        private IUserRepository _users = null!;
        private Func<Task>? _meanwhile;

        public static IUserRepository Wrap(IUserRepository users, Func<Task> meanwhile)
        {
            var proxy = Create<IUserRepository, Interrupted>();
            ((Interrupted)(object)proxy)._users = users;
            ((Interrupted)(object)proxy)._meanwhile = meanwhile;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(_users, args);
            return result is Task<LocalUser?> read && targetMethod.Name.StartsWith("Find", StringComparison.Ordinal) ? ThenAsync(read) : result;
        }

        private async Task<LocalUser?> ThenAsync(Task<LocalUser?> read)
        {
            var user = await read;
            if (Interlocked.Exchange(ref _meanwhile, null) is { } meanwhile)
            {
                await meanwhile();
            }

            return user;
        }
    }

    private sealed class Kit
    {
        private readonly string _database;

        public Kit(string? database = null, bool sendsEmail = true, Func<Task>? meanwhile = null)
        {
            _database = database ?? Guid.NewGuid().ToString();
            Db = Context(_database);
            var auth = Microsoft.Extensions.Options.Options.Create(new AuthOptions());
            var urls = new PublicUrls(InteractionKit.Options());
            TwoFactor = new TwoFactor(Db, urls, auth);
            Auth = new AuthService(Db, meanwhile is null ? new PostgresUserRepository(Db) : Interrupted.Wrap(new PostgresUserRepository(Db), meanwhile), auth, Email, NullLogger<AuthService>.Instance);
            Changes = new EmailChanges(Db, TwoFactor, urls, Microsoft.Extensions.Options.Options.Create(new EmailOptions { Enabled = sendsEmail }), Email, NullLogger<EmailChanges>.Instance);
        }

        public AppDbContext Db { get; }
        public TwoFactor TwoFactor { get; }
        public AuthService Auth { get; }
        public EmailChanges Changes { get; }
        public SignUpEmail Email { get; } = new();

        /// <summary>The token in the last link sent.</summary>
        public string Token => Uri.UnescapeDataString(Email.Changes[^1].Link.Split("token=")[1]);

        public static AppDbContext Context(string database) => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(database).Options);

        public LocalUser User()
        {
            var user = new LocalUser { Username = "alice", Email = Old, PasswordHash = Passwords.Hash(Password) };
            Db.LocalUsers.Add(user);
            Db.SaveChanges();
            return user;
        }

        public async Task<EmailChangeResult> RequestAsync(string email, string? password = Password, StepUp? stepUp = null)
            => await Changes.RequestAsync(Request(), (await Db.LocalUsers.SingleAsync(x => x.Username == "alice")).Id, email, password, stepUp);

        /// <summary>As if the last link was sent a while ago.</summary>
        public async Task WaitAsync()
        {
            await using var db = Context(_database);
            (await db.LocalUsers.SingleAsync(x => x.Username == "alice")).EmailChangeExpiresUtc -= EmailChanges.Cooldown + TimeSpan.FromSeconds(1);
            await db.SaveChangesAsync();
            await Db.Entry(await Db.LocalUsers.SingleAsync(x => x.Username == "alice")).ReloadAsync();
        }

        public async Task<IReadOnlyList<string>> EnableTotpAsync(LocalUser user)
        {
            var (secret, _, error) = await TwoFactor.BeginTotpAsync(Request(), user.Id, Password, null);
            Assert.Null(error);
            return (await TwoFactor.ConfirmTotpAsync(user.Id, Totp.Code(Totp.FromBase32(secret!), DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30)))!;
        }

        public ApiEmailController Api(LocalUser? viewer) => new(new Viewers(viewer), Changes) { ControllerContext = InteractionKit.Context() };
    }
}
