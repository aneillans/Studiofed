using System.Text.Json;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Tests;

public sealed class PublicProfileTests
{
    [Theory]
    [InlineData("alice", null)]
    [InlineData("Alice_99", null)]
    [InlineData("al", "between")]
    [InlineData("a234567890123456789012345678901", "between")]
    [InlineData("alice-b", "letters")]
    [InlineData("álice", "letters")]
    [InlineData("upload", "reserved")]
    public void UsernameRules_AllowHandleSafeNames(string username, string? errorContains)
    {
        var error = UsernameRules.Validate(username);

        if (errorContains is null)
        {
            Assert.Null(error);
        }
        else
        {
            Assert.Contains(errorContains, error);
        }
    }

    [Theory]
    [InlineData("support")]
    [InlineData("Moderator")]
    [InlineData("postmaster")]
    [InlineData("RELAY")]
    [InlineData("followers")]
    [InlineData("studiofed")]
    [InlineData("null")]
    public void UsernameRules_ReserveStaffSystemAndFederationNames(string username)
    {
        Assert.Equal("That username is reserved.", UsernameRules.Validate(username));
    }

    [Fact]
    public void UsernameRules_ReserveEveryTopLevelPage()
    {
        // Each single-segment SPA route; /username would otherwise clash with it.
        foreach (var page in new[] { "feed", "explore", "photo", "profile", "upload", "admin", "auth" })
        {
            Assert.Contains(page, UsernameRules.ReservedNames);
        }
    }

    [Fact]
    public async Task Usernames_AreUniqueRegardlessOfCase()
    {
        var db = NewDb();
        db.LocalUsers.Add(new LocalUser { Username = "alice" });
        await db.SaveChangesAsync();
        var users = new PostgresUserRepository(db);

        Assert.Equal("alice", (await users.FindByUsernameAsync("ALICE"))?.Username);
    }

    [Fact]
    public async Task Profile_CountsPublicPostsForVisitors_AllPostsForTheOwner_AndApprovedFollowers()
    {
        var (db, alice) = Seed();

        var visitorView = await new PostgresPublicProfiles(db).FindAsync("ALICE", audience: PostAudience.Anyone);
        var ownerView = await new PostgresPublicProfiles(db).FindAsync("alice", audience: PostAudience.Owner);

        Assert.NotNull(visitorView);
        Assert.Equal((2, 1), (visitorView.Posts, visitorView.Followers));
        Assert.Equal(4, ownerView!.Posts);
        Assert.Equal(("Alice", "Photographer", true),
            (visitorView.DisplayName, visitorView.Summary, visitorView.ManuallyApprovesFollowers));
        Assert.StartsWith("/api/users/alice/avatar?v=", visitorView.AvatarUrl);
        Assert.Null(await new PostgresPublicProfiles(db).FindAsync("nobody", PostAudience.Anyone));
        _ = alice;
    }

    [Fact]
    public async Task Profile_FallsBackToTheUsername_WithoutADisplayName()
    {
        var db = NewDb();
        db.LocalUsers.Add(new LocalUser { Username = "bob" });
        await db.SaveChangesAsync();

        Assert.Equal("bob", (await new PostgresPublicProfiles(db).FindAsync("bob", PostAudience.Anyone))!.DisplayName);
    }

    [Fact]
    public async Task Endpoint_ReturnsHandle_AndOwnerViewOnlyForTheOwner()
    {
        var (db, _) = Seed();

        var visitor = Json(await Controller(db, viewer: null).Get("alice", CancellationToken.None));
        var owner = Json(await Controller(db, viewer: "alice").Get("alice", CancellationToken.None));

        Assert.Equal("@alice@gallery.example", visitor.GetProperty("Handle").GetString());
        Assert.Equal("https://gallery.example/users/alice", visitor.GetProperty("ActorUrl").GetString());
        Assert.False(visitor.GetProperty("IsSelf").GetBoolean());
        Assert.Equal(2, visitor.GetProperty("Posts").GetInt32());
        Assert.True(owner.GetProperty("IsSelf").GetBoolean());
        Assert.Equal(4, owner.GetProperty("Posts").GetInt32());
    }

    [Fact]
    public async Task Endpoint_UsesTheConfiguredHandleDomain_And404sForUnknownUsers()
    {
        var (db, _) = Seed();
        var controller = Controller(db, viewer: null, new FederationOptions { HandleDomain = "studiofed.example" });

        Assert.Equal("@alice@studiofed.example", Json(await controller.Get("alice", CancellationToken.None)).GetProperty("Handle").GetString());
        Assert.IsType<NotFoundResult>(await controller.Get("nobody", CancellationToken.None));
    }

    private static (AppDbContext Db, LocalUser Alice) Seed()
    {
        var db = NewDb();
        var alice = new LocalUser { Id = Guid.NewGuid(), Username = "alice", DisplayName = "Alice", Summary = "Photographer", IconUrl = "2026/01/01/a.png", AutoApproveFollows = false };
        var bob = new LocalUser { Id = Guid.NewGuid(), Username = "bob" };
        db.LocalUsers.AddRange(alice, bob);
        foreach (var visibility in new[] { PostVisibility.Public, PostVisibility.Public, PostVisibility.Unlisted, PostVisibility.FollowersOnly })
        {
            db.ImagePosts.Add(new ImagePost { Id = Guid.NewGuid(), OwnerId = alice.Id, Caption = "c", Visibility = visibility, Media = [new PostMedia { ObjectKey = "k", ContentType = "image/jpeg" }] });
        }

        db.ImagePosts.Add(new ImagePost { Id = Guid.NewGuid(), OwnerId = bob.Id, Caption = "c", Media = [new PostMedia { ObjectKey = "k", ContentType = "image/jpeg" }] });
        db.FollowRequests.AddRange(
            new FollowRequest { LocalUserId = alice.Id, RemoteActorId = "https://a.example/users/1", RemoteInbox = "i", ActivityId = "1", Approved = true },
            new FollowRequest { LocalUserId = alice.Id, RemoteActorId = "https://a.example/users/2", RemoteInbox = "i", ActivityId = "2" },
            new FollowRequest { LocalUserId = alice.Id, RemoteActorId = "https://a.example/users/3", RemoteInbox = "i", ActivityId = "3", Rejected = true },
            new FollowRequest { LocalUserId = bob.Id, RemoteActorId = "https://a.example/users/4", RemoteInbox = "i", ActivityId = "4", Approved = true });
        db.SaveChanges();
        return (db, alice);
    }

    private static ApiUsersController Controller(AppDbContext db, string? viewer, FederationOptions? options = null)
    {
        var urls = new PublicUrls(Microsoft.Extensions.Options.Options.Create(options ?? new FederationOptions()));
        var controller = new ApiUsersController(
            new PostgresPublicProfiles(db),
            new ViewerAuth(viewer),
            new PostgresUserRepository(db),
            new Follows(db, null!, new ActivityPubService(), new PostgresActivityRepository(db), urls),
            urls)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("gallery.example");
        return controller;
    }

    private static JsonElement Json(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value);

    private static AppDbContext NewDb()
        => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private sealed class ViewerAuth(string? username) : IAuthService
    {
        public Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default)
            => Task.FromResult(username is null ? null : new AuthUser(Guid.NewGuid(), username, null, UserRole.User, null));

        public Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
