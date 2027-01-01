using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

public sealed class AccountsTests
{
    private const string Base = "https://studiofed.example";

    [Fact]
    public async Task Suspend_HidesTheAccountAndWhatItPosted_UntilLifted()
    {
        var h = new Harness();
        var (alice, post) = h.UserWithPost("alice");
        var bob = h.User("bob");
        h.Db.Comments.Add(new Comment { PostId = post.Id, LocalUserId = bob.Id, Content = "Nice", Uri = $"{Base}/c/1" });
        h.Db.LikeActivities.Add(new LikeActivity { PostId = post.Id, LocalUserId = bob.Id, ActivityId = "like-1" });
        h.Db.UserSessions.Add(new UserSession { LocalUserId = alice.Id, TokenHash = "t", ExpiresUtc = DateTimeOffset.UtcNow.AddDays(1) });
        await h.Db.SaveChangesAsync();

        Assert.Null(await h.Accounts.SuspendAsync(h.Request, bob.Id, alice.Id));
        Assert.Null(await h.Accounts.SuspendAsync(h.Request, alice.Id, bob.Id));
        h.Db.ChangeTracker.Clear();

        Assert.Empty(await h.Db.LocalUsers.ToListAsync());
        Assert.Empty(await h.Db.ImagePosts.ToListAsync());
        Assert.Empty(await h.Db.Comments.ToListAsync());
        Assert.Empty(await h.Db.LikeActivities.ToListAsync());
        Assert.NotNull((await h.Db.UserSessions.IgnoreQueryFilters().SingleAsync()).RevokedUtc);
        Assert.Equal(2, await h.Db.FederatedActivities.CountAsync(x => x.Type == "ProfileUpdateFanout"));

        Assert.Null(await h.Accounts.UnsuspendAsync(h.Request, alice.Id));
        h.Db.ChangeTracker.Clear();
        Assert.Single(await h.Db.ImagePosts.ToListAsync());
        Assert.Equal("alice", (await h.Db.LocalUsers.SingleAsync()).Username);
    }

    [Fact]
    public async Task Admins_CantSuspendOrDeleteThemselves()
    {
        var h = new Harness();
        var admin = h.User("admin", isAdmin: true);

        Assert.NotNull(await h.Accounts.SuspendAsync(h.Request, admin.Id, admin.Id));
        Assert.NotNull(await h.Accounts.DeleteAsync(h.Request, admin.Id, admin.Id));
        Assert.Equal("Account not found.", await h.Accounts.DeleteAsync(h.Request, Guid.NewGuid(), admin.Id));
        Assert.True((await h.Db.LocalUsers.SingleAsync()).IsActive);
    }

    [Theory]
    [InlineData(RemoteFollowState.Pending)]
    [InlineData(RemoteFollowState.Accepted)]
    public async Task Unsuspending_AsksAgain_OfThoseWhoGotANewId(RemoteFollowState state)
    {
        var h = new Harness();
        var alice = h.User("alice");
        alice.SuspendedUtc = DateTimeOffset.UtcNow;
        RemoteActor Remote(string name) => new() { Uri = $"https://remote.example/users/{name}", Inbox = $"https://remote.example/users/{name}/inbox" };
        var (carol, dan) = (Remote("carol"), Remote("dan"));
        carol.IdChangedUtc = DateTimeOffset.UtcNow;
        FederatedActivity Sent(string id, string to) => new() { ActivityId = id, Username = "alice", Type = "Follow", PayloadJson = $$"""{"object":"{{to}}"}""", Direction = ActivityDirection.Outbound, DeliveryStatus = "delivered" };
        h.Db.AddRange(carol, dan, Sent("one", "https://remote.example/@carol"), Sent("two", dan.Uri),
            new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = carol.Id, FollowActivityId = "one", State = state },
            new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = dan.Id, FollowActivityId = "two", State = state });
        await h.Db.SaveChangesAsync();

        Assert.Null(await h.Accounts.UnsuspendAsync(h.Request, alice.Id));

        var asked = Assert.Single(h.Db.FederatedActivities, x => x.Type == "Follow" && x.DeliveryStatus == "pending");
        Assert.Equal(carol.Inbox, asked.DestinationInbox);
        Assert.Contains(carol.Uri, asked.PayloadJson);
    }

    [Fact]
    public async Task Moderators_CanSuspendAndUnsuspendUsers()
    {
        var h = new Harness();
        var mod = h.User("mod", role: UserRole.Moderator);
        var alice = h.User("alice");

        Assert.Null(await h.Accounts.SuspendAsync(h.Request, alice.Id, mod.Id));
        Assert.NotNull((await h.Db.LocalUsers.IgnoreQueryFilters().SingleAsync(x => x.Id == alice.Id)).SuspendedUtc);
        Assert.Null(await h.Accounts.UnsuspendAsync(h.Request, alice.Id, mod.Id));
        Assert.Null((await h.Db.LocalUsers.IgnoreQueryFilters().SingleAsync(x => x.Id == alice.Id)).SuspendedUtc);
    }

    [Theory]
    [InlineData(UserRole.Moderator)]
    [InlineData(UserRole.Admin)]
    public async Task Moderators_CantSuspendOrUnsuspendStaff(UserRole targetRole)
    {
        var h = new Harness();
        var mod = h.User("mod", role: UserRole.Moderator);
        var target = h.User("staff", role: targetRole);

        Assert.Equal("Only an admin can do that to a moderator or admin.", await h.Accounts.SuspendAsync(h.Request, target.Id, mod.Id));
        Assert.True((await h.Db.LocalUsers.SingleAsync(x => x.Id == target.Id)).IsActive);

        target.SuspendedUtc = DateTimeOffset.UtcNow;
        await h.Db.SaveChangesAsync();
        Assert.Equal("Only an admin can do that to a moderator or admin.", await h.Accounts.UnsuspendAsync(h.Request, target.Id, mod.Id));
        Assert.NotNull((await h.Db.LocalUsers.IgnoreQueryFilters().SingleAsync(x => x.Id == target.Id)).SuspendedUtc);
    }

    [Fact]
    public async Task AdminsAndTheOpsToken_CanSuspendStaff()
    {
        var h = new Harness();
        var admin = h.User("admin", isAdmin: true);
        var mod = h.User("mod", role: UserRole.Moderator);
        var other = h.User("other", isAdmin: true);

        Assert.Null(await h.Accounts.SuspendAsync(h.Request, mod.Id, admin.Id));
        Assert.Null(await h.Accounts.SuspendAsync(h.Request, other.Id, null));
        Assert.Equal(1, await h.Db.LocalUsers.CountAsync());
    }

    [Fact]
    public async Task SetRole_PromotesAndDemotes()
    {
        var h = new Harness();
        var admin = h.User("admin", isAdmin: true);
        var alice = h.User("alice");

        Assert.Null(await h.Accounts.SetRoleAsync(alice.Id, UserRole.Moderator, admin.Id));
        Assert.Equal(UserRole.Moderator, (await h.Db.LocalUsers.SingleAsync(x => x.Id == alice.Id)).Role);
        Assert.Null(await h.Accounts.SetRoleAsync(alice.Id, UserRole.Admin, admin.Id));
        Assert.Equal(UserRole.Admin, (await h.Db.LocalUsers.SingleAsync(x => x.Id == alice.Id)).Role);
        Assert.Null(await h.Accounts.SetRoleAsync(alice.Id, UserRole.User, admin.Id));
        Assert.Equal(UserRole.User, (await h.Db.LocalUsers.SingleAsync(x => x.Id == alice.Id)).Role);
    }

    [Fact]
    public async Task SetRole_RefusesYourOwnAccount_TheLastAdmin_UnknownRolesAndMissingAccounts()
    {
        var h = new Harness();
        var admin = h.User("admin", isAdmin: true);
        var alice = h.User("alice");

        Assert.Equal("You can't do that to your own account.", await h.Accounts.SetRoleAsync(admin.Id, UserRole.User, admin.Id));
        Assert.StartsWith("This is the only admin", await h.Accounts.SetRoleAsync(admin.Id, UserRole.Moderator, null));
        Assert.Equal("Unknown role.", await h.Accounts.SetRoleAsync(alice.Id, (UserRole)7, admin.Id));
        Assert.Equal("Account not found.", await h.Accounts.SetRoleAsync(Guid.NewGuid(), UserRole.Moderator, admin.Id));
        Assert.Equal(UserRole.Admin, (await h.Db.LocalUsers.SingleAsync(x => x.Id == admin.Id)).Role);
        Assert.Equal(UserRole.User, (await h.Db.LocalUsers.SingleAsync(x => x.Id == alice.Id)).Role);

        h.User("other", isAdmin: true);
        Assert.Null(await h.Accounts.SetRoleAsync(admin.Id, UserRole.User, null));
    }

    [Theory]
    [InlineData(UserRole.Moderator, 204, 401, 401)]
    [InlineData(UserRole.Admin, 204, 204, 204)]
    [InlineData(UserRole.User, 401, 401, 401)]
    public async Task TheAccountsApi_LetsModeratorsSuspend_ButOnlyAdminsChangeRolesOrDelete(UserRole actingRole, int suspend, int role, int delete)
    {
        var h = new Harness();
        var acting = h.User("acting", role: actingRole);
        var alice = h.User("alice");
        var bob = h.User("bob");
        var controller = AccountsApi(h, acting);

        Assert.Equal(suspend, Status(await controller.Suspend(alice.Id, default)));
        Assert.Equal(role, Status(await controller.SetRole(bob.Id, new Studiofed.Web.Controllers.SetRoleRequest(UserRole.Moderator), default)));
        Assert.Equal(delete, Status(await controller.Delete(bob.Id, default)));
    }

    [Fact]
    public async Task TheAccountsApi_ReportsWhyARoleChangeWasRefused()
    {
        var h = new Harness();
        var admin = h.User("admin", isAdmin: true);
        var controller = AccountsApi(h, admin);

        Assert.Equal(400, Status(await controller.SetRole(admin.Id, new Studiofed.Web.Controllers.SetRoleRequest(UserRole.User), default)));
        Assert.Equal(404, Status(await controller.SetRole(Guid.NewGuid(), new Studiofed.Web.Controllers.SetRoleRequest(UserRole.User), default)));
    }

    [Fact]
    public async Task StaffEmails_GoToAdminsAndModerators_NotUsers()
    {
        var h = new Harness();
        h.User("admin", isAdmin: true);
        h.User("mod", role: UserRole.Moderator);
        h.User("alice");
        var resolver = new AdminRecipientResolver(h.Db, Microsoft.Extensions.Options.Options.Create(new EmailOptions { AdminRecipients = ["ops@example.com"] }));

        var recipients = await resolver.GetAdminRecipientsAsync();

        Assert.Equal(["admin@example.com", "mod@example.com", "ops@example.com"], recipients.Order());
    }

    [Fact]
    public async Task TheAdminListsApi_GivesRolesAndTheNextPage_AndKeepsEmailSearchForAdmins()
    {
        var h = new Harness();
        var admin = h.User("admin", isAdmin: true);
        var mod = h.User("mod", role: UserRole.Moderator);
        async Task<System.Text.Json.JsonElement> List(LocalUser acting, string? search = null, string? cursor = null, int limit = 1)
            => System.Text.Json.JsonSerializer.SerializeToElement(Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await AccountsApi(h, acting).List(search, cursor: cursor, limit: limit)).Value);

        var first = await List(admin);
        var last = await List(admin, cursor: first.GetProperty("next").GetString());

        var row = Assert.Single(first.GetProperty("items").EnumerateArray());
        Assert.Equal(("admin", "Admin", true), (row.GetProperty("Username").GetString(), row.GetProperty("Role").GetString(), row.GetProperty("IsAdmin").GetBoolean()));
        row = Assert.Single(last.GetProperty("items").EnumerateArray());
        Assert.Equal(("mod", "Moderator", false), (row.GetProperty("Username").GetString(), row.GetProperty("Role").GetString(), row.GetProperty("IsAdmin").GetBoolean()));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, last.GetProperty("next").ValueKind);

        Assert.Equal(1, (await List(admin, "mod@example")).GetProperty("items").GetArrayLength());
        Assert.Equal(0, (await List(mod, "mod@example")).GetProperty("items").GetArrayLength());
        Assert.Equal(400, Status(await AccountsApi(h, admin).List(state: "sleeping")));
        Assert.Equal(400, Status(await AccountsApi(h, admin).List(role: "Owner")));
        Assert.Equal(401, Status(await AccountsApi(h, h.User("alice")).List()));
    }

    private static Studiofed.Web.Controllers.AccountsController AccountsApi(Harness h, LocalUser acting)
    {
        var auth = new SignedIn(new AuthUser(acting.Id, acting.Username, acting.Email, acting.Role, null, TwoFactorEnabled: true));
        var controller = new Studiofed.Web.Controllers.AccountsController(
            h.Accounts,
            auth,
            new OpsAuthService(Microsoft.Extensions.Options.Options.Create(new OpsOptions()), auth));
        controller.ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new DefaultHttpContext() };
        controller.Request.Headers.Authorization = "Bearer token";
        controller.Request.Scheme = "https";
        controller.Request.Host = new HostString("studiofed.example");
        return controller;
    }

    private static int? Status(Microsoft.AspNetCore.Mvc.IActionResult result)
        => (result as Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)?.StatusCode;

    private sealed class SignedIn(AuthUser user) : IAuthService
    {
        public Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default) => Task.FromResult<AuthUser?>(user);
        public Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task DeletingYourOwnAccount_CountsWrongPasswords()
    {
        var h = new Harness();
        var alice = new LocalUser { Username = "alice", PasswordHash = Passwords.Hash("correct horse") };
        h.Db.LocalUsers.Add(alice);
        await h.Db.SaveChangesAsync();
        for (var i = 0; i < PasswordChecks.MaxFailures; i++)
        {
            Assert.Equal("Current password is incorrect.", await h.Accounts.DeleteOwnAsync(h.Request, alice.Id, "alice", "wrong"));
        }

        Assert.Equal(PasswordChecks.TooMany, await h.Accounts.DeleteOwnAsync(h.Request, alice.Id, "alice", "correct horse"));
        Assert.Null(alice.DeletedUtc);
    }

    [Fact]
    public async Task DeleteOwn_NeedsTheUsernameAndPassword_AndAnotherAdmin()
    {
        var h = new Harness();
        var admin = h.User("admin", isAdmin: true, password: "correct horse");

        Assert.Equal("Type your username to confirm.", await h.Accounts.DeleteOwnAsync(h.Request, admin.Id, "someone", "correct horse"));
        Assert.Equal("Current password is incorrect.", await h.Accounts.DeleteOwnAsync(h.Request, admin.Id, "admin", "wrong"));
        Assert.StartsWith("You're the only admin", await h.Accounts.DeleteOwnAsync(h.Request, admin.Id, "@admin", "correct horse"));

        h.User("other", isAdmin: true);
        Assert.Null(await h.Accounts.DeleteOwnAsync(h.Request, admin.Id, "@admin@studiofed.example", "correct horse"));
        var gone = await h.Db.LocalUsers.IgnoreQueryFilters().SingleAsync(x => x.Id == admin.Id);
        Assert.NotNull(gone.DeletedUtc);
        Assert.Null(gone.PasswordHash);
        Assert.Null(gone.Email);
        Assert.NotNull(gone.PrivateKeyPem);
    }

    [Fact]
    public async Task Delete_SendsTheActorsDelete_ToFollowersFollowedAndRelays_OncePerInbox()
    {
        var h = new Harness(relayInboxes: ["https://relay.example/inbox"]);
        var alice = h.User("alice");
        h.Db.FollowRequests.AddRange(
            new FollowRequest { LocalUserId = alice.Id, RemoteActorId = "https://a.example/users/x", RemoteInbox = "https://a.example/inbox", Approved = true },
            new FollowRequest { LocalUserId = alice.Id, RemoteActorId = "https://a.example/users/y", RemoteInbox = "https://a.example/inbox", Approved = true },
            new FollowRequest { LocalUserId = alice.Id, RemoteActorId = "https://b.example/users/z", RemoteInbox = "https://b.example/inbox", Approved = false });
        var carol = new RemoteActor { Uri = "https://c.example/users/carol", Username = "carol", Domain = "c.example", Inbox = "https://c.example/users/carol/inbox", SharedInbox = "https://c.example/inbox" };
        h.Db.RemoteActors.Add(carol);
        h.Db.RemoteFollows.Add(new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = carol.Id, FollowActivityId = "f", State = RemoteFollowState.Accepted });
        await h.Db.SaveChangesAsync();

        Assert.Null(await h.Accounts.DeleteAsync(h.Request, alice.Id, null));

        var deliveries = await h.Db.FederatedActivities.Where(x => x.Type == "Delete").ToListAsync();
        Assert.Equal(
            ["https://a.example/inbox", "https://c.example/inbox", "https://relay.example/inbox"],
            deliveries.Select(x => x.DestinationInbox).Order());
        using var payload = JsonDocument.Parse(deliveries[0].PayloadJson);
        Assert.Equal($"{Base}/users/alice", payload.RootElement.GetProperty("object").GetString());
        Assert.Equal($"{Base}/users/alice", payload.RootElement.GetProperty("actor").GetString());
        Assert.Equal("alice", deliveries[0].Username);
    }

    [Fact]
    public async Task Purge_RemovesPostsImagesAndInteractions_ButKeepsTheTombstoneAndItsDelete()
    {
        var h = new Harness();
        var (alice, post) = h.UserWithPost("alice");
        var (bob, bobsPost) = h.UserWithPost("bob");
        var key = post.Media.Single().ObjectKey;
        h.Storage.Objects[key] = ([1], "image/jpeg");
        h.Storage.Objects[$"{key}.w640.webp"] = ([1], "image/webp");
        h.Storage.Objects["avatars/alice.png"] = ([1], "image/png");
        alice.IconUrl = "avatars/alice.png";
        h.Db.Comments.Add(new Comment { PostId = bobsPost.Id, LocalUserId = alice.Id, Content = "Hi", Uri = $"{Base}/c/2" });
        h.Db.LikeActivities.Add(new LikeActivity { PostId = bobsPost.Id, LocalUserId = alice.Id, ActivityId = "like-2" });
        h.Db.FollowRequests.Add(new FollowRequest { LocalUserId = bob.Id, FollowerUserId = alice.Id, RemoteActorId = $"{Base}/users/alice", Approved = true });
        h.Db.FollowRequests.Add(new FollowRequest { LocalUserId = alice.Id, RemoteActorId = "https://a.example/users/x", RemoteInbox = "https://a.example/inbox", Approved = true });
        h.Db.Invites.Add(new Invite { Code = "abc", CreatedById = alice.Id });
        h.Db.SubmissionKeys.Add(new SubmissionKey { LocalUserId = alice.Id, Key = "k1", ItemId = post.Id });
        h.Db.Albums.Add(new Album { OwnerId = alice.Id, Title = "Trips", Items = [new AlbumItem { PostId = post.Id }] });
        h.Db.FederatedActivities.Add(new FederatedActivity { ActivityId = $"{post.Id}:outbox", Username = "alice", Type = "Create", Direction = ActivityDirection.Outbound });
        await h.Db.SaveChangesAsync();

        await h.Accounts.DeleteAsync(h.Request, alice.Id, null);
        Assert.Equal(1, await h.Accounts.RunDueAsync());
        h.Db.ChangeTracker.Clear();

        Assert.Equal([bobsPost.Id], await h.Db.ImagePosts.IgnoreQueryFilters().Select(x => x.Id).ToListAsync());
        Assert.Equal(Array.Empty<string>(), h.Storage.Objects.Keys.ToArray());
        Assert.Empty(await h.Db.Comments.IgnoreQueryFilters().ToListAsync());
        Assert.Empty(await h.Db.LikeActivities.IgnoreQueryFilters().ToListAsync());
        Assert.Empty(await h.Db.FollowRequests.IgnoreQueryFilters().ToListAsync());
        Assert.Empty(await h.Db.Invites.IgnoreQueryFilters().ToListAsync());
        Assert.Empty(await h.Db.Albums.IgnoreQueryFilters().ToListAsync());
        Assert.Empty(await h.Db.SubmissionKeys.IgnoreQueryFilters().ToListAsync());
        var left = await h.Db.FederatedActivities.SingleAsync();
        Assert.Equal("Delete", left.Type);
        var tombstone = await h.Db.LocalUsers.IgnoreQueryFilters().SingleAsync(x => x.Id == alice.Id);
        Assert.NotNull(tombstone.PurgedUtc);
        Assert.Null(tombstone.IconUrl);
        Assert.Equal(0, await h.Accounts.RunDueAsync());
    }

    [Fact]
    public async Task Suspensions_TurnIntoDeletions_AfterTheConfiguredDays()
    {
        var h = new Harness(new AccountOptions { SuspendedDeletionDays = 30 });
        var old = h.User("old");
        var recent = h.User("recent");
        old.SuspendedUtc = DateTimeOffset.UtcNow.AddDays(-31);
        old.LifecycleBaseUrl = Base;
        recent.SuspendedUtc = DateTimeOffset.UtcNow.AddDays(-29);
        await h.Db.SaveChangesAsync();

        await h.Accounts.RunDueAsync();

        var users = await h.Db.LocalUsers.IgnoreQueryFilters().ToDictionaryAsync(x => x.Username);
        Assert.NotNull(users["old"].PurgedUtc);
        Assert.Null(users["recent"].DeletedUtc);

        var keep = new Harness(new AccountOptions { SuspendedDeletionDays = 0 });
        var kept = keep.User("kept");
        kept.SuspendedUtc = DateTimeOffset.UtcNow.AddYears(-1);
        await keep.Db.SaveChangesAsync();
        await keep.Accounts.RunDueAsync();
        Assert.Null((await keep.Db.LocalUsers.IgnoreQueryFilters().SingleAsync()).DeletedUtc);
    }

    [Fact]
    public async Task ExpiredSuspensions_AreDeleted_LongestSuspendedFirst()
    {
        var h = new Harness(new AccountOptions { SuspendedDeletionDays = 30 });
        foreach (var (name, days) in new[] { ("later", 40), ("first", 60), ("middle", 50) })
        {
            var user = h.User(name);
            user.SuspendedUtc = DateTimeOffset.UtcNow.AddDays(-days);
            user.LifecycleBaseUrl = Base;
        }

        await h.Db.SaveChangesAsync();

        await h.Accounts.RunDueAsync(maxAccounts: 1);

        Assert.Equal(["first"], await h.Db.LocalUsers.IgnoreQueryFilters().Where(x => x.DeletedUtc != null).Select(x => x.Username).ToListAsync());
    }

    [Fact]
    public async Task InactiveAccounts_KeepTheirUsernames_AndOnlyTheAdminListShowsThem_WhenAsked()
    {
        var h = new Harness();
        var alice = h.User("alice");
        await h.Accounts.DeleteAsync(h.Request, alice.Id, null);
        var users = new PostgresUserRepository(h.Db);

        Assert.Null(await users.FindByUsernameAsync("alice"));
        Assert.NotNull(await users.FindIncludingInactiveAsync("ALICE"));
        Assert.Empty((await h.Accounts.ListAsync(null, true, null, null, null, 10)).Users);
        Assert.Single((await h.Accounts.ListAsync(null, true, "deleted", null, null, 10)).Users);
    }

    [Fact]
    public async Task TheAdminList_ReachesEveryAccount_APageAtATime()
    {
        var h = new Harness();
        h.Db.LocalUsers.AddRange(Enumerable.Range(0, 600).Select(i => new LocalUser { Username = $"user{i:000}" }));
        await h.Db.SaveChangesAsync();

        List<string> seen = [];
        string? next = null;
        do
        {
            var (users, after) = await h.Accounts.ListAsync(null, false, null, null, next, 100);
            seen.AddRange(users.Select(x => x.Username));
            next = after;
        }
        while (next is not null);

        Assert.Equal(Enumerable.Range(0, 600).Select(i => $"user{i:000}"), seen);
        Assert.Equal("user550", Assert.Single((await h.Accounts.ListAsync("@USER550", false, null, null, null, 100)).Users).Username);
    }

    [Fact]
    public async Task TheAdminList_SearchesNames_AndEmailsOnlyForAdmins_AndFiltersByStateAndRole()
    {
        var h = new Harness();
        h.Db.LocalUsers.AddRange(
            new LocalUser { Username = "alice", DisplayName = "100% Alice", Email = "a@secret.example", Role = UserRole.Moderator },
            new LocalUser { Username = "bob", DisplayName = "100 Bobs", Email = "b@secret.example", SuspendedUtc = DateTimeOffset.UtcNow });
        await h.Db.SaveChangesAsync();
        async Task<string> Find(string? search = null, bool byEmail = false, string? state = null, UserRole? role = null)
            => string.Join(',', (await h.Accounts.ListAsync(search, byEmail, state, role, null, 10)).Users.Select(x => x.Username));

        Assert.Equal("alice,bob", await Find());
        Assert.Equal("alice", await Find("100%"));
        Assert.Equal("", await Find("_"));
        Assert.Equal("", await Find("secret.example"));
        Assert.Equal("alice,bob", await Find("Secret.example", byEmail: true));
        Assert.Equal("alice", await Find(state: "active"));
        Assert.Equal("bob", await Find(state: "suspended"));
        Assert.Equal("alice", await Find(role: UserRole.Moderator));
    }

    [Fact]
    public void SuspendedActors_ShowOnlyTheirAddressAndKey()
    {
        var service = new ActivityPubService(Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = Base }));
        var user = new LocalUser { Username = "alice", DisplayName = "Alice", Summary = "Hello", IconUrl = "avatars/a.png", PublicKeyPem = "KEY", SuspendedUtc = DateTimeOffset.UtcNow };

        using var actor = JsonDocument.Parse(JsonSerializer.Serialize(service.BuildActor(new DefaultHttpContext().Request, user)));
        var root = actor.RootElement;

        Assert.True(root.GetProperty("suspended").GetBoolean());
        Assert.Equal(string.Empty, root.GetProperty("name").GetString());
        Assert.Equal(string.Empty, root.GetProperty("summary").GetString());
        Assert.False(root.TryGetProperty("icon", out _));
        Assert.Equal("KEY", root.GetProperty("publicKey").GetProperty("publicKeyPem").GetString());
    }

    // An address confirmed while the account was being deleted isn't kept: nobody could use it again.
    [Fact]
    public async Task Delete_ClearsAnAddressAddedMeanwhile()
    {
        var h = new Harness();
        var alice = h.User("alice");
        alice.Email = null;
        await h.Db.SaveChangesAsync();
        await using (var other = h.Open())
        {
            (await other.LocalUsers.SingleAsync(x => x.Id == alice.Id)).Email = "new@example.com";
            await other.SaveChangesAsync();
        }

        Assert.Null(await h.Accounts.DeleteAsync(h.Request, alice.Id, null));

        await using var after = h.Open();
        Assert.Null((await after.LocalUsers.IgnoreQueryFilters().SingleAsync(x => x.Id == alice.Id)).Email);
    }

    // Deleting takes the password, and the account mustn't go once that has been reset.
    [Fact]
    public async Task DeleteOwn_IsRefused_WhenThePasswordWasReplacedMeanwhile()
    {
        var h = new Harness();
        var alice = h.User("alice", password: "correct horse battery");
        await using (var other = h.Open())
        {
            (await other.LocalUsers.SingleAsync(x => x.Id == alice.Id)).PasswordHash = Passwords.Hash("another long password");
            await other.SaveChangesAsync();
        }

        Assert.NotNull(await h.Accounts.DeleteOwnAsync(h.Request, alice.Id, "alice", "correct horse battery"));

        await using var after = h.Open();
        Assert.Null((await after.LocalUsers.SingleAsync(x => x.Id == alice.Id)).DeletedUtc);
    }

    private sealed class Harness
    {
        public Harness(AccountOptions? options = null, IReadOnlyList<string>? relayInboxes = null)
        {
            Db = Open();
            Accounts = new Accounts(
                Db,
                Storage,
                new Relays(relayInboxes ?? []),
                new PublicUrls(Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = Base })),
                new ActivityPubService(Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = Base })),
                Microsoft.Extensions.Options.Options.Create(options ?? new AccountOptions()),
                NullLogger<Accounts>.Instance);
            var context = new DefaultHttpContext();
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("studiofed.example");
            Request = context.Request;
        }

        private readonly string _database = Guid.NewGuid().ToString();

        public AppDbContext Open() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_database).Options);

        public AppDbContext Db { get; }
        public InMemoryMediaStorage Storage { get; } = new();
        public Accounts Accounts { get; }
        public HttpRequest Request { get; }

        public LocalUser User(string username, bool isAdmin = false, string? password = null, UserRole? role = null)
        {
            var user = new LocalUser
            {
                Username = username,
                Email = $"{username}@example.com",
                Role = role ?? (isAdmin ? UserRole.Admin : UserRole.User),
                PasswordHash = password is null ? null : Passwords.Hash(password),
                PrivateKeyPem = "PRIVATE",
                PublicKeyPem = "PUBLIC"
            };
            Db.LocalUsers.Add(user);
            Db.SaveChanges();
            return user;
        }

        public (LocalUser User, ImagePost Post) UserWithPost(string username)
        {
            var user = User(username);
            var post = new ImagePost { OwnerId = user.Id, Caption = "A photo", Media = [new PostMedia { ObjectKey = $"{Guid.NewGuid():N}.jpg", ContentType = "image/jpeg" }] };
            Db.ImagePosts.Add(post);
            Db.SaveChanges();
            return (user, post);
        }
    }

    private sealed class Relays(IReadOnlyList<string> inboxes) : IRelayService
    {
        public object BuildRelayActor(HttpRequest request, string? publicKeyPem) => new { };
        public Task ProcessRelayInboxAsync(HttpRequest request, string payloadJson, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> ListRelayInboxesAsync(CancellationToken cancellationToken = default) => Task.FromResult(inboxes);
        public Task<IReadOnlyList<RelaySubscription>> ListSubscriptionsAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RelaySubscription>>([]);
    }
}
