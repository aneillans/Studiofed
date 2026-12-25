using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace Studiofed.Web.Tests;

public sealed class RegistrationsTests
{
    private const string Password = "correct-horse-battery";

    // ---- modes ----

    [Fact]
    public async Task Closed_RefusesSignUpsWithoutAnInvite_AndSaysWhetherInvitesWork()
    {
        var invites = new Kit(new RegistrationOptions { Mode = RegistrationMode.Closed });
        var off = new Kit(new RegistrationOptions { Mode = RegistrationMode.Closed, Invites = InvitePolicy.Off });

        var byInvite = await invites.RegisterAsync("alice");
        var closed = await off.RegisterAsync("alice");

        Assert.Equal("Sign-ups here are by invite only.", byInvite.Error);
        Assert.Equal("Registration is closed.", closed.Error);
        Assert.Empty(invites.Db.SignUps);
        Assert.Empty(invites.Accounts);
    }

    [Fact]
    public async Task SignUp_NeedsAgreementToThePolicies_AndRecordsIt()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Open });

        var refused = await kit.Registrations.RegisterAsync(kit.Request, new NewSignUp("alice", "a@example.com", Password, null, null, false));
        var before = DateTimeOffset.UtcNow;
        await kit.RegisterAsync("bob");

        Assert.Equal("Agree to the server rules and policies to sign up.", refused.Error);
        Assert.True(Assert.Single(kit.Accounts).PoliciesAcceptedUtc >= before);
    }

    [Fact]
    public async Task ApprovedSignUp_CarriesTheAgreementTimeOntoTheAccount()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Approval });
        await kit.RegisterAsync("alice");
        var signUp = Assert.Single(kit.Db.SignUps);

        await kit.Registrations.ApproveAsync(kit.Request, signUp.Id);

        Assert.Equal(signUp.PoliciesAcceptedUtc, Assert.Single(kit.Accounts).PoliciesAcceptedUtc);
        Assert.NotNull(signUp.PoliciesAcceptedUtc);
    }

    [Fact]
    public async Task Defaults_AreMastodons()
    {
        var options = new RegistrationOptions();

        Assert.Equal((RegistrationMode.Closed, InvitePolicy.Everyone, true, false, ""), (options.Mode, options.Invites, options.RequireEmailConfirmation, options.RequireReason, options.ClosedMessage));
        Assert.Equal((true, 7), (options.NotifyAdmins, options.UnconfirmedDays));
    }

    [Fact]
    public async Task Open_WithoutEmail_CreatesTheAccountAndSignsIn()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Open });

        var result = await kit.RegisterAsync("alice");

        Assert.Equal(RegisterOutcome.SignedIn, result.Outcome);
        Assert.NotNull(result.AccessToken);
        Assert.Single(kit.Accounts);
        Assert.Empty(kit.Db.SignUps);
    }

    [Fact]
    public async Task Open_WithEmail_WaitsForConfirmation_ThenCreatesTheAccount()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Open }, emailEnabled: true);

        var result = await kit.RegisterAsync("alice");

        Assert.Equal(RegisterOutcome.ConfirmEmail, result.Outcome);
        Assert.Empty(kit.Accounts);
        var link = Assert.Single(kit.Email.Confirmations);
        Assert.StartsWith("https://photos.example/confirm-email?token=", link);

        var confirmed = await kit.Registrations.ConfirmEmailAsync(kit.Request, Kit.TokenOf(link));

        Assert.Equal(RegisterOutcome.SignedIn, confirmed.Outcome);
        Assert.NotNull(confirmed.AccessToken);
        Assert.Equal("alice", kit.Accounts.Single().Username);
        Assert.Empty(kit.Db.SignUps);
        Assert.False((await kit.Registrations.ConfirmEmailAsync(kit.Request, Kit.TokenOf(link))).Success);
    }

    [Fact]
    public async Task Confirmation_IsSkipped_WhenItsTurnedOff()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Open, RequireEmailConfirmation = false }, emailEnabled: true);

        Assert.Equal(RegisterOutcome.SignedIn, (await kit.RegisterAsync("alice")).Outcome);
        Assert.Empty(kit.Email.Confirmations);
    }

    [Fact]
    public async Task Approval_HoldsTheAccount_TellsAdmins_AndExplainsAtSignIn()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Approval });

        var result = await kit.RegisterAsync("alice", reason: "I shoot film");

        Assert.Equal(RegisterOutcome.PendingApproval, result.Outcome);
        Assert.Empty(kit.Accounts);
        Assert.Equal("alice", Assert.Single(kit.Email.ForReview).Username);
        var login = await kit.Auth.LoginAsync("alice", Password);
        Assert.Equal(SignUpCodes.PendingApproval, login.Code);
        Assert.Null((await kit.Auth.LoginAsync("alice", "wrong-password-here")).Code);
        Assert.Equal("I shoot film", (await kit.Registrations.ListAsync()).Single().Reason);
    }

    [Fact]
    public async Task Approving_CreatesTheAccount_AndEmailsTheApplicant()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Approval });
        await kit.RegisterAsync("alice");
        var id = (await kit.Db.SignUps.SingleAsync()).Id;

        Assert.Null(await kit.Registrations.ApproveAsync(kit.Request, id));

        Assert.Equal("alice", kit.Accounts.Single().Username);
        Assert.Empty(kit.Db.SignUps);
        Assert.Equal("a-alice@example.com", Assert.Single(kit.Email.Approved));
        Assert.True((await kit.Auth.LoginAsync("alice", Password)).Success);
    }

    [Fact]
    public async Task ApprovingBeforeConfirmation_WaitsForTheEmail()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Approval }, emailEnabled: true);
        await kit.RegisterAsync("alice");
        Assert.Empty(kit.Email.ForReview);
        Assert.Equal(SignUpCodes.EmailUnconfirmed, (await kit.Auth.LoginAsync("a-alice@example.com", Password)).Code);

        Assert.Null(await kit.Registrations.ApproveAsync(kit.Request, (await kit.Db.SignUps.SingleAsync()).Id));
        Assert.Empty(kit.Accounts);

        var confirmed = await kit.Registrations.ConfirmEmailAsync(kit.Request, Kit.TokenOf(kit.Email.Confirmations.Single()));
        Assert.Equal(RegisterOutcome.SignedIn, confirmed.Outcome);
        Assert.Single(kit.Accounts);
    }

    [Fact]
    public async Task Confirmation_ThenReview_NotifiesAdminsOnlyOnceConfirmed()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Approval }, emailEnabled: true);
        await kit.RegisterAsync("alice");

        var confirmed = await kit.Registrations.ConfirmEmailAsync(kit.Request, Kit.TokenOf(kit.Email.Confirmations.Single()));

        Assert.Equal(RegisterOutcome.PendingApproval, confirmed.Outcome);
        Assert.Single(kit.Email.ForReview);
        Assert.Equal("pending", (await kit.Registrations.ListAsync()).Single().State);
    }

    [Fact]
    public async Task Confirmation_SkipsApproval_WhenRegistrationOpenedSince()
    {
        var options = new RegistrationOptions { Mode = RegistrationMode.Approval };
        var kit = new Kit(options, emailEnabled: true);
        await kit.RegisterAsync("alice");
        options.Mode = RegistrationMode.Open;

        var confirmed = await kit.Registrations.ConfirmEmailAsync(kit.Request, Kit.TokenOf(kit.Email.Confirmations.Single()));

        Assert.Equal(RegisterOutcome.SignedIn, confirmed.Outcome);
    }

    [Fact]
    public async Task RequireReason_AppliesOnlyWhenApprovalIsNeeded()
    {
        var approval = new Kit(new RegistrationOptions { Mode = RegistrationMode.Approval, RequireReason = true });
        var open = new Kit(new RegistrationOptions { Mode = RegistrationMode.Open, RequireReason = true });

        Assert.Equal("Tell us why you'd like to join.", (await approval.RegisterAsync("alice")).Error);
        Assert.True((await approval.RegisterAsync("alice", reason: "Portraits")).Success);
        Assert.True((await open.RegisterAsync("alice")).Success);
        Assert.False((await approval.RegisterAsync("bob", reason: new string('x', SignUpLimits.MaxReasonLength + 1))).Success);
    }

    [Fact]
    public async Task NamesAndAddresses_HeldByAPendingSignUp_AreTaken()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Approval });
        await kit.RegisterAsync("alice");

        Assert.Equal("Username is already taken.", (await kit.RegisterAsync("ALICE", email: "other@example.com")).Error);
        Assert.Equal("Email is already registered.", (await kit.RegisterAsync("bob", email: "A-Alice@Example.com")).Error);
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("two@@example.com")]
    [InlineData("no-dot@example")]
    [InlineData("space @example.com")]
    public async Task Register_RefusesAddressesThatCantBeEmail(string address)
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Open });

        Assert.Equal("Enter a valid email address.", (await kit.RegisterAsync("alice", email: address)).Error);
    }

    // ---- invites ----

    [Fact]
    public async Task AnAdminsInvite_LetsSomeoneInWhileClosed_WithoutApproval()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Closed });
        var invite = await kit.InviteAsync(admin: true);

        var result = await kit.RegisterAsync("alice", invite: invite.Code);

        Assert.Equal(RegisterOutcome.SignedIn, result.Outcome);
        Assert.Equal(1, (await kit.Db.Invites.SingleAsync()).Uses);
    }

    [Fact]
    public async Task AModeratorsInvite_LetsSomeoneInWhileClosed_WithoutApproval()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Closed });
        var invite = await kit.InviteAsync(role: UserRole.Moderator);

        var result = await kit.RegisterAsync("alice", invite: invite.Code);

        Assert.Equal(RegisterOutcome.SignedIn, result.Outcome);
        Assert.Equal(UserRole.User, (await kit.Db.LocalUsers.SingleAsync(x => x.Username == "alice")).Role);
    }

    [Fact]
    public async Task SomeoneElsesInvite_StillNeedsApproval_UnlessRegistrationIsOpen()
    {
        var closed = new Kit(new RegistrationOptions { Mode = RegistrationMode.Closed });
        var open = new Kit(new RegistrationOptions { Mode = RegistrationMode.Open });

        var held = await closed.RegisterAsync("alice", invite: (await closed.InviteAsync()).Code);
        var straight = await open.RegisterAsync("alice", invite: (await open.InviteAsync()).Code);

        Assert.Equal(RegisterOutcome.PendingApproval, held.Outcome);
        Assert.Equal("owner", (await closed.Registrations.ListAsync()).Single().InvitedBy);
        Assert.Equal(RegisterOutcome.SignedIn, straight.Outcome);
    }

    [Fact]
    public async Task UsedUp_Expired_UnknownAndDisallowedInvites_AreRefused()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Closed });
        var once = await kit.InviteAsync(admin: true, maxUses: 1);
        await kit.RegisterAsync("alice", invite: once.Code);
        var expired = await kit.InviteAsync(admin: true, expiresInMinutes: 30);
        (await kit.Db.Invites.SingleAsync(x => x.Id == expired.Id)).ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        await kit.Db.SaveChangesAsync();

        Assert.Equal("This invite link is invalid or has expired.", (await kit.RegisterAsync("bob", invite: once.Code)).Error);
        Assert.False((await kit.RegisterAsync("bob", invite: expired.Code)).Success);
        Assert.False((await kit.RegisterAsync("bob", invite: "nope1234")).Success);
        Assert.Null(await kit.Registrations.CheckInviteAsync(once.Code));
    }

    [Fact]
    public async Task InvitesFromNonAdmins_StopWorking_WhenOnlyAdminsMayInvite()
    {
        var options = new RegistrationOptions { Mode = RegistrationMode.Closed };
        var kit = new Kit(options);
        var invite = await kit.InviteAsync();
        options.Invites = InvitePolicy.Admins;

        Assert.False((await kit.RegisterAsync("alice", invite: invite.Code)).Success);
        var admins = await kit.InviteAsync(admin: true);
        options.Invites = InvitePolicy.Off;
        Assert.False((await kit.RegisterAsync("alice", invite: admins.Code)).Success);
    }

    [Fact]
    public async Task AutoFollowInvites_MakeTheNewAccountFollowTheirInviter()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Open });
        var invite = await kit.InviteAsync(autoFollow: true);

        await kit.RegisterAsync("alice", invite: invite.Code);

        var follow = await kit.Db.FollowRequests.SingleAsync();
        var alice = await kit.Db.LocalUsers.SingleAsync(x => x.Username == "alice");
        Assert.Equal((kit.Owner.Id, alice.Id, true), (follow.LocalUserId, follow.FollowerUserId, follow.Approved));
        Assert.Equal("https://photos.example/users/alice", follow.RemoteActorId);
    }

    [Fact]
    public async Task CheckInvite_SaysWhoItsFrom()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Closed });
        var invite = await kit.InviteAsync(autoFollow: true);

        var info = await kit.Registrations.CheckInviteAsync(invite.Code);

        Assert.Equal(("owner", true, true), (info!.InvitedBy, info.AutoFollow, info.NeedsApproval));
    }

    [Fact]
    public async Task Invites_OfferMastodonsChoices_AndFollowThePolicy()
    {
        var kit = new Kit(new RegistrationOptions { Invites = InvitePolicy.Admins });
        var user = new AuthUser(kit.Owner.Id, "owner", null, UserRole.User, null);
        var admin = new AuthUser(kit.Owner.Id, "owner", null, UserRole.Admin, null);

        Assert.Equal("You can't make invites here.", (await kit.Invites.CreateAsync(kit.Request, user, new NewInvite(null, null, false, null))).Error);
        Assert.NotNull((await kit.Invites.CreateAsync(kit.Request, admin, new NewInvite(5, 1440, false, "for the club"))).Invite);
        Assert.NotNull((await kit.Invites.CreateAsync(kit.Request, admin, new NewInvite(7, null, false, null))).Error);
        Assert.NotNull((await kit.Invites.CreateAsync(kit.Request, admin, new NewInvite(null, 45, false, null))).Error);
        Assert.NotNull((await kit.Invites.CreateAsync(kit.Request, admin, new NewInvite(null, null, false, new string('x', 421)))).Error);
    }

    [Fact]
    public async Task InviteCodes_AvoidLookalikeCharacters_AndLinkToTheSignUpPage()
    {
        var kit = new Kit(new RegistrationOptions());
        for (var i = 0; i < 20; i++)
        {
            var invite = await kit.InviteAsync();
            Assert.Equal(8, invite.Code.Length);
            Assert.DoesNotContain(invite.Code, c => "01IlO".Contains(c));
            Assert.Equal($"https://photos.example/invite/{invite.Code}", invite.Url);
        }
    }

    [Fact]
    public async Task ExpiringAnInvite_StopsIt_AndOnlyItsMakerCanDoIt()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Closed });
        var invite = await kit.InviteAsync(admin: true);

        Assert.False(await kit.Invites.ExpireAsync(Guid.NewGuid(), invite.Id));
        Assert.True(await kit.Invites.ExpireAsync(kit.Owner.Id, invite.Id));

        Assert.False((await kit.Invites.ListAsync(kit.Request, kit.Owner.Id)).Single().Usable);
        Assert.False((await kit.RegisterAsync("alice", invite: invite.Code)).Success);
    }

    // ---- review ----

    [Fact]
    public async Task Rejecting_DeletesTheApplication_AndEmailsOnlyWhenAsked()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Approval });
        await kit.RegisterAsync("alice");
        await kit.RegisterAsync("bob");
        var ids = await kit.Db.SignUps.OrderBy(x => x.Username).Select(x => x.Id).ToListAsync();

        Assert.True(await kit.Registrations.RejectAsync(ids[0], "Not a photography account", notify: true));
        Assert.True(await kit.Registrations.RejectAsync(ids[1], null, notify: false));

        Assert.Empty(kit.Db.SignUps);
        Assert.Empty(kit.Accounts);
        Assert.Equal(("a-alice@example.com", "Not a photography account"), Assert.Single(kit.Email.Rejected));
        Assert.False(await kit.Registrations.RejectAsync(ids[0], null, false));
    }

    [Fact]
    public async Task AskingForMoreInfo_EmailsTheApplicant_WhoCanAnswerFromTheLink()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Approval }, emailEnabled: true);
        await kit.RegisterAsync("alice");
        await kit.Registrations.ConfirmEmailAsync(kit.Request, Kit.TokenOf(kit.Email.Confirmations.Single()));
        var id = (await kit.Db.SignUps.SingleAsync()).Id;

        Assert.Null(await kit.Registrations.RequestInfoAsync(kit.Request, id, "admin", "Where do you post now?"));

        var (question, link) = Assert.Single(kit.Email.Questions);
        Assert.Equal("Where do you post now?", question);
        Assert.StartsWith("https://photos.example/join/reply?token=", link);
        Assert.Equal(SignUpCodes.AwaitingInfo, (await kit.Auth.LoginAsync("alice", Password)).Code);
        var thread = await kit.Registrations.ThreadAsync(Kit.TokenOf(link));
        Assert.Equal(("awaiting-info", "Where do you post now?", "admin"), (thread!.State, thread.Messages.Single().Text, thread.Messages.Single().Author));

        Assert.Null(await kit.Registrations.ReplyAsync(kit.Request, Kit.TokenOf(link), "Flickr, mostly"));

        var summary = (await kit.Registrations.ListAsync()).Single();
        Assert.Equal("pending", summary.State);
        Assert.Equal(["Where do you post now?", "Flickr, mostly"], summary.Messages.Select(m => m.Text));
        Assert.True(kit.Email.ForReviewAnswered);
        Assert.NotNull(await kit.Registrations.ReplyAsync(kit.Request, "wrong", "hello"));
        Assert.NotNull(await kit.Registrations.ReplyAsync(kit.Request, Kit.TokenOf(link), " "));
    }

    [Fact]
    public async Task AskingForMoreInfo_NeedsEmail_AndAConfirmedAddress()
    {
        var noEmail = new Kit(new RegistrationOptions { Mode = RegistrationMode.Approval });
        await noEmail.RegisterAsync("alice");
        var unconfirmed = new Kit(new RegistrationOptions { Mode = RegistrationMode.Approval }, emailEnabled: true);
        await unconfirmed.RegisterAsync("alice");

        Assert.NotNull(await noEmail.Registrations.RequestInfoAsync(noEmail.Request, (await noEmail.Db.SignUps.SingleAsync()).Id, "admin", "Why?"));
        Assert.Equal("Their email address isn't confirmed yet.", await unconfirmed.Registrations.RequestInfoAsync(unconfirmed.Request, (await unconfirmed.Db.SignUps.SingleAsync()).Id, "admin", "Why?"));
    }

    [Fact]
    public async Task AdminEmails_CanBeTurnedOff()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Approval, NotifyAdmins = false });

        await kit.RegisterAsync("alice");

        Assert.Empty(kit.Email.ForReview);
    }

    // ---- confirmation upkeep ----

    [Fact]
    public async Task ANewerLink_ReplacesTheEmailStillWaitingWithTheOldOne()
    {
        var db = TestInbox.NewDb();
        var options = Microsoft.Extensions.Options.Options.Create(new EmailOptions { Enabled = true });
        var outgoing = new OutgoingEmails(db, null!, options, Microsoft.Extensions.Logging.Abstractions.NullLogger<OutgoingEmails>.Instance);
        foreach (var topic in new[] { "sign-up:alice", "sign-up:bob", "email-change:alice", "sign-up:alice" })
        {
            await outgoing.AddLatestAsync(topic, "someone@example.com", "Confirm", $"{db.OutgoingEmails.Count()}");
            await db.SaveChangesAsync();
        }

        Assert.Equal([("email-change:alice", "2"), ("sign-up:alice", "3"), ("sign-up:bob", "1")], db.OutgoingEmails.AsEnumerable().OrderBy(x => x.Topic).Select(x => (x.Topic!, x.Body)));
    }

    [Fact]
    public async Task Resend_ReplacesTheLink_UpToTheLimit()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Open, ConfirmationEmailLimit = 2 }, emailEnabled: true);
        await kit.RegisterAsync("alice");
        var first = kit.Email.Confirmations.Single();

        await kit.Registrations.ResendConfirmationAsync(kit.Request, "A-ALICE@example.com");
        await kit.Registrations.ResendConfirmationAsync(kit.Request, "a-alice@example.com");
        await kit.Registrations.ResendConfirmationAsync(kit.Request, "nobody@example.com");

        Assert.Equal(2, kit.Email.Confirmations.Count);
        Assert.False((await kit.Registrations.ConfirmEmailAsync(kit.Request, Kit.TokenOf(first))).Success);
        Assert.True((await kit.Registrations.ConfirmEmailAsync(kit.Request, Kit.TokenOf(kit.Email.Confirmations[1]))).Success);
    }

    [Fact]
    public async Task UnconfirmedSignUps_AreDeletedAfterTheirTime()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Approval, UnconfirmedDays = 7 }, emailEnabled: true);
        await kit.RegisterAsync("old");
        await kit.RegisterAsync("new");
        (await kit.Db.SignUps.SingleAsync(x => x.Username == "old")).CreatedUtc = DateTimeOffset.UtcNow.AddDays(-8);
        kit.Db.SignUps.Add(new SignUp { Username = "confirmed", NormalizedUsername = "confirmed", Email = "c@example.com", PasswordHash = "x", EmailConfirmedUtc = DateTimeOffset.UtcNow, CreatedUtc = DateTimeOffset.UtcNow.AddDays(-30) });
        await kit.Db.SaveChangesAsync();

        Assert.Equal(1, await kit.Registrations.RemoveUnconfirmedAsync());

        Assert.Equal(["confirmed", "new"], await kit.Db.SignUps.OrderBy(x => x.Username).Select(x => x.Username).ToListAsync());
    }

    [Fact]
    public async Task NodeInfo_ReportsRegistrationOpenUnlessClosed()
    {
        static async Task<bool> OpenFor(RegistrationMode mode)
        {
            var controller = new InstanceController(new Stats(), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), new PublicUrls(MsOptions.Create(new FederationOptions())), MsOptions.Create(new RegistrationOptions { Mode = mode }))
            {
                ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            var ok = (Microsoft.AspNetCore.Mvc.OkObjectResult)await controller.NodeInfo(CancellationToken.None);
            return (bool)ok.Value!.GetType().GetProperty("openRegistrations")!.GetValue(ok.Value)!;
        }

        Assert.True(await OpenFor(RegistrationMode.Open));
        Assert.True(await OpenFor(RegistrationMode.Approval));
        Assert.False(await OpenFor(RegistrationMode.Closed));
    }

    private sealed class Stats : IInstanceStatsRepository
    {
        public Task<(int userCount, int postCount, int localCommentCount)> GetStatsAsync(CancellationToken cancellationToken = default) => Task.FromResult((1, 0, 0));
    }

    private sealed class Kit
    {
        public Kit(RegistrationOptions options, bool emailEnabled = false)
        {
            Db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            Owner = new LocalUser { Username = "owner", DisplayName = "Owner", Email = "owner@example.com" };
            Db.LocalUsers.Add(Owner);
            Db.SaveChanges();
            var users = new PostgresUserRepository(Db);
            var auth = MsOptions.Create(new AuthOptions());
            var urls = new PublicUrls(MsOptions.Create(new FederationOptions { PublicBaseUrl = "https://photos.example" }));
            var regOptions = new StaticOptions<RegistrationOptions>(options);
            Registrations = new Registrations(Db, users, auth, regOptions, MsOptions.Create(new EmailOptions { Enabled = emailEnabled }), Email, urls, NullLogger<Registrations>.Instance);
            Invites = new Invites(Db, regOptions, urls);
            Auth = new AuthService(Db, users, auth, Email, NullLogger<AuthService>.Instance);
            Request = new DefaultHttpContext().Request;
        }

        public AppDbContext Db { get; }
        public LocalUser Owner { get; }

        /// <summary>Accounts other than the owner the kit starts with.</summary>
        public List<LocalUser> Accounts => Db.LocalUsers.Where(x => x.Id != Owner.Id).ToList();
        public SignUpEmail Email { get; } = new();
        public Registrations Registrations { get; }
        public Invites Invites { get; }
        public AuthService Auth { get; }
        public HttpRequest Request { get; }

        public Task<RegisterResult> RegisterAsync(string username, string? email = null, string? invite = null, string? reason = null)
            => Registrations.RegisterAsync(Request, new NewSignUp(username, email ?? $"a-{username}@example.com", Password, invite, reason, true));

        public async Task<InviteView> InviteAsync(bool admin = false, int? maxUses = null, int? expiresInMinutes = null, bool autoFollow = false, UserRole? role = null)
        {
            Owner.Role = role ?? (admin ? UserRole.Admin : UserRole.User);
            await Db.SaveChangesAsync();
            var (invite, error) = await Invites.CreateAsync(Request, new AuthUser(Owner.Id, Owner.Username, Owner.Email, Owner.Role, null), new NewInvite(maxUses, expiresInMinutes, autoFollow, null));
            return invite ?? throw new InvalidOperationException(error);
        }

        public static string TokenOf(string link) => Uri.UnescapeDataString(link[(link.IndexOf("token=", StringComparison.Ordinal) + 6)..]);
    }

    // Options whose value the test can change after the services are built.
    private sealed class StaticOptions<T>(T value) : Microsoft.Extensions.Options.IOptions<T> where T : class
    {
        public T Value => value;
    }
}

/// <summary>Records the sign-up emails sent.</summary>
internal sealed class SignUpEmail : IEmailNotificationService
{
    public List<string> Confirmations { get; } = [];
    public List<SignUp> ForReview { get; } = [];
    public bool ForReviewAnswered { get; private set; }
    public List<string> Approved { get; } = [];
    public List<(string Email, string? Message)> Rejected { get; } = [];
    public List<(string Message, string Link)> Questions { get; } = [];

    public Task QueuePasswordResetAsync(LocalUser user, string resetToken, DateTimeOffset expiresUtc, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task QueueRemoteModerationReportAsync(string remoteActorId, IReadOnlyList<ReportNotice> reports, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task QueueEmailConfirmationAsync(string email, string username, string confirmLink, CancellationToken cancellationToken = default)
    {
        Confirmations.Add(confirmLink);
        return Task.CompletedTask;
    }

    /// <summary>Links sent to new addresses, and the old addresses told.</summary>
    public List<(string Email, string Link)> Changes { get; } = [];
    public List<(string Email, string NewEmail)> ChangeNotices { get; } = [];

    public Task QueueEmailChangeAsync(string newEmail, string username, string confirmLink, CancellationToken cancellationToken = default)
    {
        Changes.Add((newEmail, confirmLink));
        return Task.CompletedTask;
    }

    public Task QueueEmailChangeNoticeAsync(string currentEmail, string username, string newEmail, CancellationToken cancellationToken = default)
    {
        ChangeNotices.Add((currentEmail, newEmail));
        return Task.CompletedTask;
    }

    public Task QueueSignUpForReviewAsync(SignUp signUp, bool answered, string reviewLink, CancellationToken cancellationToken = default)
    {
        ForReview.Add(signUp);
        ForReviewAnswered |= answered;
        return Task.CompletedTask;
    }

    public Task QueueSignUpApprovedAsync(string email, string username, string signInLink, CancellationToken cancellationToken = default)
    {
        Approved.Add(email);
        return Task.CompletedTask;
    }

    public Task QueueSignUpRejectedAsync(string email, string username, string? message, CancellationToken cancellationToken = default)
    {
        Rejected.Add((email, message));
        return Task.CompletedTask;
    }

    public Task QueueSignUpQuestionAsync(string email, string username, string message, string replyLink, CancellationToken cancellationToken = default)
    {
        Questions.Add((message, replyLink));
        return Task.CompletedTask;
    }

    public List<(string Email, string Title)> PolicyNotices { get; } = [];

    public Task QueuePolicyChangeAsync(string email, string username, string title, DateOnly? effectiveDate, string? changelog, string pageLink, CancellationToken cancellationToken = default)
    {
        PolicyNotices.Add((email, title));
        return Task.CompletedTask;
    }
}
