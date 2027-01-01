using System.Text.Json;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

/// <summary>Repeating a request that makes a post or comment, with an Idempotency-Key.</summary>
public sealed class SubmissionKeysTests
{
    // ---- POST /api/images ----

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task Upload_NeedsNoCaption_AndSendsAValidNote(string? caption)
    {
        var host = new Kit();
        var alice = host.User("alice");

        var (result, _) = await host.UploadAsync(alice, null, caption);

        Assert.Equal(string.Empty, Json(Assert.IsType<CreatedAtActionResult>(result)).GetProperty("caption").GetString());
        await using var db = host.NewContext();
        var post = await db.ImagePosts.Include(x => x.Owner).Include(x => x.Media).SingleAsync();
        Assert.Equal(string.Empty, post.Caption);
        var note = JsonSerializer.SerializeToElement(new ActivityPubService(InteractionKit.Options()).BuildImageObject(Request(), post, 0, 0, 0));
        Assert.Equal(string.Empty, note.GetProperty("content").GetString());
        Assert.Equal(1, note.GetProperty("attachment").GetArrayLength());
    }

    [Fact]
    public async Task Upload_SentAgainWithItsKey_AnswersWithTheFirstPost()
    {
        var kit = new Kit();
        var alice = kit.User("alice");

        var first = await kit.UploadAsync(alice, "k1", "First");
        var again = await kit.UploadAsync(alice, "k1", "Changed since");

        Assert.Equal(IdOf(first.Result), IdOf(again.Result));
        Assert.False(first.Replayed);
        Assert.True(again.Replayed);
        await using var db = kit.NewContext();
        Assert.Equal("First", (await db.ImagePosts.SingleAsync()).Caption);
        Assert.Single(kit.Storage.Objects);
        Assert.Single(db.FederatedActivities.Where(x => x.Type == "Create"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Upload_WithoutAKey_MakesAPostEachTime(string? key)
    {
        var kit = new Kit();
        var alice = kit.User("alice");

        await kit.UploadAsync(alice, key);
        var again = await kit.UploadAsync(alice, key);

        Assert.False(again.Replayed);
        await using var db = kit.NewContext();
        Assert.Equal(2, db.ImagePosts.Count());
        Assert.Empty(db.SubmissionKeys);
    }

    [Fact]
    public async Task Upload_WithAnotherKey_OrFromAnotherAccount_MakesItsOwnPost()
    {
        var kit = new Kit();
        var (alice, bob) = (kit.User("alice"), kit.User("bob"));

        var ids = new[]
        {
            IdOf((await kit.UploadAsync(alice, "k1")).Result),
            IdOf((await kit.UploadAsync(alice, "k2")).Result),
            IdOf((await kit.UploadAsync(bob, "k1")).Result)
        };

        Assert.Equal(3, ids.Distinct().Count());
        await using var db = kit.NewContext();
        Assert.Equal(3, db.ImagePosts.Count());
    }

    [Fact]
    public async Task Upload_WithTheSameKeyAtTheSameTime_MakesOnePost_AndLeavesNoFilesBehind()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        Guid winner = default;
        // The other request saves between this one's check and its save.
        kit.Race.Other = async () => winner = IdOf((await kit.UploadAsync(alice, "k1", "Winner")).Result);

        var (result, replayed) = await kit.UploadAsync(alice, "k1", "Loser");

        Assert.Equal(winner, IdOf(result));
        Assert.True(replayed);
        await using var db = kit.NewContext();
        Assert.Equal("Winner", (await db.ImagePosts.Include(x => x.Media).SingleAsync()).Caption);
        Assert.Equal([(await db.PostMedia.SingleAsync()).ObjectKey], kit.Storage.Objects.Keys);
        Assert.Single(db.FederatedActivities.Where(x => x.Type == "Create"));
    }

    [Fact]
    public async Task Upload_AfterItsPostWasDeleted_IsGone_AndDoesntBringItBack()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var id = IdOf((await kit.UploadAsync(alice, "k1")).Result);
        await using (var db = kit.NewContext())
        {
            await new PostgresImageRepository(db).DeleteAsync(id);
        }

        var (result, replayed) = await kit.UploadAsync(alice, "k1");

        Assert.Equal(StatusCodes.Status410Gone, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.False(replayed);
        await using var after = kit.NewContext();
        Assert.Empty(after.ImagePosts);
    }

    [Fact]
    public async Task Upload_ThatWasRefusedOrFailed_CanUseItsKeyAgain()
    {
        var kit = new Kit();
        var alice = kit.User("alice");

        Assert.IsType<ObjectResult>((await kit.UploadAsync(alice, "k1", caption: new string('a', PostLimits.MaxCaptionLength + 1))).Result);
        kit.Race.Fail = new DbUpdateException("No room.");
        await Assert.ThrowsAsync<DbUpdateException>(() => kit.UploadAsync(alice, "k1"));
        Assert.Empty(kit.Storage.Objects);

        Assert.False((await kit.UploadAsync(alice, "k1")).Replayed);
        await using var db = kit.NewContext();
        Assert.Single(db.ImagePosts);
    }

    [Fact]
    public async Task Upload_RefusedAsADuplicateOfSomethingElse_StillFails()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        kit.Race.Fail = Kit.Duplicate();

        await Assert.ThrowsAsync<DbUpdateException>(() => kit.UploadAsync(alice, "k1"));
    }

    [Fact]
    public async Task Upload_KeepsItsImages_WhenThePostWasSavedButTheAnswerWasLost()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        kit.Race.FailAfterSaving = new DbUpdateException("Connection lost.");

        await Assert.ThrowsAsync<DbUpdateException>(() => kit.UploadAsync(alice, "k1"));
        var again = await kit.UploadAsync(alice, "k1");

        Assert.True(again.Replayed);
        await using var db = kit.NewContext();
        Assert.Equal([(await db.PostMedia.SingleAsync()).ObjectKey], kit.Storage.Objects.Keys);
    }

    [Fact]
    public async Task Key_IsRefusedPastItsLongest()
    {
        var kit = new Kit();
        var alice = kit.User("alice");

        Assert.IsType<CreatedAtActionResult>((await kit.UploadAsync(alice, new string('k', SubmissionKey.MaxLength))).Result);
        var refused = Assert.IsType<ObjectResult>((await kit.UploadAsync(alice, new string('k', SubmissionKey.MaxLength + 1))).Result);
        Assert.Equal(SubmissionKeys.TooLong, Assert.IsType<ValidationProblemDetails>(refused.Value).Detail);
        var status = Assert.IsType<ObjectResult>((await kit.StatusAsync(alice, new string('k', SubmissionKey.MaxLength + 1), new { status = "x" })).Result);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, status.StatusCode);
    }

    // ---- POST /api/v1/statuses ----

    [Fact]
    public async Task PhotoStatus_SentAgainAfterItsUploadsWereUsed_AnswersWithTheFirst()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var body = new { status = "Contact sheet", media_ids = new[] { await kit.PendingAsync(alice) } };

        var first = await kit.StatusAsync(alice, "k1", body);
        var again = await kit.StatusAsync(alice, "k1", body);

        Assert.Equal(StatusId(first.Result), StatusId(again.Result));
        Assert.False(first.Replayed);
        Assert.True(again.Replayed);
        await using var db = kit.NewContext();
        Assert.Single(db.ImagePosts);
    }

    [Fact]
    public async Task PhotoStatus_WithTheSameKeyAtTheSameTime_MakesOnePost()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var body = new { status = "Contact sheet", media_ids = new[] { await kit.PendingAsync(alice) } };
        kit.Race.Other = () => kit.StatusAsync(alice, "k1", body);

        var (result, replayed) = await kit.StatusAsync(alice, "k1", body);

        Assert.True(replayed);
        await using var db = kit.NewContext();
        Assert.Equal((await db.ImagePosts.SingleAsync()).Id.ToString(), StatusId(result));
        Assert.Equal([(await db.PostMedia.SingleAsync()).ObjectKey], kit.Storage.Objects.Keys);
        Assert.Empty(db.PendingMedia);
    }

    [Fact]
    public async Task PhotoStatus_WhoseUploadsWereJustUsedByItsTwin_AnswersWithTheTwinsPost()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var body = new { status = "Contact sheet", media_ids = new[] { await kit.PendingAsync(alice) } };
        // The twin finishes after this one's check, before it opens the uploads.
        kit.Storage.BeforeRead = () => kit.StatusAsync(alice, "k1", body);

        var (result, replayed) = await kit.StatusAsync(alice, "k1", body);

        Assert.True(replayed);
        await using var db = kit.NewContext();
        Assert.Equal((await db.ImagePosts.SingleAsync()).Id.ToString(), StatusId(result));
    }

    [Fact]
    public async Task PhotoStatus_UsesUpItsUploads_EvenWhenTheAppHasGone()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var body = new { status = "Contact sheet", media_ids = new[] { await kit.PendingAsync(alice) } };
        using var gone = new CancellationTokenSource();
        kit.Race.AfterSaving = gone.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => kit.StatusAsync(alice, "k1", body, gone.Token));

        await using var db = kit.NewContext();
        Assert.Single(db.ImagePosts);
        Assert.Empty(db.PendingMedia);
        Assert.True((await kit.StatusAsync(alice, "k1", body)).Replayed);
    }

    [Fact]
    public async Task PhotoStatus_LeavesNoUploadsWaiting_WhenItsAnswerWasLost()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var body = new { status = "Contact sheet", media_ids = new[] { await kit.PendingAsync(alice) } };
        kit.Race.FailAfterSaving = new DbUpdateException("Connection lost.");

        await Assert.ThrowsAsync<DbUpdateException>(() => kit.StatusAsync(alice, "k1", body));

        await using var db = kit.NewContext();
        var taken = await db.PendingMedia.SingleAsync();
        var uploads = kit.Media(db).Uploads;
        Assert.NotNull(taken.PostedUtc);
        Assert.Null(await uploads.FindAsync(alice.Id, taken.Id));
        Assert.Null(await uploads.FindAnyAsync(taken.Id));
        Assert.True((await kit.StatusAsync(alice, "k1", body)).Replayed);

        // It and its file go with the expired ones.
        taken.CreatedUtc = DateTimeOffset.UtcNow - MediaUploads.Lifetime;
        await db.SaveChangesAsync();
        await uploads.UploadAsync(alice.Id, MastodonApiTests.Photo(), null);
        Assert.False(kit.Storage.Objects.ContainsKey(taken.ObjectKey));
        Assert.NotEqual(taken.Id, (await db.PendingMedia.SingleAsync()).Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("k2")]
    public async Task PhotoStatus_WhoseUploadsAnotherPostTook_IsRefused(string? key)
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        var body = new { status = "Contact sheet", media_ids = new[] { await kit.PendingAsync(alice) } };
        // The other post is saved once this one has opened the uploads.
        kit.Race.UploadsTaken = () => kit.StatusAsync(alice, "k1", body);

        var (result, _) = await kit.StatusAsync(alice, key, body);

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, Assert.IsType<ObjectResult>(result).StatusCode);
        await using var db = kit.NewContext();
        Assert.Single(db.ImagePosts);
        Assert.Equal([(await db.PostMedia.SingleAsync()).ObjectKey], kit.Storage.Objects.Keys);
    }

    // ---- images that can't be decoded ----

    [Fact]
    public async Task DamagedImage_IsRefused_AndLeavesNothingBehind()
    {
        var kit = new Kit { Damaged = true };
        var alice = kit.User("alice");

        var refused = Assert.IsType<ObjectResult>((await kit.UploadAsync(alice, "k1")).Result);
        Assert.Contains("couldn't be read", Assert.IsType<ValidationProblemDetails>(refused.Value).Detail);
        await using var db = kit.NewContext();
        var (media, error) = await kit.Media(db).Uploads.UploadAsync(alice.Id, MastodonApiTests.Photo(), null);

        Assert.Null(media);
        Assert.Contains("couldn't be read", error);
        Assert.Empty(kit.Storage.Objects);
        Assert.Empty(db.ImagePosts);
        Assert.Empty(db.PendingMedia);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reply_SentAgainWithItsKey_AddsOneComment(bool remote)
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        Guid parent;
        await using (var db = kit.NewContext())
        {
            parent = remote ? AddRemotePost(db).Id : AddPost(db, await db.LocalUsers.SingleAsync()).Id;
        }

        var body = new { status = "Lovely", in_reply_to_id = parent.ToString() };
        var first = await kit.StatusAsync(alice, "k1", body);
        var again = await kit.StatusAsync(alice, "k1", body);

        Assert.Equal(StatusId(first.Result), StatusId(again.Result));
        Assert.True(again.Replayed);
        await using var after = kit.NewContext();
        Assert.Single(after.Comments);
        Assert.Equal(remote ? 1 : 0, after.FederatedActivities.Count(x => x.Type == "Create" && x.DestinationInbox != null));
    }

    [Fact]
    public async Task Reply_WithTheSameKeyAtTheSameTime_AddsOneComment()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        Guid parent;
        await using (var db = kit.NewContext())
        {
            parent = AddPost(db, await db.LocalUsers.SingleAsync()).Id;
        }

        var body = new { status = "Lovely", in_reply_to_id = parent.ToString() };
        kit.Race.Other = () => kit.StatusAsync(alice, "k1", body);

        var (result, replayed) = await kit.StatusAsync(alice, "k1", body);

        Assert.True(replayed);
        await using var after = kit.NewContext();
        Assert.Equal((await after.Comments.SingleAsync()).Id.ToString(), StatusId(result));
    }

    [Fact]
    public async Task Status_AfterItWasDeleted_IsNotFound_AndNotMadeAgain()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        Guid parent;
        await using (var db = kit.NewContext())
        {
            parent = AddPost(db, await db.LocalUsers.SingleAsync()).Id;
        }

        var body = new { status = "Lovely", in_reply_to_id = parent.ToString() };
        await kit.StatusAsync(alice, "k1", body);
        await using (var db = kit.NewContext())
        {
            db.Comments.RemoveRange(db.Comments);
            await db.SaveChangesAsync();
        }

        var (result, replayed) = await kit.StatusAsync(alice, "k1", body);

        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.False(replayed);
        await using var after = kit.NewContext();
        Assert.Empty(after.Comments);
    }

    // ---- clean-up ----

    [Fact]
    public async Task RemoveExpired_RemovesOnlyKeysPastTheirDay()
    {
        var kit = new Kit();
        var alice = kit.User("alice");
        await using var db = kit.NewContext();
        db.SubmissionKeys.AddRange(
            new SubmissionKey { LocalUserId = alice.Id, Key = "old", CreatedUtc = DateTimeOffset.UtcNow - SubmissionKeys.Lifetime - TimeSpan.FromMinutes(1) },
            new SubmissionKey { LocalUserId = alice.Id, Key = "new", CreatedUtc = DateTimeOffset.UtcNow - SubmissionKeys.Lifetime + TimeSpan.FromMinutes(1) });
        await db.SaveChangesAsync();

        Assert.Equal(1, await new SubmissionKeys(db).RemoveExpiredAsync());

        Assert.Equal("new", (await db.SubmissionKeys.SingleAsync()).Key);
    }

    private static Guid IdOf(IActionResult result)
        => (Guid)Assert.IsType<CreatedAtActionResult>(result).RouteValues!["id"]!;

    private static string? StatusId(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value).GetProperty("id").GetString();

    /// <summary>Requests over one database and one storage, each with a context of its own, as in production.</summary>
    private sealed class Kit
    {
        private readonly DbContextOptions<AppDbContext> _options;

        public Kit() => _options = TestInbox.NewOptions(Race);

        public Saves Race { get; } = new();
        public WatermarkTests.MemoryStorage Storage { get; } = new();

        /// <summary>Whether images sent from now on have data that can't be decoded.</summary>
        public bool Damaged { get; set; }

        public AppDbContext NewContext() => new(_options);

        public MastodonApiTests.Media Media(AppDbContext db) => new(db, Storage, Damaged);

        public LocalUser User(string username)
        {
            using var db = NewContext();
            return AddUser(db, username);
        }

        public static DbUpdateException Duplicate()
            => new("Twice.", new PostgresException("duplicate key", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation));

        public async Task<(IActionResult Result, bool Replayed)> UploadAsync(LocalUser viewer, string? key, string? caption = "A photo")
        {
            await using var db = NewContext();
            var controller = new ApiImagesController(new PostgresImageRepository(db), Media(db).Posting, TestLikes.For(db), new PostgresAnnounceActivityRepository(db),
                new Viewers(viewer), FollowsFor(db), Microsoft.Extensions.Options.Options.Create(new PostOptions()), TestBoosts.For(db), new SubmissionKeys(db), Media(db).Processor)
            {
                ControllerContext = Context()
            };
            controller.Request.Headers[SubmissionKeys.Header] = key;
            var result = await controller.Upload(caption, MastodonApiTests.Photo(), null, null, null, null, null, null, null, null, null, null, null, CancellationToken.None);
            return (result, WasReplayed(controller));
        }

        public async Task<(IActionResult Result, bool Replayed)> StatusAsync(LocalUser viewer, string? key, object body, CancellationToken cancellationToken = default)
        {
            await using var db = NewContext();
            var controller = MastodonApiTests.Statuses(db, viewer, body, Media(db));
            controller.Request.Headers[SubmissionKeys.Header] = key;
            return (await controller.Create(cancellationToken), WasReplayed(controller));
        }

        public async Task<string> PendingAsync(LocalUser viewer)
        {
            await using var db = NewContext();
            var (media, _) = await Media(db).Uploads.UploadAsync(viewer.Id, MastodonApiTests.Photo(), null);
            return media!.Id.ToString();
        }

        private static bool WasReplayed(ControllerBase controller) => controller.Response.Headers[SubmissionKeys.ReplayedHeader] == "true";
    }

    // The next save of a key meets what's set here, once.
    private sealed class Saves : SaveChangesInterceptor
    {
        /// <summary>A request that saves first, so this one is refused as Postgres's unique index would.</summary>
        public Func<Task>? Other { get; set; }
        public Exception? Fail { get; set; }
        public Exception? FailAfterSaving { get; set; }
        public Action? AfterSaving { get; set; }

        /// <summary>
        /// A request that uses the next post's uploads first. That save is then refused whole, as Postgres would: the
        /// in-memory database would keep part of it.
        /// </summary>
        public Func<Task>? UploadsTaken { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (UploadsTaken is { } taker && eventData.Context!.ChangeTracker.Entries<PendingMedia>().Any(x => x.State == EntityState.Modified))
            {
                UploadsTaken = null;
                await taker();
                throw new DbUpdateConcurrencyException();
            }

            if (!eventData.Context!.ChangeTracker.Entries<SubmissionKey>().Any(x => x.State == EntityState.Added))
            {
                return result;
            }

            if (Other is { } other)
            {
                Other = null;
                await other();
                throw Kit.Duplicate();
            }

            if (Fail is { } failure)
            {
                Fail = null;
                throw failure;
            }

            return result;
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<SubmissionKey>().Any())
            {
                AfterSaving?.Invoke();
            }

            if (FailAfterSaving is { } failure && eventData.Context.ChangeTracker.Entries<SubmissionKey>().Any())
            {
                FailAfterSaving = null;
                throw failure;
            }

            return ValueTask.FromResult(result);
        }
    }
}
