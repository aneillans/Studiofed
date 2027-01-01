using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

public sealed class MastodonApiTests
{
    // ---- timelines ----

    [Fact]
    public async Task Home_GivesStatuses_WithReblogsWrapped_AndALinkHeader()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        Follow(db, alice, bob);
        var own = AddPost(db, alice);
        own.CreatedUtc = DateTimeOffset.UtcNow.AddMinutes(-10);
        var bobs = AddPost(db, bob);
        bobs.CreatedUtc = DateTimeOffset.UtcNow.AddMinutes(-5);
        await db.SaveChangesAsync();
        var carolPost = AddRemotePost(db);
        await TestBoosts.For(db).BoostRemoteAsync(Request(), Viewer(bob), carolPost);

        var controller = Timelines(db, alice);
        var rows = JsonArray(await controller.Home(default));

        Assert.Equal(3, rows.Count);
        var reblog = rows[0];
        Assert.Equal("bob", reblog.GetProperty("account").GetProperty("username").GetString());
        Assert.Equal(carolPost.Id.ToString(), reblog.GetProperty("reblog").GetProperty("id").GetString());
        Assert.Equal("carol@remote.example", reblog.GetProperty("reblog").GetProperty("account").GetProperty("acct").GetString());
        Assert.Equal(bobs.Id.ToString(), rows[1].GetProperty("id").GetString());
        Assert.Equal(own.Id.ToString(), rows[2].GetProperty("id").GetString());
        Assert.Equal("image", rows[2].GetProperty("media_attachments")[0].GetProperty("type").GetString());
        Assert.StartsWith(Base + "/api/media/", rows[2].GetProperty("media_attachments")[0].GetProperty("url").GetString());
        Assert.Contains($"max_id={own.Id}", controller.Response.Headers.Link.ToString());
    }

    [Fact]
    public async Task Home_PagesWithMaxId_AndAnUnknownIdGivesNothing()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var older = AddPost(db, alice);
        older.CreatedUtc = DateTimeOffset.UtcNow.AddHours(-1);
        var newer = AddPost(db, alice);
        await db.SaveChangesAsync();

        var first = JsonArray(await Timelines(db, alice, "?limit=1").Home(default));
        Assert.Equal(newer.Id.ToString(), first.Single().GetProperty("id").GetString());
        var next = JsonArray(await Timelines(db, alice, $"?limit=1&max_id={newer.Id}").Home(default));
        Assert.Equal(older.Id.ToString(), next.Single().GetProperty("id").GetString());
        var newerOnly = JsonArray(await Timelines(db, alice, $"?since_id={older.Id}").Home(default));
        Assert.Equal(newer.Id.ToString(), newerOnly.Single().GetProperty("id").GetString());
        Assert.Empty(JsonArray(await Timelines(db, alice, $"?max_id={Guid.NewGuid()}").Home(default)));
    }

    [Fact]
    public async Task Home_NeedsSignIn()
    {
        var result = await Timelines(TestInbox.NewDb(), null).Home(default);
        Assert.Equal(StatusCodes.Status401Unauthorized, ((ObjectResult)result).StatusCode);
    }

    [Fact]
    public async Task Public_Local_LeavesOutOtherServers()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var local = AddPost(db, alice);
        AddRemotePost(db);

        Assert.Equal(2, JsonArray(await Timelines(db, null).Public(cancellationToken: default)).Count);
        var onlyLocal = JsonArray(await Timelines(db, null).Public(local: true, cancellationToken: default));
        Assert.Equal(local.Id.ToString(), onlyLocal.Single().GetProperty("id").GetString());
    }

    // ---- statuses ----

    [Fact]
    public async Task Status_FollowersOnlyPost_IsHiddenFromStrangers()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var post = AddPost(db, alice, PostVisibility.FollowersOnly);

        Assert.Equal(StatusCodes.Status404NotFound, ((ObjectResult)await Statuses(db, bob).Get(post.Id, default)).StatusCode);
        var own = Json(await Statuses(db, alice).Get(post.Id, default));
        Assert.Equal("private", own.GetProperty("visibility").GetString());
    }

    [Fact]
    public async Task Reply_IsACommentOnThePost_AndShowsInItsContext()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var post = AddPost(db, alice);

        var reply = Json(await Statuses(db, bob, new { status = "Lovely light", in_reply_to_id = post.Id.ToString(), spoiler_text = "" }).Create(default));

        Assert.Equal(post.Id.ToString(), reply.GetProperty("in_reply_to_id").GetString());
        Assert.Equal(alice.Id.ToString(), reply.GetProperty("in_reply_to_account_id").GetString());
        Assert.Contains("Lovely light", reply.GetProperty("content").GetString());
        var comment = await db.Comments.SingleAsync();
        Assert.Equal(post.Id, comment.PostId);

        var context = Json(await Statuses(db, alice).Context(post.Id, default));
        Assert.Equal(comment.Id.ToString(), context.GetProperty("descendants")[0].GetProperty("id").GetString());
        var parent = Json(await Statuses(db, alice).Context(comment.Id, default));
        Assert.Equal(post.Id.ToString(), parent.GetProperty("ancestors")[0].GetProperty("id").GetString());
        Assert.Equal(1, Json(await Statuses(db, alice).Get(post.Id, default)).GetProperty("replies_count").GetInt32());
    }

    [Fact]
    public async Task Context_LeavesOutBlockedAccounts_AndLimitedOnesForStrangers()
    {
        var db = TestInbox.NewDb();
        var (alice, bob) = (AddUser(db, "alice"), AddUser(db, "bob"));
        var post = AddPost(db, alice);
        Comment From(string actor) => new() { PostId = post.Id, RemoteActorId = actor, Uri = $"{actor}/notes/1", Content = actor };
        db.AddRange(From("https://a.example/users/limited"), From("https://a.example/users/blocked"), From("https://a.example/users/fine"));
        db.BlockedUsers.AddRange(
            new BlockedUser { RemoteActorId = "https://a.example/users/limited", ShadowSilence = true },
            new BlockedUser { RemoteActorId = "https://a.example/users/blocked" });
        await db.SaveChangesAsync();

        Assert.Equal(1, Json(await Statuses(db, bob).Context(post.Id, default)).GetProperty("descendants").GetArrayLength());
        Assert.Equal(2, Json(await Statuses(db, alice).Context(post.Id, default)).GetProperty("descendants").GetArrayLength());
    }

    [Fact]
    public async Task Reply_TakesItsVisibility_AndIsReadOnlyByItsAudience()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var carl = AddUser(db, "carl");
        var post = AddPost(db, alice);

        var direct = Json(await Statuses(db, bob, new { status = "Just you", in_reply_to_id = post.Id.ToString(), visibility = "direct" }).Create(default));
        var open = Json(await Statuses(db, bob, new { status = "Everyone", in_reply_to_id = post.Id.ToString() }).Create(default));

        Assert.Equal("direct", direct.GetProperty("visibility").GetString());
        Assert.Equal("public", open.GetProperty("visibility").GetString());
        Assert.Equal(PostVisibility.Private, (await db.Comments.SingleAsync(x => x.Id == Guid.Parse(direct.GetProperty("id").GetString()!))).Visibility);
        Assert.Equal(2, Json(await Statuses(db, alice).Context(post.Id, default)).GetProperty("descendants").GetArrayLength());
        var seenByCarl = Json(await Statuses(db, carl).Context(post.Id, default)).GetProperty("descendants");
        Assert.Equal([open.GetProperty("id").GetString()], seenByCarl.EnumerateArray().Select(x => x.GetProperty("id").GetString()));
        Assert.Equal(StatusCodes.Status404NotFound, ((ObjectResult)await Statuses(db, carl).Get(Guid.Parse(direct.GetProperty("id").GetString()!), default)).StatusCode);
        Assert.Equal(1, Json(await Statuses(db, carl).Get(post.Id, default)).GetProperty("replies_count").GetInt32());
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, ((ObjectResult)await Statuses(db, bob, new { status = "Hm", in_reply_to_id = post.Id.ToString(), visibility = "secret" }).Create(default)).StatusCode);
    }

    [Fact]
    public async Task Status_Scheduled_IsRefused_RatherThanPostedNow()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var post = AddPost(db, alice);

        var refused = (ObjectResult)await Statuses(db, alice, new { status = "Later", in_reply_to_id = post.Id.ToString(), scheduled_at = "2027-01-01T00:00:00Z" }).Create(default);

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, refused.StatusCode);
        Assert.Empty(db.Comments);
    }

    [Fact]
    public async Task Status_WithoutAReply_OrWithMedia_IsRefused()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var post = AddPost(db, alice);

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, ((ObjectResult)await Statuses(db, alice, new { status = "Hello" }).Create(default)).StatusCode);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, ((ObjectResult)await Statuses(db, alice, new { status = "Hi", in_reply_to_id = post.Id.ToString(), media_ids = new[] { "1" } }).Create(default)).StatusCode);
        Assert.Empty(db.Comments);
    }

    [Fact]
    public async Task Favourite_And_Unfavourite_ALocalPost()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var post = AddPost(db, alice);

        var liked = Json(await Statuses(db, bob).Favourite(post.Id, default));
        Assert.True(liked.GetProperty("favourited").GetBoolean());
        Assert.Equal(1, liked.GetProperty("favourites_count").GetInt32());

        var unliked = Json(await Statuses(db, bob).Unfavourite(post.Id, default));
        Assert.False(unliked.GetProperty("favourited").GetBoolean());
        Assert.Empty(db.LikeActivities);
    }

    [Fact]
    public async Task Reblog_AnswersWithTheReblog_AndFollowersOnlyPostsCantBeBoosted()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var post = AddPost(db, alice);
        var hidden = AddPost(db, alice, PostVisibility.FollowersOnly);
        Follow(db, bob, alice);

        var reblog = Json(await Statuses(db, bob).Reblog(post.Id, default));
        Assert.Equal(post.Id.ToString(), reblog.GetProperty("reblog").GetProperty("id").GetString());
        Assert.True(reblog.GetProperty("reblog").GetProperty("reblogged").GetBoolean());
        Assert.Equal("bob", reblog.GetProperty("account").GetProperty("username").GetString());
        Assert.Equal((await db.AnnounceActivities.SingleAsync()).Id.ToString(), reblog.GetProperty("id").GetString());

        var undone = Json(await Statuses(db, bob).Unreblog(post.Id, default));
        Assert.False(undone.GetProperty("reblogged").GetBoolean());
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, ((ObjectResult)await Statuses(db, bob).Reblog(hidden.Id, default)).StatusCode);
    }

    [Fact]
    public async Task Comments_CantBeFavourited_AndCanBeDeletedByTheirAuthor()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var post = AddPost(db, alice);
        var comment = await CommentsFor(db).AddAsync(Request(), Viewer(bob), post, "Nice");

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, ((ObjectResult)await Statuses(db, alice).Favourite(comment.Id, default)).StatusCode);
        Assert.Equal(StatusCodes.Status404NotFound, ((ObjectResult)await Statuses(db, AddUser(db, "eve")).Delete(comment.Id, default)).StatusCode);

        var deleted = Json(await Statuses(db, bob).Delete(comment.Id, default));
        Assert.Equal(comment.Id.ToString(), deleted.GetProperty("id").GetString());
        Assert.Empty(db.Comments);
    }

    // ---- posting photos and editing ----

    [Fact]
    public async Task UploadThenPost_MakesAPhotoPost_AndUsesUpTheUploads()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var media = new Media(db);

        var first = Json(await media.Controller(alice).Upload(Photo(), "First frame", default));
        Assert.Equal("image", first.GetProperty("type").GetString());
        Assert.Equal(640, first.GetProperty("meta").GetProperty("original").GetProperty("width").GetInt32());
        var secondId = Guid.Parse(Json(await media.Controller(alice).Upload(Photo(), null, default)).GetProperty("id").GetString()!);
        var described = Json(await media.Controller(alice, new { description = "Second frame" }).Update(secondId, default));
        Assert.Equal("Second frame", described.GetProperty("description").GetString());
        Assert.IsType<FileStreamResult>(await media.Controller(alice).PendingFile(secondId, default));

        var status = Json(await Statuses(db, alice, new
        {
            status = "Contact sheet #film",
            media_ids = new[] { first.GetProperty("id").GetString(), secondId.ToString() },
            visibility = "private",
            spoiler_text = "",
            sensitive = false
        }, media).Create(default));

        Assert.Equal("private", status.GetProperty("visibility").GetString());
        Assert.Equal(["First frame", "Second frame"], status.GetProperty("media_attachments").EnumerateArray().Select(x => x.GetProperty("description").GetString()));
        var post = await db.ImagePosts.Include(x => x.Media).SingleAsync();
        Assert.Equal("Contact sheet #film", post.Caption);
        Assert.Equal(PostVisibility.FollowersOnly, post.Visibility);
        Assert.Equal(["film"], post.Tags);
        Assert.Empty(db.PendingMedia);
        Assert.DoesNotContain(media.Storage.Objects.Keys, x => x.StartsWith(MediaUploads.KeyPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task PhotoPost_IsRefused_WithSomeoneElsesUpload()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var media = new Media(db);
        var bobs = Json(await media.Controller(bob).Upload(Photo(), null, default)).GetProperty("id").GetString();

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, ((ObjectResult)await Statuses(db, alice, new { status = "Mine now", media_ids = new[] { bobs } }, media).Create(default)).StatusCode);
        Assert.Empty(db.ImagePosts);
        Assert.Single(db.PendingMedia);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public async Task PhotoPost_NeedsNoCaption(string? text)
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var media = new Media(db);
        var own = Json(await media.Controller(alice).Upload(Photo(), null, default)).GetProperty("id").GetString();

        var status = Json(await Statuses(db, alice, new { status = text, media_ids = new[] { own } }, media).Create(default));

        Assert.Equal(string.Empty, status.GetProperty("content").GetString());
        Assert.Equal(string.Empty, (await db.ImagePosts.SingleAsync()).Caption);
    }

    [Fact]
    public async Task Edit_CanTakeTheCaptionAway()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var post = AddPost(db, alice);

        var edited = Json(await Statuses(db, alice, new { status = "" }).Edit(post.Id, default));

        Assert.Equal(string.Empty, edited.GetProperty("content").GetString());
        Assert.Equal(string.Empty, (await db.ImagePosts.AsNoTracking().SingleAsync()).Caption);
    }

    [Fact]
    public async Task Upload_IsRefused_WhenItIsntAnImage()
    {
        var db = TestInbox.NewDb();
        var media = new Media(db);
        var uploads = new MediaUploads(db, media.Storage, Microsoft.Extensions.Options.Options.Create(new PostOptions()), NullLogger<MediaUploads>.Instance, new FakeImageProcessor { Undecodable = true });
        var controller = new MastodonMediaController(new Viewers(AddUser(db, "alice")), uploads, media.Storage, new PublicUrls(InteractionKit.Options())) { ControllerContext = Context(string.Empty, null) };

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, ((ObjectResult)await controller.Upload(Photo(), null, default)).StatusCode);
        Assert.Empty(db.PendingMedia);
    }

    [Fact]
    public async Task Edit_ChangesCaptionWarningAndAltText_ButNotThePhotos()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var post = AddPost(db, alice);
        post.Caption = "Old #street";
        post.Tags = ["street", "bw"];
        await db.SaveChangesAsync();
        var mediaId = post.Media[0].Id.ToString();

        var edited = Json(await Statuses(db, alice, new
        {
            status = "New caption #film",
            spoiler_text = "Eye contact",
            media_ids = new[] { mediaId },
            media_attributes = new[] { new { id = mediaId, description = "A face" } }
        }).Edit(post.Id, default));

        Assert.Contains("New caption", edited.GetProperty("content").GetString());
        Assert.Equal("Eye contact", edited.GetProperty("spoiler_text").GetString());
        Assert.NotEqual(JsonValueKind.Null, edited.GetProperty("edited_at").ValueKind);
        var stored = await db.ImagePosts.Include(x => x.Media).AsNoTracking().SingleAsync();
        Assert.Equal("A face", stored.Media[0].AltText);
        Assert.Equal(["bw", "film"], stored.Tags.Order());

        var source = Json(await Statuses(db, alice).Source(post.Id, default));
        Assert.Equal("New caption #film", source.GetProperty("text").GetString());
        Assert.Single(JsonArray(await Statuses(db, alice).History(post.Id, default)));
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, ((ObjectResult)await Statuses(db, alice, new { status = "x", media_ids = Array.Empty<string>() }).Edit(post.Id, default)).StatusCode);
        Assert.Equal(StatusCodes.Status404NotFound, ((ObjectResult)await Statuses(db, AddUser(db, "bob"), new { status = "Hijacked" }).Edit(post.Id, default)).StatusCode);
    }

    [Fact]
    public async Task Edit_OfAComment_IsRefused()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var comment = await CommentsFor(db).AddAsync(Request(), Viewer(alice), AddPost(db, alice), "Note to self");

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, ((ObjectResult)await Statuses(db, alice, new { status = "Edited" }).Edit(comment.Id, default)).StatusCode);
    }

    // What update_credentials needs to run the website's profile code.
    private static ServiceProvider ProfileServices(AppDbContext db, LocalUser viewer, IMediaStorage? storage = null)
        => new ServiceCollection()
            .AddSingleton(db)
            .AddSingleton<IAuthService>(new Viewers(viewer))
            .AddSingleton<IUserRepository>(new PostgresUserRepository(db))
            .AddSingleton<IFollowRequestRepository>(new PostgresFollowRequestRepository(db))
            .AddSingleton<IMediaStorage>(storage ?? new WatermarkTests.MemoryStorage())
            .AddSingleton<IActivityPubService>(new ActivityPubService(InteractionKit.Options()))
            .AddSingleton<IActivityRepository>(new PostgresActivityRepository(db))
            .AddSingleton<Microsoft.Extensions.Logging.ILogger<ApiProfileController>>(NullLogger<ApiProfileController>.Instance)
            .BuildServiceProvider();

    [Fact]
    public async Task RemoteAccount_CarriesTheirHeader()
    {
        var db = TestInbox.NewDb();
        var actor = new RemoteActor { Uri = "https://remote.example/users/carol", Username = "carol", Domain = "remote.example", Inbox = "https://remote.example/inbox", HeaderUrl = "https://files.remote.example/carol-header.jpg" };
        db.RemoteActors.Add(actor);
        await db.SaveChangesAsync();

        var account = JsonSerializer.SerializeToElement(await Entities(db).AccountAsync(Request(), new AccountRef(null, actor, actor.Uri)));

        Assert.Equal("https://files.remote.example/carol-header.jpg", account.GetProperty("header").GetString());
    }

    [Fact]
    public async Task RemoteAccount_LinksTheMentionsInTheirBio()
    {
        var db = TestInbox.NewDb();
        var actor = new RemoteActor
        {
            Uri = "https://remote.example/users/carol",
            Username = "carol",
            Domain = "remote.example",
            Inbox = "https://remote.example/inbox",
            Summary = "Partner of @ann",
            SummaryMentions = [new PostMention("ann", "@ann@remote.example", "https://remote.example/users/ann", "https://remote.example/users/ann", null)]
        };
        db.RemoteActors.Add(actor);
        await db.SaveChangesAsync();

        var account = JsonSerializer.SerializeToElement(await Entities(db).AccountAsync(Request(), new AccountRef(null, actor, actor.Uri)));

        Assert.Contains("@<span>ann@remote.example</span></a>", account.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Lookup_FetchesUnknownRemoteAccounts_OnlyForSignedInPeople()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        db.RemoteActors.Add(new RemoteActor { Uri = "https://stored.example/users/carol", Username = "carol", Domain = "stored.example", Inbox = "https://stored.example/inbox" });
        await db.SaveChangesAsync();

        var anonymous = Accounts(db, null);
        Assert.Equal(StatusCodes.Status404NotFound, ((ObjectResult)await anonymous.Lookup("zed@elsewhere.example", default)).StatusCode);
        Assert.Equal("carol", Json(await Accounts(db, null).Lookup("@carol@stored.example", default)).GetProperty("username").GetString());
        Assert.Equal("alice", Json(await Accounts(db, null).Lookup("alice", default)).GetProperty("username").GetString());
        Assert.Equal(1, await db.RemoteActors.CountAsync());

        Assert.Equal("zed", Json(await Accounts(db, alice).Lookup("zed@elsewhere.example", default)).GetProperty("username").GetString());
    }

    [Fact]
    public async Task PendingFile_ServesOnlyWebImagesInline_AndNeverSniffed()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var media = new Media(db);
        var html = new PendingMedia { LocalUserId = alice.Id, ObjectKey = "pending/x.html", ContentType = "text/html", FileName = "x.html" };
        db.PendingMedia.Add(html);
        await db.SaveChangesAsync();
        media.Storage.Objects["pending/x.html"] = ("<script>alert(1)</script>"u8.ToArray(), "text/html");
        var controller = media.Controller(alice);

        var served = Assert.IsType<FileStreamResult>(await controller.PendingFile(html.Id, default));

        Assert.Equal("application/octet-stream", served.ContentType);
        Assert.Equal("x.html", served.FileDownloadName);
        Assert.Equal("nosniff", controller.Response.Headers.XContentTypeOptions.ToString());
    }

    [Fact]
    public async Task Header_IsServedToApps_AndCanBeRemoved()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        alice.ImageUrl = "abc.header.webp";
        await db.SaveChangesAsync();
        var storage = new WatermarkTests.MemoryStorage();
        storage.Objects["abc.header.webp"] = ([1], "image/webp");

        var account = Json(await Accounts(db, alice).VerifyCredentials(default));
        Assert.Contains("/api/users/alice/header?v=", account.GetProperty("header").GetString());

        var removed = Json(await Accounts(db, alice).RemoveHeader(ProfileServices(db, alice, storage), default));

        Assert.Contains(MastodonInstance.DefaultIconPath, removed.GetProperty("header").GetString());
        Assert.Null((await db.LocalUsers.AsNoTracking().SingleAsync(x => x.Id == alice.Id)).ImageUrl);
        Assert.Empty(storage.Objects);
    }

    [Fact]
    public async Task UpdateCredentials_ChangesTheProfile_AsTheWebsiteDoes()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var services = ProfileServices(db, alice);

        var account = Json(await Accounts(db, alice, json: new { display_name = "Alice A.", note = "Medium format", locked = true, source = new { sensitive = true } }).UpdateCredentials(services, default));

        Assert.Equal("Alice A.", account.GetProperty("display_name").GetString());
        Assert.True(account.GetProperty("locked").GetBoolean());
        Assert.Equal("Medium format", account.GetProperty("source").GetProperty("note").GetString());
        Assert.True(account.GetProperty("source").GetProperty("sensitive").GetBoolean());
        var stored = await db.LocalUsers.AsNoTracking().SingleAsync(x => x.Id == alice.Id);
        Assert.False(stored.AutoApproveFollows);
    }

    [Fact]
    public async Task UpdateCredentials_WithABadPicture_ChangesNothing()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var storage = new WatermarkTests.MemoryStorage();
        var services = ProfileServices(db, alice, storage);
        var controller = Accounts(db, alice);
        controller.ControllerContext = FormContext(
            new() { ["display_name"] = "Changed" },
            Picture("avatar", "image/png"),
            Picture("header", "text/plain"));

        var refused = (ObjectResult)await controller.UpdateCredentials(services, default);

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, refused.StatusCode);
        var stored = await db.LocalUsers.AsNoTracking().SingleAsync(x => x.Id == alice.Id);
        Assert.NotEqual("Changed", stored.DisplayName);
        Assert.Null(stored.IconUrl);
        Assert.Empty(storage.Objects);
        Assert.Empty(db.FederatedActivities);
    }

    [Fact]
    public async Task UpdateCredentials_SetsTheTextAndBothPictures()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var storage = new WatermarkTests.MemoryStorage();
        var controller = Accounts(db, alice);
        controller.ControllerContext = FormContext(new() { ["display_name"] = "Changed" }, Picture("avatar", "image/png"), Picture("header", "image/png"));

        var account = Json(await controller.UpdateCredentials(ProfileServices(db, alice, storage), default));

        Assert.Equal("Changed", account.GetProperty("display_name").GetString());
        var stored = await db.LocalUsers.AsNoTracking().SingleAsync(x => x.Id == alice.Id);
        Assert.Equal("Changed", stored.DisplayName);
        Assert.NotNull(stored.IconUrl);
        Assert.NotNull(stored.ImageUrl);
        Assert.Equal(2, storage.Objects.Count);
    }

    private static IFormFile Picture(string name, string contentType)
    {
        byte[] bytes = [1, 2, 3];
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, name, $"{name}.png") { Headers = new HeaderDictionary(), ContentType = contentType };
    }

    private static ControllerContext FormContext(Dictionary<string, Microsoft.Extensions.Primitives.StringValues> fields, params IFormFile[] files)
    {
        var context = Context("", null);
        var request = context.HttpContext.Request;
        request.ContentType = "multipart/form-data; boundary=x";
        var formFiles = new FormFileCollection();
        formFiles.AddRange(files);
        context.HttpContext.Features.Set<Microsoft.AspNetCore.Http.Features.IFormFeature>(new Microsoft.AspNetCore.Http.Features.FormFeature(new FormCollection(fields, formFiles)));
        return context;
    }

    // ---- accounts ----

    [Fact]
    public async Task VerifyCredentials_GivesTheAccountWithItsSource()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        alice.Summary = "Shoots film";
        alice.MarkSensitiveByDefault = true;
        await db.SaveChangesAsync();
        AddPost(db, alice);
        AddPost(db, alice, PostVisibility.Private);

        var account = Json(await Accounts(db, alice).VerifyCredentials(default));

        Assert.Equal(alice.Id.ToString(), account.GetProperty("id").GetString());
        Assert.Equal("alice", account.GetProperty("acct").GetString());
        Assert.Equal(1, account.GetProperty("statuses_count").GetInt32());
        Assert.Equal("Shoots film", account.GetProperty("source").GetProperty("note").GetString());
        Assert.True(account.GetProperty("source").GetProperty("sensitive").GetBoolean());
        Assert.StartsWith(Base, account.GetProperty("avatar").GetString());
    }

    [Fact]
    public async Task Follow_ByAccountId_GivesTheRelationship()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");

        var relationship = Json(await Accounts(db, alice).Follow(bob.Id, default));
        Assert.True(relationship.GetProperty("following").GetBoolean());
        Assert.Equal(bob.Id.ToString(), relationship.GetProperty("id").GetString());

        var reverse = Json(await Accounts(db, bob, $"?id[]={alice.Id}").Relationships(default));
        Assert.True(reverse[0].GetProperty("followed_by").GetBoolean());
        Assert.False(reverse[0].GetProperty("following").GetBoolean());

        var unfollowed = Json(await Accounts(db, alice).Unfollow(bob.Id, default));
        Assert.False(unfollowed.GetProperty("following").GetBoolean());
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, ((ObjectResult)await Accounts(db, alice).Follow(alice.Id, default)).StatusCode);
    }

    [Fact]
    public async Task ARemoteAccount_IsFoundByTheIdsOfRowsMergedIntoIts()
    {
        const string current = "https://remote.example/ap/carol";
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var rows = new[] { "first", "second", current }
            .Select(x => new RemoteActor { Uri = x, Username = "carol", Domain = "remote.example", Inbox = "https://remote.example/inbox" }).ToArray();
        db.AddRange(rows);
        db.RemotePosts.Add(new RemotePost { RemoteActorId = rows[2].Id, Uri = "https://remote.example/notes/1", Media = [new RemotePostMedia { Url = "https://remote.example/a.jpg" }] });
        db.RemoteFollows.Add(new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = rows[2].Id, State = RemoteFollowState.Accepted, FollowActivityId = "https://studiofed.example/follows/1" });
        await db.SaveChangesAsync();

        // The newest row goes into the second, and that into the first.
        foreach (var (old, uri) in new[] { ("second", current), ("first", current) })
        {
            await RemoteActorIds.MoveAsync(db, old, new RemoteActor { Uri = uri, Username = "carol", Domain = "remote.example", Inbox = "https://remote.example/inbox" },
                new ActivityPubService(InteractionKit.Options()), null, []);
            db.ChangeTracker.Clear();
        }

        var kept = Assert.Single(db.RemoteActors).Id;
        Assert.Equal(rows[0].Id, kept);
        foreach (var id in rows.Select(x => x.Id))
        {
            Assert.Equal(kept.ToString(), Json(await Accounts(db, alice).Get(id, default)).GetProperty("id").GetString());
            Assert.Single(JsonArray(await Accounts(db, alice).Statuses(id, cancellationToken: default)));
            // An app matches the answer by the id it asked for.
            var relationship = Json(await Accounts(db, alice, $"?id[]={id}").Relationships(default))[0];
            Assert.Equal(id.ToString(), relationship.GetProperty("id").GetString());
            Assert.True(relationship.GetProperty("following").GetBoolean());
        }

        // They go with the account.
        await RemoteActors.RemoveAsync(db, await db.RemoteActors.SingleAsync());
        Assert.Equal(StatusCodes.Status404NotFound, ((ObjectResult)await Accounts(db, alice).Get(rows[2].Id, default)).StatusCode);
    }

    [Fact]
    public async Task AccountStatuses_ForLocalAndRemoteAccounts_AndPinnedIsEmpty()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var post = AddPost(db, alice);
        AddPost(db, alice, PostVisibility.Private);
        var remote = AddRemotePost(db);

        var local = JsonArray(await Accounts(db, null).Statuses(alice.Id, cancellationToken: default));
        Assert.Equal(post.Id.ToString(), local.Single().GetProperty("id").GetString());
        Assert.Empty(JsonArray(await Accounts(db, null).Statuses(alice.Id, pinned: true, cancellationToken: default)));

        var carol = Json(await Accounts(db, null).Get(remote.RemoteActorId, default));
        Assert.Equal("carol@remote.example", carol.GetProperty("acct").GetString());
        var carols = JsonArray(await Accounts(db, null).Statuses(remote.RemoteActorId, cancellationToken: default));
        Assert.Equal(remote.Id.ToString(), carols.Single().GetProperty("id").GetString());
    }

    [Fact]
    public async Task RemoteStatus_LinksTheMentionsItsTagsNamed()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var remote = AddRemotePost(db);
        remote.Content = "With @ann";
        remote.Mentions = [new PostMention("ann", "@ann@remote.example", "https://remote.example/users/ann", "https://remote.example/users/ann", null)];
        await db.SaveChangesAsync();

        var status = Json(await Statuses(db, alice).Get(remote.Id, default));

        Assert.Contains("<a href=\"https://remote.example/users/ann\" class=\"u-url mention\">@<span>ann@remote.example</span></a>", status.GetProperty("content").GetString());
        var mention = status.GetProperty("mentions").EnumerateArray().Single();
        Assert.Equal(("ann", "ann@remote.example"), (mention.GetProperty("username").GetString(), mention.GetProperty("acct").GetString()));
    }

    [Fact]
    public async Task Followers_AreGivenOnlyForTheCallersOwnAccount()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        Follow(db, bob, alice);
        AddRemoteFollower(db, alice, Carol);
        AddCarol(db);

        var own = JsonArray(await Accounts(db, alice).Followers(alice.Id, default));
        Assert.Equal(["bob", "carol"], own.Select(x => x.GetProperty("username").GetString()).Order());
        Assert.Empty(JsonArray(await Accounts(db, bob).Followers(alice.Id, default)));
    }

    [Fact]
    public async Task FollowRequest_CanBeAuthorized_ByTheRequestersAccountId()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var carol = AddCarol(db);
        AddRemoteFollower(db, alice, Carol, approved: false);

        var pending = JsonArray(await Accounts(db, alice).FollowRequests(default));
        Assert.Equal(carol.Id.ToString(), pending.Single().GetProperty("id").GetString());

        var relationship = Json(await Accounts(db, alice).Authorize(carol.Id, default));
        Assert.True(relationship.GetProperty("followed_by").GetBoolean());
        Assert.True((await db.FollowRequests.SingleAsync()).Approved);
        Assert.Contains(db.FederatedActivities, x => x.Type == "Accept");
    }

    // ---- notifications ----

    [Fact]
    public async Task Notifications_AreFollowsLikesBoostsAndComments_FilteredByType()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var post = AddPost(db, alice);
        Follow(db, bob, alice);
        await TestLikes.For(db).LikeAsync(post.Id, bob.Id);
        await TestBoosts.For(db).BoostAsync(Request(), Viewer(bob), post);
        await CommentsFor(db).AddAsync(Request(), Viewer(bob), post, "Great shot");
        await TestLikes.For(db).LikeAsync(post.Id, alice.Id);

        var all = JsonArray(await Notifications(db, alice).List(default));
        Assert.Equal(["favourite", "follow", "mention", "reblog"], all.Select(x => x.GetProperty("type").GetString()).Order());
        Assert.All(all, x => Assert.Equal("bob", x.GetProperty("account").GetProperty("username").GetString()));
        var mention = all.Single(x => x.GetProperty("type").GetString() == "mention");
        Assert.Equal(post.Id.ToString(), mention.GetProperty("status").GetProperty("in_reply_to_id").GetString());

        var mentions = JsonArray(await Notifications(db, alice, "?types[]=mention").List(default));
        Assert.Equal("mention", mentions.Single().GetProperty("type").GetString());
        var single = Json(await Notifications(db, alice).Get(Guid.Parse(mention.GetProperty("id").GetString()!), default));
        Assert.Equal("mention", single.GetProperty("type").GetString());
    }

    // ---- search ----

    [Fact]
    public async Task Search_FindsAccountsHashtagsAndPostsByUrl()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var post = AddPost(db, alice);
        AddCarol(db);

        var byName = Json(await Search(db, alice).Search("al", cancellationToken: default));
        Assert.Equal("alice", byName.GetProperty("accounts")[0].GetProperty("username").GetString());
        Assert.Equal("al", byName.GetProperty("hashtags")[0].GetProperty("name").GetString());

        var remote = Json(await Search(db, alice).Search("@carol@remote.example", type: "accounts", cancellationToken: default));
        Assert.Equal("carol@remote.example", remote.GetProperty("accounts")[0].GetProperty("acct").GetString());

        var byUrl = Json(await Search(db, alice).Search($"{Base}/photo/{post.Id}", cancellationToken: default));
        Assert.Equal(post.Id.ToString(), byUrl.GetProperty("statuses")[0].GetProperty("id").GetString());
    }

    // ---- helpers ----

    private static void Follow(AppDbContext db, LocalUser follower, LocalUser followed)
    {
        db.FollowRequests.Add(new FollowRequest
        {
            LocalUserId = followed.Id,
            FollowerUserId = follower.Id,
            RemoteActorId = $"{Base}/users/{follower.Username}",
            ActivityId = $"follow:{Guid.NewGuid():N}",
            Approved = true,
            ApprovedUtc = DateTimeOffset.UtcNow
        });
        db.SaveChanges();
    }

    private static MastodonEntities Entities(AppDbContext db) => new(db, new PublicUrls(InteractionKit.Options()), TestLikes.For(db), TestBoosts.For(db));

    private static MastodonLookup Lookup(AppDbContext db) => new(db, new PostgresImageRepository(db), FollowsFor(db));

    private static ControllerContext Context(string query, object? json)
    {
        var context = InteractionKit.Context();
        context.HttpContext.Request.Path = "/api/v1/test";
        context.HttpContext.Request.QueryString = new QueryString(query);
        if (json is not null)
        {
            context.HttpContext.Request.ContentType = "application/json";
            context.HttpContext.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(json));
        }

        return context;
    }

    private static MastodonTimelinesController Timelines(AppDbContext db, LocalUser? viewer, string query = "")
        => new(db, new PostgresImageRepository(db), new Viewers(viewer), TestBoosts.For(db), Entities(db), Lookup(db), new PublicUrls(InteractionKit.Options()), InteractionKit.Options())
        {
            ControllerContext = Context(query, null)
        };

    internal static MastodonStatusesController Statuses(AppDbContext db, LocalUser? viewer, object? json = null, Media? media = null)
    {
        media ??= new Media(db);
        return new(
            db,
            new Viewers(viewer),
            TestLikes.For(db),
            TestBoosts.For(db),
            CommentsFor(db),
            media.Posting,
            new PostgresImageRepository(db),
            media.Uploads,
            new SubmissionKeys(db),
            Microsoft.Extensions.Options.Options.Create(new PostOptions()),
            Entities(db),
            Lookup(db),
            new PublicUrls(InteractionKit.Options()),
            InteractionKit.Options())
        {
            ControllerContext = Context(string.Empty, json)
        };
    }

    /// <summary>Storage, an image processor, uploads and posting over <paramref name="db"/>.</summary>
    internal sealed class Media
    {
        public Media(AppDbContext db, WatermarkTests.MemoryStorage? storage = null, bool damaged = false)
        {
            Processor = new() { Dimensions = (640, 480), ContentType = "image/jpeg", Damaged = damaged };
            Storage = storage ?? new WatermarkTests.MemoryStorage();
            Uploads = new MediaUploads(db, Storage, Microsoft.Extensions.Options.Options.Create(new PostOptions()), NullLogger<MediaUploads>.Instance, Processor);
            Posting = new ImagePostingService(
                Storage,
                new PostgresImageRepository(db),
                new PostgresActivityRepository(db),
                new ActivityPubService(InteractionKit.Options()),
                new PostgresUserRepository(db),
                new PostgresFollowRequestRepository(db),
                new WatermarkTests.NoRelays(),
                Processor,
                new FixedMetadataReader(PhotoExif.Empty),
                new RecordingRenditionQueue(),
                NullLogger<ImagePostingService>.Instance,
                new PostgresAnnounceActivityRepository(db),
                new NoMentions());
        }

        public WatermarkTests.MemoryStorage Storage { get; }
        public FakeImageProcessor Processor { get; }
        public MediaUploads Uploads { get; }
        public ImagePostingService Posting { get; }

        public MastodonMediaController Controller(LocalUser viewer, object? json = null)
            => new(new Viewers(viewer), Uploads, Storage, new PublicUrls(InteractionKit.Options())) { ControllerContext = Context(string.Empty, json) };
    }

    internal static IFormFile Photo()
    {
        var bytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3 };
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", "photo.jpg") { Headers = new HeaderDictionary(), ContentType = "image/jpeg" };
    }

    private static MastodonAccountsController Accounts(AppDbContext db, LocalUser? viewer, string query = "", object? json = null)
        => new(
            db,
            new Viewers(viewer),
            new PostgresImageRepository(db),
            FollowsFor(db),
            TestBoosts.For(db),
            new PostgresFollowRequestRepository(db),
            new ActivityPubService(InteractionKit.Options()),
            new PostgresActivityRepository(db),
            Entities(db),
            Lookup(db),
            new PublicUrls(InteractionKit.Options()),
            InteractionKit.Options())
        {
            ControllerContext = Context(query, json)
        };

    private static MastodonNotificationsController Notifications(AppDbContext db, LocalUser viewer, string query = "")
        => new(db, new Viewers(viewer), Entities(db), Lookup(db), new PublicUrls(InteractionKit.Options()))
        {
            ControllerContext = Context(query, null)
        };

    private static MastodonSearchController Search(AppDbContext db, LocalUser? viewer)
        => new(db, new Viewers(viewer), FollowsFor(db), new PostgresImageRepository(db), Entities(db), Lookup(db), new PublicUrls(InteractionKit.Options()), InteractionKit.Options())
        {
            ControllerContext = Context(string.Empty, null)
        };
}
