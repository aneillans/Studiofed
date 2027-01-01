using Studiofed.Web.Controllers;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Studiofed.Web.Tests;

public sealed class ApiProfileControllerTests
{
    [Theory]
    [InlineData("old@example.com", "new@example.com", false)]
    [InlineData("old@example.com", "", false)]
    [InlineData(null, "new@example.com", false)]
    [InlineData("old@example.com", " Old@example.com", true)]
    [InlineData(null, "", true)]
    public async Task Update_DoesntChangeTheEmail(string? email, string sent, bool saved)
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = email };
        var controller = BuildController(userRepo: new FakeUserRepository(user), authUser: AuthFor(user));

        var result = await controller.Update(new UpdateProfileRequest(sent, DisplayName: "Alice"), CancellationToken.None);

        Assert.Equal(saved, result is OkObjectResult);
        Assert.Equal((email, saved ? "Alice" : string.Empty), (user.Email, user.DisplayName));
    }

    [Fact]
    public async Task Update_ReturnsUnauthorized_WhenNotAuthenticated()
    {
        var controller = BuildController(authUser: null);

        var result = await controller.Update(new UpdateProfileRequest("new@example.com"), CancellationToken.None);

        Assert.IsType<UnauthorizedResult>(result);
    }

    [Fact]
    public async Task Profile_IsAnsweredAsTheClientLibraryTypesIt()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice" };
        var controller = BuildController(userRepo: new FakeUserRepository(user), authUser: AuthFor(user));

        ClientShapes.Matches("ProfileDetails", InteractionKit.Json(await controller.Get(CancellationToken.None)));
        var updated = InteractionKit.Json(await controller.Update(new UpdateProfileRequest(DisplayName: "Alice"), CancellationToken.None));
        ClientShapes.Matches("ProfileDetails", updated.GetProperty("user"));
    }

    [Fact]
    public async Task Followers_ReturnsUnauthorized_WhenNotAuthenticated()
    {
        var controller = BuildController(authUser: null);

        var result = await controller.Followers(20, CancellationToken.None);

        Assert.IsType<UnauthorizedResult>(result);
    }

    [Fact]
    public async Task Followers_ReturnsPendingAndApproved()
    {
        var userId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var followRepo = new FakeFollowRequestRepository
        {
            PendingForUser =
            [
                new FollowRequest { Id = Guid.NewGuid(), LocalUserId = userId, RemoteActorId = "https://a.example/users/one", CreatedUtc = now.AddMinutes(-2) }
            ],
            ApprovedForUser =
            [
                new FollowRequest { Id = Guid.NewGuid(), LocalUserId = userId, RemoteActorId = "https://b.example/users/two", Approved = true, ApprovedUtc = now.AddMinutes(-1), CreatedUtc = now.AddMinutes(-3) }
            ]
        };

        var user = new LocalUser { Id = userId, Username = "alice", Email = "alice@example.com" };
        var controller = BuildController(
            userRepo: new FakeUserRepository(user),
            followRepo: followRepo,
            authUser: new AuthUser(user.Id, user.Username, user.Email, UserRole.User, null));

        var result = await controller.Followers(20, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var payload = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        Assert.Contains("a.example/users/one", payload);
        Assert.Contains("b.example/users/two", payload);
        Assert.Contains("pending", payload);
    }

    [Fact]
    public async Task Followers_ListsRequestsFirst_HoweverManyWereApprovedSince()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice" };
        var now = DateTimeOffset.UtcNow;
        var old = new FollowRequest { Id = Guid.NewGuid(), LocalUserId = user.Id, RemoteActorId = "https://a.example/users/old", CreatedUtc = now.AddDays(-9) };
        var followRepo = new FakeFollowRequestRepository
        {
            PendingForUser = [old],
            ApprovedForUser = [.. Enumerable.Range(0, 5).Select(i => new FollowRequest { Id = Guid.NewGuid(), LocalUserId = user.Id, RemoteActorId = $"https://b.example/users/{i}", Approved = true, ApprovedUtc = now, CreatedUtc = now })]
        };
        var controller = BuildController(userRepo: new FakeUserRepository(user), followRepo: followRepo, authUser: AuthFor(user));

        var rows = System.Text.Json.JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await controller.Followers(5, CancellationToken.None)).Value);

        Assert.Equal((6, old.Id), (rows.GetArrayLength(), rows[0].GetProperty("Id").GetGuid()));
    }

    [Fact]
    public async Task Update_TurningOffManualApproval_GetsPastManyLimitedAccounts()
    {
        var db = TestInbox.NewDb();
        var user = new LocalUser { Username = "alice", AutoApproveFollows = false };
        var now = DateTimeOffset.UtcNow;
        db.Add(user);
        db.AddRange(Enumerable.Range(0, 1001).Select(i => new FollowRequest { LocalUserId = user.Id, RemoteActorId = $"https://quiet.example/users/{i}", RemoteInbox = "https://quiet.example/inbox", ActivityId = $"q{i}", CreatedUtc = now.AddDays(-1) }));
        db.Add(new FollowRequest { LocalUserId = user.Id, RemoteActorId = "https://a.example/users/cat", RemoteInbox = "https://a.example/inbox", ActivityId = "cat", CreatedUtc = now });
        db.BlockedDomains.Add(new BlockedDomain { Domain = "quiet.example", Severity = DomainBlockSeverity.Silence });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var controller = new ApiProfileController(new FakeAuthService(AuthFor(user)), new FakeUserRepository(user), new PostgresFollowRequestRepository(db), new FakeMediaStorage(), new ActivityPubService(), new FakeActivityRepository(), NullLogger<ApiProfileController>.Instance, db: db)
        {
            ControllerContext = InteractionKit.Context()
        };

        Assert.IsType<OkObjectResult>(await controller.Update(new UpdateProfileRequest(ManuallyApprovesFollowers: false), CancellationToken.None));

        db.ChangeTracker.Clear();
        Assert.Equal("https://a.example/users/cat", (await db.FollowRequests.SingleAsync(x => x.Approved)).RemoteActorId);
    }

    [Fact]
    public async Task Followers_NameRemoteFollowersAsTheirActorsDo_NotByTheirUrl()
    {
        // Iceshrimp's actor URLs hold an id; the name is the actor's preferredUsername.
        var db = TestInbox.NewDb();
        db.RemoteActors.Add(new RemoteActor
        {
            Uri = "https://social.example/users/areovf8ljw5a5e53",
            Username = "terrencefoxfur",
            Domain = "social.example",
            DisplayName = "Terrence",
            Inbox = "https://social.example/users/areovf8ljw5a5e53/inbox",
            AvatarUrl = "https://social.example/avatar.png",
            ProfileUrl = "https://social.example/@terrencefoxfur"
        });
        await db.SaveChangesAsync();
        var userId = Guid.NewGuid();
        var followRepo = new FakeFollowRequestRepository
        {
            ApprovedForUser =
            [
                new FollowRequest { Id = Guid.NewGuid(), LocalUserId = userId, RemoteActorId = "https://social.example/users/areovf8ljw5a5e53", Approved = true, ApprovedUtc = DateTimeOffset.UtcNow },
                new FollowRequest { Id = Guid.NewGuid(), LocalUserId = userId, RemoteActorId = "https://unknown.example/users/x1", Approved = true, ApprovedUtc = DateTimeOffset.UtcNow.AddMinutes(-1) }
            ]
        };
        var user = new LocalUser { Id = userId, Username = "alice", Email = "alice@example.com" };
        var controller = BuildController(userRepo: new FakeUserRepository(user), followRepo: followRepo, authUser: new AuthUser(user.Id, user.Username, user.Email, UserRole.User, null), db: db);

        var rows = System.Text.Json.JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await controller.Followers(20, CancellationToken.None)).Value).EnumerateArray().ToList();

        Assert.Equal("@terrencefoxfur@social.example", rows[0].GetProperty("remoteHandle").GetString());
        Assert.Equal("Terrence", rows[0].GetProperty("remoteDisplayName").GetString());
        Assert.Equal("https://social.example/@terrencefoxfur", rows[0].GetProperty("remoteProfileUrl").GetString());
        // Not stored yet: the page falls back to the URL.
        Assert.Equal(System.Text.Json.JsonValueKind.Null, rows[1].GetProperty("remoteHandle").ValueKind);
    }

    [Fact]
    public async Task ApproveFollow_QueuesAcceptActivity()
    {
        var userId = Guid.NewGuid();
        var follow = new FollowRequest
        {
            Id = Guid.NewGuid(),
            LocalUserId = userId,
            LocalUser = new LocalUser { Id = userId, Username = "alice" },
            RemoteActorId = "https://remote.example/users/bob",
            RemoteInbox = "https://remote.example/inbox",
            ActivityId = "https://remote.example/activities/follow-1"
        };

        var followRepo = new FakeFollowRequestRepository { ApprovedRequest = follow };
        var activityRepo = new FakeActivityRepository();
        var user = new LocalUser { Id = userId, Username = "alice", Email = "alice@example.com" };
        var controller = BuildController(
            userRepo: new FakeUserRepository(user),
            followRepo: followRepo,
            activityRepo: activityRepo,
            authUser: new AuthUser(userId, user.Username, user.Email, UserRole.User, null));

        var result = await controller.ApproveFollow(follow.Id, CancellationToken.None);

        Assert.IsType<AcceptedResult>(result);
        Assert.Single(activityRepo.Outbound);
        Assert.Equal("Accept", activityRepo.Outbound[0].Type);
    }

    [Fact]
    public async Task ApproveFollow_ReturnsNotFound_WhenRequestNotOwnedByUser()
    {
        var userId = Guid.NewGuid();
        var followRepo = new FakeFollowRequestRepository();
        var controller = BuildController(
            followRepo: followRepo,
            authUser: new AuthUser(userId, "alice", "alice@example.com", UserRole.User, null));

        var result = await controller.ApproveFollow(Guid.NewGuid(), CancellationToken.None);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task ApproveFollow_ReturnsUnauthorized_WhenNotAuthenticated()
    {
        var controller = BuildController(authUser: null);

        var result = await controller.ApproveFollow(Guid.NewGuid(), CancellationToken.None);

        Assert.IsType<UnauthorizedResult>(result);
    }

    [Fact]
    public async Task UploadProfileImage_SavesAndReturnsUser()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "alice@example.com" };
        var userRepo = new FakeUserRepository(user);
        var media = new FakeMediaStorage();
        var controller = BuildController(
            userRepo: userRepo,
            mediaStorage: media,
            authUser: new AuthUser(user.Id, user.Username, user.Email, UserRole.User, null));

        var bytes = new byte[] { 1, 2, 3, 4 };
        await using var stream = new MemoryStream(bytes);
        var file = new FormFile(stream, 0, bytes.Length, "file", "avatar.png") { Headers = new HeaderDictionary(), ContentType = "image/png" };

        var result = await controller.UploadProfileImage(file, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var payload = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        Assert.Contains("/api/users/alice/avatar", payload);
        Assert.DoesNotContain("profile-avatar.png", payload);
        Assert.Equal("images/profile-avatar.png", userRepo.User.IconUrl);
    }

    [Fact]
    public async Task UploadProfileImage_KeepsASmallCopy_AndDeletesTheOldPicture()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "alice@example.com", IconUrl = "old.av.webp" };
        var userRepo = new FakeUserRepository(user);
        var media = new InMemoryMediaStorage();
        media.Objects["old.av.webp"] = ([1], "image/webp");
        media.Objects["old.av-small.webp"] = ([1], "image/webp");
        var processor = new FakeImageProcessor { Dimensions = (4000, 3000) };
        var controller = BuildController(userRepo: userRepo, mediaStorage: media, authUser: new AuthUser(user.Id, user.Username, user.Email, UserRole.User, null), imageProcessor: processor);

        var bytes = new byte[] { 1, 2, 3, 4 };
        await using var stream = new MemoryStream(bytes);
        var file = new FormFile(stream, 0, bytes.Length, "file", "avatar.png") { Headers = new HeaderDictionary(), ContentType = "image/png" };

        Assert.IsType<OkObjectResult>(await controller.UploadProfileImage(file, CancellationToken.None));

        var key = userRepo.User.IconUrl!;
        Assert.True(Avatars.IsCurrent(key));
        Assert.Equal(new[] { key, Avatars.SmallKey(key)! }.Order(), media.Objects.Keys.Order());
        Assert.Equal([Avatars.Size, Avatars.SmallSize], processor.SquareSizes);
        Assert.Empty(processor.RenderedWidths);
    }

    [Theory]
    [InlineData(false, 20_000, 0, "The picture has more than 120 megapixels.")]
    [InlineData(true, 20_000, 0, "The picture has more than 120 megapixels.")]
    [InlineData(false, 9_000, 1_000_000_001, "The picture takes too much memory to open; try a smaller copy, or an ordinary JPEG.")]
    [InlineData(true, 9_000, 1_000_000_001, "The picture takes too much memory to open; try a smaller copy, or an ordinary JPEG.")]
    public async Task UploadedPictures_AreHeldToTheSizeLimits(bool header, int side, long memory, string expected)
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "alice@example.com" };
        var processor = new FakeImageProcessor { Dimensions = (side, side), Memory = memory };
        var storage = new InMemoryMediaStorage();
        var controller = BuildController(userRepo: new FakeUserRepository(user), mediaStorage: storage, authUser: new AuthUser(user.Id, "alice", null, UserRole.User, null), imageProcessor: processor);

        var result = Assert.IsType<ObjectResult>(await UploadPictureAsync(controller, [1], header));

        Assert.Equal(expected, Assert.IsType<ValidationProblemDetails>(result.Value).Detail);
        Assert.Empty(processor.SquareSizes);
        Assert.Empty(processor.RenderedWidths);
        Assert.Empty(storage.Objects);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task ARealPicture_WithinTheLimit_IsKept(bool header, int stored)
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "alice@example.com" };
        // The size is read from the same buffer the picture is then made from.
        using var image = NetVips.Image.Black(600, 500, bands: 3);
        var storage = new InMemoryMediaStorage();
        var controller = BuildController(userRepo: new FakeUserRepository(user), mediaStorage: storage, authUser: new AuthUser(user.Id, "alice", null, UserRole.User, null),
            imageProcessor: new VipsImageProcessor(NullLogger<VipsImageProcessor>.Instance));

        Assert.IsType<OkObjectResult>(await UploadPictureAsync(controller, image.PngsaveBuffer(), header));
        Assert.Equal(stored, storage.Objects.Count);
    }

    private static Task<IActionResult> UploadPictureAsync(ApiProfileController controller, byte[] bytes, bool header)
    {
        var file = new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", "picture.png") { Headers = new HeaderDictionary(), ContentType = "image/png" };
        return header ? controller.UploadHeader(file, CancellationToken.None) : controller.UploadProfileImage(file, CancellationToken.None);
    }

    [Fact]
    public async Task UploadProfileImage_ReturnsValidationProblem_WhenFileNotImage()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "alice@example.com" };
        var controller = BuildController(
            userRepo: new FakeUserRepository(user),
            authUser: new AuthUser(user.Id, user.Username, user.Email, UserRole.User, null));

        var bytes = new byte[] { 1, 2 };
        await using var stream = new MemoryStream(bytes);
        var file = new FormFile(stream, 0, bytes.Length, "file", "avatar.txt") { Headers = new HeaderDictionary(), ContentType = "text/plain" };

        var result = await controller.UploadProfileImage(file, CancellationToken.None);

        Assert.IsType<ObjectResult>(result);
    }

    [Fact]
    public async Task RejectFollow_ReturnsNotFound_WhenRequestNotOwnedByUser()
    {
        var userId = Guid.NewGuid();
        var controller = BuildController(authUser: new AuthUser(userId, "alice", "alice@example.com", UserRole.User, null));

        var result = await controller.RejectFollow(Guid.NewGuid(), new ProfileRejectFollowRequest("no"), CancellationToken.None);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task Update_QueuesProfileFanoutJob()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "old@example.com" };
        var activityRepo = new FakeActivityRepository();
        var controller = BuildController(
            userRepo: new FakeUserRepository(user),
            activityRepo: activityRepo,
            authUser: new AuthUser(user.Id, user.Username, user.Email, UserRole.User, null));

        _ = await controller.Update(new UpdateProfileRequest(DisplayName: "Alice A."), CancellationToken.None);

        var fanout = Assert.Single(activityRepo.Outbound);
        Assert.Equal("ProfileUpdateFanout", fanout.Type);
        Assert.Null(fanout.DestinationInbox);
    }

    [Fact]
    public async Task Update_SavesSensitiveContentPreferences_WithoutTellingOtherServers()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "a@example.com" };
        var userRepo = new FakeUserRepository(user);
        var activityRepo = new FakeActivityRepository();
        var controller = BuildController(userRepo: userRepo, activityRepo: activityRepo, authUser: new AuthUser(user.Id, user.Username, user.Email, UserRole.User, null));

        // Mastodon's defaults: sensitive media hidden, content warnings closed, posts not sensitive by default.
        Assert.False(user.ShowSensitiveMedia || user.ExpandContentWarnings || user.MarkSensitiveByDefault);

        var ok = Assert.IsType<OkObjectResult>(await controller.Update(
            new UpdateProfileRequest(ShowSensitiveMedia: true, MarkSensitiveByDefault: true), CancellationToken.None));

        Assert.True(userRepo.User.ShowSensitiveMedia);
        Assert.False(userRepo.User.ExpandContentWarnings);
        Assert.True(userRepo.User.MarkSensitiveByDefault);
        Assert.Empty(activityRepo.Outbound);
        var payload = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        Assert.Contains("\"ShowSensitiveMedia\":true", payload);
        Assert.Contains("\"ExpandContentWarnings\":false", payload);

        _ = await controller.Update(new UpdateProfileRequest(DisplayName: "Alice"), CancellationToken.None);
        Assert.True(userRepo.User.ShowSensitiveMedia);
    }

    [Fact]
    public async Task Update_SavesTheAutoplayPreference_OffByDefault_WithoutTellingOtherServers()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "a@example.com" };
        var userRepo = new FakeUserRepository(user);
        var activityRepo = new FakeActivityRepository();
        var controller = BuildController(userRepo: userRepo, activityRepo: activityRepo, authUser: new AuthUser(user.Id, user.Username, user.Email, UserRole.User, null));

        // Mastodon's web default: animations hold still until hovered.
        Assert.False(user.AutoPlayAnimations);

        var ok = Assert.IsType<OkObjectResult>(await controller.Update(new UpdateProfileRequest(AutoPlayAnimations: true), CancellationToken.None));

        Assert.True(userRepo.User.AutoPlayAnimations);
        Assert.Empty(activityRepo.Outbound);
        Assert.Contains("\"AutoPlayAnimations\":true", System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    [Fact]
    public async Task Update_SavesLicenceAndWatermarkSettings_AndANewDefaultLicenceUpdatesTheActor()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "a@example.com" };
        var userRepo = new FakeUserRepository(user);
        var activityRepo = new FakeActivityRepository();
        var controller = BuildController(userRepo: userRepo, activityRepo: activityRepo, authUser: new AuthUser(user.Id, user.Username, user.Email, UserRole.User, null));

        Assert.Equal((PhotoLicense.AllRightsReserved, true, false), (user.DefaultLicense, user.WatermarkLicense, user.WatermarkHandle));

        _ = await controller.Update(new UpdateProfileRequest(WatermarkLicense: false, WatermarkHandle: true), CancellationToken.None);
        Assert.Equal((false, true), (userRepo.User.WatermarkLicense, userRepo.User.WatermarkHandle));
        Assert.Empty(activityRepo.Outbound);

        Assert.IsType<ObjectResult>(await controller.Update(new UpdateProfileRequest(DefaultLicense: "mine"), CancellationToken.None));
        var ok = Assert.IsType<OkObjectResult>(await controller.Update(new UpdateProfileRequest(DefaultLicense: "cc-by"), CancellationToken.None));

        Assert.Equal(PhotoLicense.CcBy, userRepo.User.DefaultLicense);
        Assert.Equal("ProfileUpdateFanout", Assert.Single(activityRepo.Outbound).Type);
        Assert.Contains("\"DefaultLicense\":\"cc-by\"", System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    [Fact]
    public async Task Update_ChangesOnlyTheFieldsSent()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "a@example.com", DisplayName = "Alice", Summary = "old bio", AutoApproveFollows = true };
        var controller = BuildController(userRepo: new FakeUserRepository(user), authUser: AuthFor(user));

        var result = await controller.Update(new UpdateProfileRequest(Summary: "  Photographer.\nCats.  ", ManuallyApprovesFollowers: true), CancellationToken.None);

        var json = System.Text.Json.JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(("a@example.com", "Alice", "Photographer.\nCats.", false), (user.Email, user.DisplayName, user.Summary, user.AutoApproveFollows));
        Assert.Contains("\"ManuallyApprovesFollowers\":true", json);
    }

    [Theory]
    [InlineData(61, 0)]
    [InlineData(0, 501)]
    public async Task Update_RejectsOverlongDisplayNameOrBio(int nameLength, int bioLength)
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", DisplayName = "Alice" };
        var controller = BuildController(userRepo: new FakeUserRepository(user), authUser: AuthFor(user));

        var result = await controller.Update(new UpdateProfileRequest(
            DisplayName: nameLength > 0 ? new string('n', nameLength) : null,
            Summary: bioLength > 0 ? new string('b', bioLength) : null), CancellationToken.None);

        Assert.IsNotType<OkObjectResult>(result);
        Assert.Equal("Alice", user.DisplayName);
    }

    [Fact]
    public async Task Update_TurningOffManualApproval_AcceptsEveryoneWaiting()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", AutoApproveFollows = false };
        var waiting = new[]
        {
            new FollowRequest { Id = Guid.NewGuid(), LocalUserId = user.Id, RemoteActorId = "https://a.example/users/bob", RemoteInbox = "https://a.example/inbox", ActivityId = "follow-1" },
            new FollowRequest { Id = Guid.NewGuid(), LocalUserId = user.Id, RemoteActorId = "https://b.example/users/cat", RemoteInbox = "https://b.example/inbox", ActivityId = "follow-2" }
        };
        var followRepo = new FakeFollowRequestRepository { PendingForUser = waiting };
        var activityRepo = new FakeActivityRepository();
        var controller = BuildController(userRepo: new FakeUserRepository(user), followRepo: followRepo, activityRepo: activityRepo, authUser: AuthFor(user));

        _ = await controller.Update(new UpdateProfileRequest(ManuallyApprovesFollowers: false), CancellationToken.None);

        Assert.Equal(waiting.Select(x => x.Id), followRepo.ApprovedIds);
        var accepts = activityRepo.Outbound.Where(x => x.Type == "Accept").ToList();
        Assert.Equal(["https://a.example/inbox", "https://b.example/inbox"], accepts.Select(x => x.DestinationInbox));
        Assert.Contains("follow-1", accepts[0].PayloadJson);
        Assert.Single(activityRepo.Outbound, x => x.Type == "ProfileUpdateFanout");
    }

    [Fact]
    public async Task Update_TurningOffManualApproval_LeavesLimitedAndBlockedAccountsWaiting()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", AutoApproveFollows = false };
        FollowRequest From(string actor) => new() { Id = Guid.NewGuid(), LocalUserId = user.Id, RemoteActorId = actor, RemoteInbox = $"{actor}/inbox", ActivityId = $"{actor}#follow" };
        var waiting = new[] { From("https://a.example/users/bob"), From("https://a.example/users/cat"), From("https://quiet.example/users/dave"), From("https://a.example/users/mallory") };
        var followRepo = new FakeFollowRequestRepository { PendingForUser = waiting };
        var db = TestInbox.NewDb();
        db.BlockedUsers.Add(new BlockedUser { RemoteActorId = "https://a.example/users/bob", ShadowSilence = true });
        db.BlockedUsers.Add(new BlockedUser { RemoteActorId = "https://a.example/users/mallory" });
        db.BlockedDomains.Add(new BlockedDomain { Domain = "quiet.example", Severity = DomainBlockSeverity.Silence });
        await db.SaveChangesAsync();
        var controller = BuildController(userRepo: new FakeUserRepository(user), followRepo: followRepo, authUser: AuthFor(user), db: db);

        _ = await controller.Update(new UpdateProfileRequest(ManuallyApprovesFollowers: false), CancellationToken.None);

        Assert.Equal([waiting[1].Id], followRepo.ApprovedIds);
    }

    [Fact]
    public async Task Update_TurningOnManualApproval_LeavesExistingFollowersAlone()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", AutoApproveFollows = true };
        var followRepo = new FakeFollowRequestRepository
        {
            PendingForUser = [new FollowRequest { Id = Guid.NewGuid(), LocalUserId = user.Id, RemoteActorId = "x", RemoteInbox = "y", ActivityId = "z" }]
        };
        var activityRepo = new FakeActivityRepository();
        var controller = BuildController(userRepo: new FakeUserRepository(user), followRepo: followRepo, activityRepo: activityRepo, authUser: AuthFor(user));

        _ = await controller.Update(new UpdateProfileRequest(ManuallyApprovesFollowers: true), CancellationToken.None);

        Assert.Empty(followRepo.ApprovedIds);
        Assert.DoesNotContain(activityRepo.Outbound, x => x.Type == "Accept");
    }

    [Fact]
    public async Task Get_ReturnsEditableSettings()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", DisplayName = "Alice", Summary = "bio", AutoApproveFollows = false };
        var controller = BuildController(userRepo: new FakeUserRepository(user), authUser: AuthFor(user));

        var json = System.Text.Json.JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await controller.Get(CancellationToken.None)).Value);

        Assert.Contains("\"DisplayName\":\"Alice\"", json);
        Assert.Contains("\"Summary\":\"bio\"", json);
        Assert.Contains("\"ManuallyApprovesFollowers\":true", json);
    }

    private static AuthUser AuthFor(LocalUser user) => new(user.Id, user.Username, user.Email, UserRole.User, null);

    [Fact]
    public async Task Update_Succeeds_WhenFanoutEnqueueFails()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "old@example.com" };
        var controller = BuildController(
            userRepo: new FakeUserRepository(user),
            activityRepo: new FakeActivityRepository { ThrowOnAddOutbound = true },
            authUser: new AuthUser(user.Id, user.Username, user.Email, UserRole.User, null));

        var result = await controller.Update(new UpdateProfileRequest(DisplayName: "Alice"), CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.NotNull(ok.Value);
        Assert.Equal("Alice", user.DisplayName);
    }

    [Fact]
    public async Task UploadHeader_KeepsOneWideCopy_ReplacesTheOld_AndTellsFollowers()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "alice@example.com", ImageUrl = "old.header.webp" };
        var userRepo = new FakeUserRepository(user);
        var activityRepo = new FakeActivityRepository();
        var media = new InMemoryMediaStorage();
        media.Objects["old.header.webp"] = ([1], "image/webp");
        var processor = new FakeImageProcessor { Dimensions = (4000, 1000) };
        var controller = BuildController(userRepo: userRepo, mediaStorage: media, activityRepo: activityRepo, authUser: new AuthUser(user.Id, user.Username, user.Email, UserRole.User, null), imageProcessor: processor);

        var bytes = new byte[] { 1, 2, 3, 4 };
        await using var stream = new MemoryStream(bytes);
        var file = new FormFile(stream, 0, bytes.Length, "file", "header.jpg") { Headers = new HeaderDictionary(), ContentType = "image/jpeg" };

        var ok = Assert.IsType<OkObjectResult>(await controller.UploadHeader(file, CancellationToken.None));

        var key = userRepo.User.ImageUrl!;
        Assert.EndsWith(".header.webp", key);
        Assert.Equal([key], media.Objects.Keys);
        Assert.Equal([ProfileHeaders.Width], processor.RenderedWidths);
        Assert.Contains("/api/users/alice/header?v=", System.Text.Json.JsonSerializer.Serialize(ok.Value));
        Assert.Equal("ProfileUpdateFanout", Assert.Single(activityRepo.Outbound).Type);
    }

    [Fact]
    public async Task UploadHeader_KeepsAStill_OfAnAnimationThatCantStayAnimated()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "alice@example.com" };
        var userRepo = new FakeUserRepository(user);
        var processor = new FakeImageProcessor { Animated = true, TooManyFrames = true };
        var controller = BuildController(userRepo: userRepo, mediaStorage: new InMemoryMediaStorage(), authUser: new AuthUser(user.Id, user.Username, user.Email, UserRole.User, null), imageProcessor: processor);

        var bytes = new byte[] { 1, 2, 3 };
        await using var stream = new MemoryStream(bytes);
        var file = new FormFile(stream, 0, bytes.Length, "file", "long.gif") { Headers = new HeaderDictionary(), ContentType = "image/gif" };

        Assert.IsType<OkObjectResult>(await controller.UploadHeader(file, CancellationToken.None));
        Assert.Equal([ProfileHeaders.Width], processor.RenderedWidths);
    }

    [Fact]
    public async Task UploadHeader_AndAvatar_TrustTheFile_NotTheDeclaredType_WhenTheyCanReadIt()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "alice@example.com" };
        var userRepo = new FakeUserRepository(user);
        var controller = BuildController(userRepo: userRepo, mediaStorage: new InMemoryMediaStorage(), authUser: new AuthUser(user.Id, user.Username, user.Email, UserRole.User, null), imageProcessor: new FakeImageProcessor());

        FormFile Untyped(string name) => new(new MemoryStream([1, 2, 3]), 0, 3, "file", name) { Headers = new HeaderDictionary(), ContentType = "application/octet-stream" };

        Assert.IsType<OkObjectResult>(await controller.UploadHeader(Untyped("banner.jpg"), CancellationToken.None));
        Assert.IsType<OkObjectResult>(await controller.UploadProfileImage(Untyped("me.jpg"), CancellationToken.None));
        Assert.NotNull(userRepo.User.ImageUrl);
        Assert.NotNull(userRepo.User.IconUrl);
    }

    [Fact]
    public async Task UploadHeader_RefusesWhatIsntAnImage()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "alice@example.com" };
        var userRepo = new FakeUserRepository(user);
        var controller = BuildController(userRepo: userRepo, mediaStorage: new InMemoryMediaStorage(), authUser: new AuthUser(user.Id, user.Username, user.Email, UserRole.User, null), imageProcessor: new FakeImageProcessor { Undecodable = true });

        var bytes = new byte[] { 1, 2 };
        await using var stream = new MemoryStream(bytes);
        var file = new FormFile(stream, 0, bytes.Length, "file", "header.png") { Headers = new HeaderDictionary(), ContentType = "image/png" };

        Assert.IsNotType<OkObjectResult>(await controller.UploadHeader(file, CancellationToken.None));
        Assert.Null(userRepo.User.ImageUrl);
    }

    [Fact]
    public async Task RemoveHeader_DeletesTheFile_AndClearsIt()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "alice@example.com", ImageUrl = "old.header.webp" };
        var userRepo = new FakeUserRepository(user);
        var media = new InMemoryMediaStorage();
        media.Objects["old.header.webp"] = ([1], "image/webp");
        var controller = BuildController(userRepo: userRepo, mediaStorage: media, authUser: new AuthUser(user.Id, user.Username, user.Email, UserRole.User, null));

        Assert.IsType<OkObjectResult>(await controller.RemoveHeader(CancellationToken.None));

        Assert.Null(userRepo.User.ImageUrl);
        Assert.Empty(media.Objects);
    }

    [Fact]
    public async Task UploadProfileImage_QueuesProfileFanoutJob()
    {
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "alice@example.com" };
        var activityRepo = new FakeActivityRepository();
        var controller = BuildController(
            userRepo: new FakeUserRepository(user),
            activityRepo: activityRepo,
            mediaStorage: new FakeMediaStorage(),
            authUser: new AuthUser(user.Id, user.Username, user.Email, UserRole.User, null));

        var bytes = new byte[] { 1, 2, 3 };
        await using var stream = new MemoryStream(bytes);
        var file = new FormFile(stream, 0, bytes.Length, "file", "avatar.png") { Headers = new HeaderDictionary(), ContentType = "image/png" };

        _ = await controller.UploadProfileImage(file, CancellationToken.None);

        var fanout = Assert.Single(activityRepo.Outbound);
        Assert.Equal("ProfileUpdateFanout", fanout.Type);
        Assert.Null(fanout.DestinationInbox);
    }

    [Fact]
    public async Task Activity_ReturnsUnauthorized_WhenNotAuthenticated()
    {
        var controller = BuildController(authUser: null, db: TestInbox.NewDb());

        Assert.IsType<UnauthorizedResult>(await controller.Activity(10, CancellationToken.None));
    }

    [Fact]
    public async Task Activity_ListsFollowsAndResponsesToOwnPosts_NewestFirst()
    {
        var db = TestInbox.NewDb();
        var now = DateTimeOffset.UtcNow;
        var alice = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "alice@example.com" };
        var bob = new LocalUser { Id = Guid.NewGuid(), Username = "bob", Email = "bob@example.com", DisplayName = "Bob" };
        var carol = new LocalUser { Id = Guid.NewGuid(), Username = "carol", Email = "carol@example.com" };
        var post = new ImagePost { OwnerId = alice.Id, Caption = "Sunset over the hills" };
        var carolsPost = new ImagePost { OwnerId = carol.Id, Caption = "Not alice's" };
        db.LocalUsers.AddRange(alice, bob, carol);
        db.ImagePosts.AddRange(post, carolsPost);
        db.RemoteActors.Add(new RemoteActor { Uri = "https://social.example/users/x1", Username = "fox", Domain = "social.example", DisplayName = "Fox", Inbox = "https://social.example/inbox" });
        db.FollowRequests.AddRange(
            new FollowRequest { ActivityId = "https://gallery.example/activities/1", LocalUserId = alice.Id, FollowerUserId = bob.Id, RemoteActorId = "https://gallery.example/users/bob", Approved = true, CreatedUtc = now.AddMinutes(-5) },
            new FollowRequest { ActivityId = "https://gallery.example/activities/2", LocalUserId = alice.Id, RemoteActorId = "https://social.example/users/x1", CreatedUtc = now.AddMinutes(-1) },
            new FollowRequest { ActivityId = "https://gallery.example/activities/3", LocalUserId = alice.Id, RemoteActorId = "https://spam.example/users/y", Rejected = true, CreatedUtc = now });
        db.LikeActivities.AddRange(
            new LikeActivity { ActivityId = "https://gallery.example/activities/4", PostId = post.Id, RemoteActorId = "https://social.example/users/x1", CreatedUtc = now.AddMinutes(-2) },
            new LikeActivity { ActivityId = "https://gallery.example/activities/5", PostId = post.Id, LocalUserId = alice.Id, CreatedUtc = now },
            new LikeActivity { ActivityId = "https://gallery.example/activities/6", PostId = carolsPost.Id, LocalUserId = bob.Id, CreatedUtc = now });
        db.AnnounceActivities.Add(new AnnounceActivity { ActivityId = "https://gallery.example/activities/7", PostId = post.Id, LocalUserId = bob.Id, CreatedUtc = now.AddMinutes(-3) });
        db.Comments.AddRange(
            new Comment { Uri = "https://gallery.example/comments/9", PostId = post.Id, LocalUserId = bob.Id, Content = "Lovely light", CreatedUtc = now.AddMinutes(-4) },
            new Comment { Uri = "https://gallery.example/comments/10", PostId = post.Id, LocalUserId = alice.Id, Content = "Thanks!", CreatedUtc = now });
        await db.SaveChangesAsync();
        var controller = BuildController(userRepo: new FakeUserRepository(alice), authUser: AuthFor(alice), db: db);

        var rows = System.Text.Json.JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await controller.Activity(10, CancellationToken.None)).Value).EnumerateArray().ToList();

        // Alice's own like and comment, the rejected follow and the like of carol's post are left out.
        Assert.Equal(["followRequest", "like", "boost", "comment", "follow"], rows.Select(r => r.GetProperty("kind").GetString()));
        Assert.Equal("@fox@social.example", rows[0].GetProperty("account").GetProperty("Handle").GetString());
        Assert.Equal("Fox", rows[1].GetProperty("account").GetProperty("DisplayName").GetString());
        Assert.Equal(post.Id, rows[1].GetProperty("post").GetProperty("id").GetGuid());
        Assert.Equal("Sunset over the hills", rows[1].GetProperty("post").GetProperty("caption").GetString());
        Assert.Equal("/@bob", rows[2].GetProperty("account").GetProperty("ProfileUrl").GetString());
        Assert.Equal("Lovely light", rows[3].GetProperty("comment").GetProperty("text").GetString());
        Assert.Equal("Bob", rows[4].GetProperty("account").GetProperty("DisplayName").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, rows[4].GetProperty("post").ValueKind);
    }

    [Fact]
    public async Task Activity_HidesCommentTextBehindAWarning_AndKeepsToTheLimit()
    {
        var db = TestInbox.NewDb();
        var now = DateTimeOffset.UtcNow;
        var alice = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "alice@example.com" };
        var post = new ImagePost { OwnerId = alice.Id };
        db.LocalUsers.Add(alice);
        db.ImagePosts.Add(post);
        db.Comments.Add(new Comment { Uri = "https://gallery.example/comments/11", PostId = post.Id, RemoteActorId = "https://unknown.example/users/z", Content = "Spoiler", ContentWarning = "plot", CreatedUtc = now });
        for (var i = 1; i <= 5; i++)
        {
            db.LikeActivities.Add(new LikeActivity { ActivityId = $"https://gallery.example/likes/{i}", PostId = post.Id, RemoteActorId = $"https://unknown.example/users/{i}", CreatedUtc = now.AddMinutes(-i) });
        }
        await db.SaveChangesAsync();
        var controller = BuildController(userRepo: new FakeUserRepository(alice), authUser: AuthFor(alice), db: db);

        var rows = System.Text.Json.JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await controller.Activity(3, CancellationToken.None)).Value).EnumerateArray().ToList();

        Assert.Equal(3, rows.Count);
        var comment = rows[0].GetProperty("comment");
        Assert.Equal(System.Text.Json.JsonValueKind.Null, comment.GetProperty("text").ValueKind);
        Assert.Equal("plot", comment.GetProperty("ContentWarning").GetString());
        // Never stored: named from the URI.
        Assert.Equal("@z@unknown.example", rows[0].GetProperty("account").GetProperty("Handle").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, rows[0].GetProperty("post").GetProperty("caption").ValueKind);
    }

    [Fact]
    public async Task Update_LinksAccountsTheBioMentions_AndTellsFollowersOnlyOfChanges()
    {
        var db = TestInbox.NewDb();
        db.LocalUsers.Add(new LocalUser { Username = "Bob" });
        await db.SaveChangesAsync();
        var user = new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "alice@example.com", Summary = "With @bob, @carol@remote.example and @nobody" };
        var activities = new FakeActivityRepository();
        var urls = new PublicUrls(Microsoft.Extensions.Options.Options.Create(new Studiofed.Web.Options.FederationOptions()));
        var controller = BuildController(
            new FakeUserRepository(user),
            activityRepo: activities,
            authUser: new AuthUser(user.Id, "alice", null, UserRole.User, null),
            mentions: new Mentions(db, new StubRemoteActors(), urls, NullLogger<Mentions>.Instance));

        // Saved unchanged, as a bio from before mentions were looked up would be.
        Assert.IsType<OkObjectResult>(await controller.Update(new UpdateProfileRequest(Summary: user.Summary), CancellationToken.None));

        var actor = System.Text.Json.JsonSerializer.SerializeToElement(new ActivityPubService().BuildActor(controller.Request, user));
        Assert.Equal(
            "<p>With <span class=\"h-card\" translate=\"no\"><a href=\"https://gallery.example/@Bob\" class=\"u-url mention\">@<span>Bob@gallery.example</span></a></span>, "
            + "<span class=\"h-card\" translate=\"no\"><a href=\"https://remote.example/users/carol\" class=\"u-url mention\">@<span>carol@remote.example</span></a></span> and @nobody</p>",
            actor.GetProperty("summary").GetString());
        Assert.Single(activities.Outbound);

        await controller.Update(new UpdateProfileRequest(Summary: user.Summary), CancellationToken.None);
        Assert.Single(activities.Outbound);
    }

    private static ApiProfileController BuildController(
        IUserRepository? userRepo = null,
        IFollowRequestRepository? followRepo = null,
        IActivityRepository? activityRepo = null,
        IMediaStorage? mediaStorage = null,
        AuthUser? authUser = null,
        IImageProcessor? imageProcessor = null,
        Studiofed.Web.Data.AppDbContext? db = null,
        IMentions? mentions = null)
    {
        var controller = new ApiProfileController(
            new FakeAuthService(authUser),
            userRepo ?? new FakeUserRepository(new LocalUser { Id = Guid.NewGuid(), Username = "alice", Email = "alice@example.com" }),
            followRepo ?? new FakeFollowRequestRepository(),
            mediaStorage ?? new FakeMediaStorage(),
            new ActivityPubService(),
            activityRepo ?? new FakeActivityRepository(),
            NullLogger<ApiProfileController>.Instance,
            imageProcessor,
            db,
            mentions);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("gallery.example");
        controller.HttpContext.Request.Headers.Authorization = "Bearer token";
        return controller;
    }

    private sealed class FakeAuthService(AuthUser? authUser) : IAuthService
    {
        public Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default)
            => Task.FromResult(new AuthResult(false, "not implemented", null, null));

        public Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default)
            => Task.FromResult(authUser);

        public Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);

        public Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    private sealed class FakeUserRepository(LocalUser user) : IUserRepository
    {
        public LocalUser User { get; } = user;
        public LocalUser? EmailLookupOverride { get; set; }

        public Task<LocalUser?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult<LocalUser?>(User.Id == id ? User : null);

        public Task<LocalUser?> FindByUsernameAsync(string username, CancellationToken cancellationToken = default)
            => Task.FromResult<LocalUser?>(string.Equals(User.Username, username, StringComparison.Ordinal) ? User : null);

        public Task<LocalUser?> FindByEmailAsync(string email, CancellationToken cancellationToken = default)
            => Task.FromResult<LocalUser?>(EmailLookupOverride ?? (string.Equals(User.Email, email, StringComparison.OrdinalIgnoreCase) ? User : null));

        public Task<LocalUser> CreateAsync(LocalUser user, CancellationToken cancellationToken = default)
            => Task.FromResult(user);

        public Task<LocalUser> UpdateAsync(LocalUser user, CancellationToken cancellationToken = default)
        {
            User.Email = user.Email;
            User.IconUrl = user.IconUrl;
            return Task.FromResult(User);
        }
    }

    private sealed class FakeFollowRequestRepository : IFollowRequestRepository
    {
        public Task<IReadOnlyList<FollowRequest>> ListApprovedPageAsync(Guid localUserId, int skip, int take, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>([]);

        public Task<int> CountApprovedForUserAsync(Guid localUserId, CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        public IReadOnlyList<FollowRequest> PendingForUser { get; init; } = [];
        public IReadOnlyList<FollowRequest> ApprovedForUser { get; init; } = [];
        public FollowRequest? ApprovedRequest { get; set; }
        public List<Guid> ApprovedIds { get; } = [];

        public Task<FollowRequest> UpsertPendingAsync(FollowRequest request, Func<FollowRequest, bool, Task>? beforeSave = null, CancellationToken cancellationToken = default)
            => Task.FromResult(request);

        public Task<FollowRequest?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult<FollowRequest?>(null);

        public Task<IReadOnlyList<FollowRequest>> ListPendingAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>(new List<FollowRequest>());

        public Task<IReadOnlyList<FollowRequest>> ListPendingForUserAsync(Guid localUserId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult(PendingForUser.Take(limit).ToList() as IReadOnlyList<FollowRequest>);

        public async Task<FollowRequest?> DecideAsync(Guid id, Guid? localUserId, bool approve, string? reason, Func<FollowRequest, bool, Task> beforeSave, CancellationToken cancellationToken = default)
        {
            var match = ApprovedRequest?.Id == id && ApprovedRequest.LocalUserId == localUserId
                ? ApprovedRequest
                : PendingForUser.FirstOrDefault(x => x.Id == id && x.LocalUserId == localUserId);
            if (match is null || !approve)
            {
                return null;
            }

            match.Approved = true;
            ApprovedIds.Add(id);
            match.LocalUser ??= new LocalUser { Id = match.LocalUserId, Username = "alice" };
            await beforeSave(match, true);
            return match;
        }

        public Task<bool> RemoveByRemoteActorAsync(Guid localUserId, string remoteActorId, Func<FollowRequest, Task>? beforeSave = null, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<IReadOnlyList<FollowRequest>> ListApprovedForUserAsync(string username, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>(new List<FollowRequest>());

        public Task<IReadOnlyList<FollowRequest>> ListApprovedForUserAsync(Guid localUserId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult(ApprovedForUser.Take(limit).ToList() as IReadOnlyList<FollowRequest>);
    }

    private sealed class FakeMediaStorage : IMediaStorage
    {
        public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);

        public Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<string> SaveAsync(IFormFile file, CancellationToken cancellationToken = default)
            => Task.FromResult("images/profile-avatar.png");

        public Task SaveObjectAsync(string objectKey, byte[] content, string contentType, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<MediaObject?> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default)
            => Task.FromResult<MediaObject?>(null);
    }

    private sealed class FakeActivityRepository : IActivityRepository
    {
        public Task<bool> RemoveOutboundAsync(string activityId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public List<FederatedActivity> Outbound { get; } = [];
        public bool ThrowOnAddOutbound { get; init; }

        public void QueueInbound(FederatedActivity activity)
        {
        }

        public Task<FederatedActivity> AddOutboundAsync(FederatedActivity activity, CancellationToken cancellationToken = default)
        {
            if (ThrowOnAddOutbound)
            {
                throw new InvalidOperationException("simulated queue write failure");
            }

            Outbound.Add(activity);
            return Task.FromResult(activity);
        }

        public Task<FederatedActivity?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult<FederatedActivity?>(null);

        public Task<IReadOnlyList<FederatedActivity>> ListOutboxAsync(string username, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FederatedActivity>>(new List<FederatedActivity>());

        public Task<IReadOnlyList<FederatedActivity>> ListPendingOutboundAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FederatedActivity>>(new List<FederatedActivity>());

        public Task<IReadOnlyList<FederatedActivity>> ListRecentAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FederatedActivity>>(new List<FederatedActivity>());

        public Task MarkDeliveredAsync(Guid id, bool success, string? statusMessage, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<FederatedActivity>> ListReadyForRetryAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FederatedActivity>>(new List<FederatedActivity>());

        public Task ScheduleRetryAsync(Guid id, int attemptNumber, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task MarkAsDeadLetterAsync(Guid id, string reason, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> RequeueDeadLetterAsync(Guid id, bool resetAttempts = false, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }
}

