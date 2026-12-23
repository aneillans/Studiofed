using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

public sealed class AnnouncementsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SignedOut_SeesOnlyPublic_SignedIn_SeesBoth()
    {
        var kit = new Kit();
        await kit.AddAsync("Hello everyone", "public");
        await kit.AddAsync("Hello members", "users");

        var anonymous = await kit.Announcements.ActiveAsync(null, now: Now);
        Assert.Equal("public", Assert.Single(anonymous).Audience);

        var user = await kit.UserAsync();
        Assert.Equal(2, (await kit.Announcements.ActiveAsync(user.Id, now: Now)).Count);
    }

    [Fact]
    public async Task Markdown_IsRenderedWithoutRawHtmlOrUnsafeLinks()
    {
        var kit = new Kit();
        await kit.AddAsync("**Down** <script>x</script> [here](javascript:alert(1))", "public");

        var html = Assert.Single(await kit.Announcements.ActiveAsync(null, now: Now)).Html;
        Assert.Contains("<strong>Down</strong>", html);
        Assert.DoesNotContain("<script>", html);
        Assert.DoesNotContain("javascript:", html);
    }

    [Fact]
    public async Task OnlyAnnouncementsWithinTheirDates_Show()
    {
        var kit = new Kit();
        await kit.AddAsync("Running", "public", Now.AddHours(-1), Now.AddHours(1));
        await kit.AddAsync("Open-ended", "public");
        await kit.AddAsync("Not yet", "public", Now.AddHours(1), null);
        await kit.AddAsync("Over", "public", null, Now);

        var showing = await kit.Announcements.ActiveAsync(null, now: Now);
        Assert.Equal(2, showing.Count);
        Assert.All(showing, x => Assert.True(x.StartsUtc is null || x.StartsUtc <= Now));
    }

    [Fact]
    public async Task Dismissing_HidesItForThatUserOnly_AndCanBeRepeated()
    {
        var kit = new Kit();
        var id = await kit.AddAsync("Notice", "users");
        var alice = await kit.UserAsync("alice");
        var bob = await kit.UserAsync("bob");

        Assert.True(await kit.Announcements.DismissAsync(id, alice.Id));
        Assert.True(await kit.Announcements.DismissAsync(id, alice.Id));

        Assert.Empty(await kit.Announcements.ActiveAsync(alice.Id, now: Now));
        Assert.True(Assert.Single(await kit.Announcements.ActiveAsync(alice.Id, withDismissed: true, now: Now)).Read);
        Assert.False(Assert.Single(await kit.Announcements.ActiveAsync(bob.Id, now: Now)).Read);
        Assert.False(await kit.Announcements.DismissAsync(Guid.NewGuid(), alice.Id));
    }

    [Fact]
    public async Task Editing_KeepsDismissals_AndDeletingRemovesThem()
    {
        var kit = new Kit();
        var id = await kit.AddAsync("Notice", "public");
        var alice = await kit.UserAsync();
        await kit.Announcements.DismissAsync(id, alice.Id);

        var (edited, error) = await kit.Announcements.UpdateAsync(id, new AnnouncementEdit(" Changed ", "users", null, null));
        Assert.Null(error);
        Assert.Equal("Changed", edited!.Markdown);
        Assert.Equal("users", edited.Audience);
        Assert.Empty(await kit.Announcements.ActiveAsync(alice.Id, now: Now));

        Assert.True(await kit.Announcements.DeleteAsync(id));
        Assert.False(await kit.Announcements.DeleteAsync(id));
        Assert.Empty(await kit.Announcements.ListAllAsync());
        Assert.Empty(await kit.Db.AnnouncementDismissals.IgnoreQueryFilters().ToListAsync());
        Assert.Equal((null, null), await kit.Announcements.UpdateAsync(id, new AnnouncementEdit("x", "public", null, null)));
    }

    [Theory]
    [InlineData("", "public", 0, 0, "An announcement needs some text.")]
    [InlineData("  ", "public", 0, 0, "An announcement needs some text.")]
    [InlineData("x", "everyone", 0, 0, "The audience must be public or users.")]
    [InlineData("x", null, 0, 0, "The audience must be public or users.")]
    [InlineData("x", "public", 2, 1, "An announcement must end after it starts.")]
    [InlineData("x", "public", 1, 1, "An announcement must end after it starts.")]
    [InlineData("x", "Users", 1, 2, null)]
    public void Edits_AreValidated(string text, string? audience, int startHours, int endHours, string? error)
    {
        DateTimeOffset? starts = startHours == 0 ? null : Now.AddHours(startHours);
        DateTimeOffset? ends = endHours == 0 ? null : Now.AddHours(endHours);
        Assert.Equal(error, Announcements.Validate(new AnnouncementEdit(text, audience, starts, ends)));
    }

    [Fact]
    public async Task TooLong_IsRefused()
    {
        var kit = new Kit();
        var (announcement, error) = await kit.Announcements.AddAsync(
            new AnnouncementEdit(new string('x', AnnouncementLimits.MaxLength + 1), "public", null, null));
        Assert.Null(announcement);
        Assert.NotNull(error);
    }

    // ---- controllers ----

    [Fact]
    public async Task Api_ListsForAnyone_ButDismissingNeedsSigningIn()
    {
        var kit = new Kit();
        var id = await kit.AddAsync("Notice", "public");

        var anonymous = kit.Controller(null);
        var listed = Assert.IsType<OkObjectResult>(await anonymous.List(default));
        Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<AnnouncementView>>(listed.Value));
        Assert.IsType<UnauthorizedResult>(await anonymous.Dismiss(id, default));

        var user = await kit.UserAsync();
        var signedIn = kit.Controller(user);
        Assert.IsType<NoContentResult>(await signedIn.Dismiss(id, default));
        Assert.IsType<NotFoundResult>(await signedIn.Dismiss(Guid.NewGuid(), default));
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<AnnouncementView>>(Assert.IsType<OkObjectResult>(await signedIn.List(default)).Value));
    }

    [Fact]
    public async Task MastodonApi_NeedsAUser_AndListsDismissedOnesAsRead()
    {
        var kit = new Kit();
        var id = await kit.AddAsync("**Hi**", "users", Now.AddDays(-1), null);

        Assert.IsType<UnauthorizedObjectResult>(await kit.Controller(null).MastodonList(default));
        Assert.IsType<UnauthorizedObjectResult>(await kit.Controller(null).MastodonDismiss(id.ToString(), default));

        var signedIn = kit.Controller(await kit.UserAsync());
        Assert.IsType<OkObjectResult>(await signedIn.MastodonDismiss(id.ToString(), default));
        Assert.IsType<NotFoundObjectResult>(await signedIn.MastodonDismiss("8", default));

        var listed = Assert.IsType<OkObjectResult>(await signedIn.MastodonList(default));
        var announcement = Assert.Single(Assert.IsAssignableFrom<IEnumerable<MastodonAnnouncement>>(listed.Value));
        Assert.Equal(id.ToString(), announcement.Id);
        Assert.True(announcement.Read);
        Assert.False(announcement.AllDay);
        Assert.Contains("<strong>Hi</strong>", announcement.Content);
        Assert.Null(announcement.EndsAt);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", announcement.StartsAt);
    }

    [Fact]
    public async Task OpsApi_NeedsAnAdmin()
    {
        var kit = new Kit();
        var denied = new OpsAnnouncementsController(new FixedOps(false), kit.Announcements) { ControllerContext = Context() };
        Assert.IsType<UnauthorizedResult>(await denied.List(default));
        Assert.IsType<UnauthorizedResult>(await denied.Add(new AnnouncementEdit("x", "public", null, null), default));
        Assert.IsType<UnauthorizedResult>(await denied.Delete(Guid.NewGuid(), default));
        Assert.Empty(await kit.Announcements.ListAllAsync());

        var admin = new OpsAnnouncementsController(new FixedOps(true), kit.Announcements) { ControllerContext = Context() };
        var added = Assert.IsType<AnnouncementAdminView>(Assert.IsType<OkObjectResult>(await admin.Add(new AnnouncementEdit("x", "public", null, null), default)).Value);
        Assert.IsType<BadRequestObjectResult>(await admin.Update(added.Id, new AnnouncementEdit("", "public", null, null), default));
        Assert.IsType<NotFoundResult>(await admin.Update(Guid.NewGuid(), new AnnouncementEdit("y", "public", null, null), default));
        Assert.IsType<NoContentResult>(await admin.Delete(added.Id, default));
    }

    private static ControllerContext Context() => new() { HttpContext = new DefaultHttpContext() };

    private sealed class Kit
    {
        public Kit()
        {
            Db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            Announcements = new Announcements(Db);
        }

        public AppDbContext Db { get; }
        public Announcements Announcements { get; }

        public async Task<Guid> AddAsync(string text, string audience, DateTimeOffset? starts = null, DateTimeOffset? ends = null)
        {
            var (announcement, error) = await Announcements.AddAsync(new AnnouncementEdit(text, audience, starts, ends));
            Assert.Null(error);
            return announcement!.Id;
        }

        public async Task<LocalUser> UserAsync(string username = "alice")
        {
            var user = new LocalUser { Username = username };
            Db.LocalUsers.Add(user);
            await Db.SaveChangesAsync();
            return user;
        }

        public AnnouncementsController Controller(LocalUser? viewer)
            => new(new FixedUser(viewer is null ? null : new AuthUser(viewer.Id, viewer.Username, null, UserRole.User, null)), Announcements)
            {
                ControllerContext = Context(),
            };
    }

    private sealed class FixedUser(AuthUser? user) : IAuthService
    {
        public Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default) => Task.FromResult(user);
        public Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FixedOps(bool authorized) : IOpsAuthService
    {
        public Task<bool> IsAuthorizedAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(authorized);
        public Task<bool> IsStaffAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(authorized);
    }
}
