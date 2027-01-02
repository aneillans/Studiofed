using System.Globalization;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Tests;

public sealed class RepositoryQueryTests
{
    // ---- images: visibility and tag filtering ----

    [Fact]
    public async Task ListPublic_ReturnsOnlyPublicPosts_NewestFirst()
    {
        var (db, owner) = await NewDb();
        await AddPost(db, owner, PostVisibility.Public, "old", DateTimeOffset.UtcNow.AddHours(-2));
        await AddPost(db, owner, PostVisibility.Public, "new", DateTimeOffset.UtcNow);
        await AddPost(db, owner, PostVisibility.Unlisted, "unlisted");
        await AddPost(db, owner, PostVisibility.FollowersOnly, "followers");
        await AddPost(db, owner, PostVisibility.Private, "private");

        var posts = await new PostgresImageRepository(db).ListPublicAsync(50);

        Assert.Equal(["new", "old"], posts.Select(x => x.Caption));
    }

    [Theory]
    [InlineData("sunset")]
    [InlineData("#Sunset")]
    [InlineData("  SUNSET ")]
    public async Task ListPublic_FiltersByNormalizedTag(string requested)
    {
        var (db, owner) = await NewDb();
        await AddPost(db, owner, PostVisibility.Public, "match", tags: ["sunset", "sea"]);
        await AddPost(db, owner, PostVisibility.Public, "other", tags: ["city"]);
        await AddPost(db, owner, PostVisibility.Unlisted, "hidden", tags: ["sunset"]);

        var posts = await new PostgresImageRepository(db).ListPublicAsync(50, requested);

        Assert.Equal("match", Assert.Single(posts).Caption);
    }

    [Fact]
    public async Task ListPublic_HonoursLimit_AndIgnoresBlankTag()
    {
        var (db, owner) = await NewDb();
        for (var i = 0; i < 3; i++) await AddPost(db, owner, PostVisibility.Public, $"p{i}");

        Assert.Equal(2, (await new PostgresImageRepository(db).ListPublicAsync(2, "  ")).Count);
    }

    [Fact]
    public async Task ListForUser_HidesRestricted_UnlessRequested_AndMatchesUsernameCaseInsensitively()
    {
        var (db, owner) = await NewDb();
        var other = new LocalUser { Username = "bob" };
        db.LocalUsers.Add(other);
        await db.SaveChangesAsync();
        await AddPost(db, owner, PostVisibility.Public, "public");
        await AddPost(db, owner, PostVisibility.Private, "private");
        await AddPost(db, owner, PostVisibility.Unlisted, "unlisted");
        await AddPost(db, other, PostVisibility.Public, "bobs");
        var repo = new PostgresImageRepository(db);

        var publicOnly = await repo.ListForUserAsync("ALICE", 50);
        var all = await repo.ListForUserAsync("alice", 50, audience: PostAudience.Owner);

        Assert.Equal(["public"], publicOnly.Select(x => x.Caption));
        Assert.Equal(["private", "public", "unlisted"], all.Select(x => x.Caption).Order());
    }

    // ---- images: stepping through an author's stream ----

    [Fact]
    public async Task Adjacent_StepsThroughOwnersPublicPosts_NewestFirst()
    {
        var (db, owner) = await NewDb();
        var bob = new LocalUser { Username = "bob" };
        db.LocalUsers.Add(bob);
        await db.SaveChangesAsync();
        var now = DateTimeOffset.UtcNow;
        var oldest = await AddPost(db, owner, PostVisibility.Public, "oldest", now.AddHours(-5));
        await AddPost(db, bob, PostVisibility.Public, "bobs", now.AddHours(-4));
        var middle = await AddPost(db, owner, PostVisibility.Public, "middle", now.AddHours(-3));
        await AddPost(db, owner, PostVisibility.Unlisted, "unlisted", now.AddHours(-2));
        var newest = await AddPost(db, owner, PostVisibility.Public, "newest", now.AddHours(-1));
        var repo = new PostgresImageRepository(db);

        Assert.Equal((newest.Id, oldest.Id), await repo.FindAdjacentForOwnerAsync(middle, audience: PostAudience.Anyone));
        Assert.Equal(((Guid?)null, middle.Id), await repo.FindAdjacentForOwnerAsync(newest, audience: PostAudience.Anyone));
        Assert.Equal((middle.Id, (Guid?)null), await repo.FindAdjacentForOwnerAsync(oldest, audience: PostAudience.Anyone));
    }

    [Fact]
    public async Task Adjacent_IncludesRestrictedPosts_WhenRequested()
    {
        var (db, owner) = await NewDb();
        var now = DateTimeOffset.UtcNow;
        var older = await AddPost(db, owner, PostVisibility.Public, "older", now.AddHours(-3));
        var hidden = await AddPost(db, owner, PostVisibility.Private, "private", now.AddHours(-2));
        var newer = await AddPost(db, owner, PostVisibility.Public, "newer", now.AddHours(-1));

        var (previous, next) = await new PostgresImageRepository(db).FindAdjacentForOwnerAsync(newer, audience: PostAudience.Owner);

        Assert.Null(previous);
        Assert.Equal(hidden.Id, next);
        Assert.NotEqual(older.Id, next);
    }

    [Fact]
    public async Task Adjacent_StepsOneAtATime_ThroughPostsSharingATimestamp()
    {
        var (db, owner) = await NewDb();
        var at = DateTimeOffset.UtcNow;
        var posts = new List<ImagePost>();
        for (var i = 0; i < 3; i++) posts.Add(await AddPost(db, owner, PostVisibility.Public, $"p{i}", at));
        var repo = new PostgresImageRepository(db);

        // walking "next" from the newest must visit every post exactly once
        var start = posts.OrderByDescending(x => x.Id).First();
        var visited = new List<Guid> { start.Id };
        for (var current = start; ;)
        {
            var (_, next) = await repo.FindAdjacentForOwnerAsync(current, audience: PostAudience.Anyone);
            if (next is null) break;
            visited.Add(next.Value);
            current = posts.Single(x => x.Id == next);
        }

        Assert.Equal(posts.Select(x => x.Id).Order(), visited.Order());
    }

    // ---- tags: trending ----

    [Fact]
    public async Task TrendingTags_CountsRecentPublicTags_MostUsedFirst_TiesAlphabetical()
    {
        var (db, owner) = await NewDb();
        var now = DateTimeOffset.UtcNow;
        await AddPost(db, owner, PostVisibility.Public, "a", now, ["sunset", "sea"]);
        await AddPost(db, owner, PostVisibility.Public, "b", now, ["sunset", "city"]);
        await AddPost(db, owner, PostVisibility.Public, "c", now, ["sunset", "sea"]);
        await AddPost(db, owner, PostVisibility.Public, "d", now, ["bridge"]);
        await AddPost(db, owner, PostVisibility.Unlisted, "hidden", now, ["city", "city2"]);
        await AddPost(db, owner, PostVisibility.Public, "stale", now.AddDays(-40), ["city", "old"]);

        var tags = await new PostgresImageRepository(db).ListTrendingTagsAsync(now.AddDays(-30), 3);

        Assert.Equal([new TagCount("sunset", 3), new TagCount("sea", 2), new TagCount("bridge", 1)], tags);
    }

    // ---- activities: outbox must not leak per-follower or internal jobs ----

    [Fact]
    public async Task Outbox_ReturnsOnlyOwnersPublicOutboxEntries()
    {
        var (db, _) = await NewDb();
        db.FederatedActivities.AddRange(
            Activity("alice", "Create", ActivityDirection.Outbound, null),
            Activity("alice", "Create", ActivityDirection.Outbound, "https://remote.example/inbox"),
            Activity("alice", "ProfileUpdateFanout", ActivityDirection.Outbound, null),
            Activity("alice", "Follow", ActivityDirection.Inbound, null),
            Activity("bob", "Create", ActivityDirection.Outbound, null));
        await db.SaveChangesAsync();

        var outbox = await new PostgresActivityRepository(db).ListOutboxAsync("alice", 50);

        var entry = Assert.Single(outbox);
        Assert.Equal("Create", entry.Type);
        Assert.Null(entry.DestinationInbox);
        Assert.Equal("alice", entry.Username);
    }

    [Fact]
    public async Task PendingOutbound_WaitsForNextRetryUtc()
    {
        var (db, _) = await NewDb();
        var now = Activity("alice", "Update", ActivityDirection.Outbound, "https://a.example/inbox");
        var due = Activity("alice", "Update", ActivityDirection.Outbound, "https://b.example/inbox");
        due.NextRetryUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        var later = Activity("alice", "Update", ActivityDirection.Outbound, "https://c.example/inbox");
        later.NextRetryUtc = DateTimeOffset.UtcNow.AddHours(1);
        db.FederatedActivities.AddRange(now, due, later);
        await db.SaveChangesAsync();

        var pending = await new PostgresActivityRepository(db).ListPendingOutboundAsync(10);

        Assert.Equal(new[] { now.Id, due.Id }.Order(), pending.Select(x => x.Id).Order());
    }

    private static FederatedActivity Activity(string user, string type, ActivityDirection direction, string? inbox)
        => new() { ActivityId = Guid.NewGuid().ToString(), Username = user, Type = type, Direction = direction, DestinationInbox = inbox, PayloadJson = "{}" };

    // ---- images: editing, deleting and EXIF ----

    [Fact]
    public async Task Update_SavesEditableFields_Only()
    {
        var (db, owner) = await NewDb();
        var post = await AddPost(db, owner, PostVisibility.Public, "old", tags: ["a"]);
        db.ChangeTracker.Clear();

        await new PostgresImageRepository(db).UpdateAsync(post.Id, edited =>
        {
            edited.Caption = "new";
            edited.Cover!.AltText = "alt";
            edited.Tags = ["b", "c"];
            edited.Visibility = PostVisibility.FollowersOnly;
            edited.UpdatedUtc = DateTimeOffset.UnixEpoch;
            edited.Cover.ObjectKey = "elsewhere.png";
            edited.Media.Add(new PostMedia { PostId = post.Id, Position = 1, ObjectKey = "added.png" });
            edited.Owner!.Username = "mallory";
            return Task.CompletedTask;
        });

        db.ChangeTracker.Clear();
        var stored = await db.ImagePosts.Include(x => x.Owner).Include(x => x.Media).SingleAsync(x => x.Id == post.Id);
        Assert.Equal(("new", "alt", PostVisibility.FollowersOnly, DateTimeOffset.UnixEpoch), (stored.Caption, stored.Cover!.AltText, stored.Visibility, stored.UpdatedUtc));
        Assert.Equal(["b", "c"], stored.Tags);
        Assert.Equal("k.png", Assert.Single(stored.Media).ObjectKey);
        Assert.Equal("alice", stored.Owner!.Username);
    }

    [Fact]
    public async Task Delete_RemovesPost_WithItsLikesAndShares_Only()
    {
        var (db, owner) = await NewDb();
        var doomed = await AddPost(db, owner, PostVisibility.Public, "doomed");
        var kept = await AddPost(db, owner, PostVisibility.Public, "kept");
        db.LikeActivities.AddRange(new LikeActivity { PostId = doomed.Id, ActivityId = "l1" }, new LikeActivity { PostId = kept.Id, ActivityId = "l2" });
        db.AnnounceActivities.Add(new AnnounceActivity { PostId = doomed.Id, ActivityId = "a1" });
        await db.SaveChangesAsync();
        var images = new PostgresImageRepository(db);

        Assert.True(await images.DeleteAsync(doomed.Id));
        Assert.False(await images.DeleteAsync(doomed.Id));

        Assert.Equal([kept.Id], await db.ImagePosts.Select(x => x.Id).ToListAsync());
        Assert.Equal(["l2"], await db.LikeActivities.Select(x => x.ActivityId).ToListAsync());
        Assert.Empty(await db.AnnounceActivities.ToListAsync());
    }

    [Fact]
    public async Task ListMissingExif_ReturnsUncheckedPosts_OldestFirst_UntilSet()
    {
        var (db, owner) = await NewDb();
        var newer = await AddPost(db, owner, PostVisibility.Private, "newer", DateTimeOffset.UtcNow);
        var older = await AddPost(db, owner, PostVisibility.Public, "older", DateTimeOffset.UtcNow.AddDays(-1));
        var images = new PostgresImageRepository(db);

        Assert.Equal([older.Id, newer.Id], (await images.ListMissingExifAsync(10)).Select(x => x.PostId));

        await images.SetExifAsync(older.Cover!.Id, PhotoExif.Empty);
        await images.SetExifAsync(newer.Cover!.Id, new PhotoExif { Iso = 200 });

        Assert.Empty(await images.ListMissingExifAsync(10));
        db.ChangeTracker.Clear();
        Assert.Equal(200, (await images.FindAsync(newer.Id))!.Cover!.Exif!.Iso);
    }

    [Fact]
    public async Task RemoveOutbound_RemovesOnlyThatOutboundActivity()
    {
        var (db, _) = await NewDb();
        db.FederatedActivities.AddRange(
            new FederatedActivity { ActivityId = "p:create", Username = "alice", Type = "Create", PayloadJson = "{}", Direction = ActivityDirection.Outbound },
            new FederatedActivity { ActivityId = "other", Username = "alice", Type = "Create", PayloadJson = "{}", Direction = ActivityDirection.Outbound });
        await db.SaveChangesAsync();
        var activities = new PostgresActivityRepository(db);

        Assert.True(await activities.RemoveOutboundAsync("p:create"));
        await db.SaveChangesAsync();
        Assert.False(await activities.RemoveOutboundAsync("p:create"));
        Assert.Equal(["other"], await db.FederatedActivities.Select(x => x.ActivityId).ToListAsync());
    }

    private static async Task<(AppDbContext Db, LocalUser Owner)> NewDb()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var owner = new LocalUser { Username = "alice" };
        db.LocalUsers.Add(owner);
        await db.SaveChangesAsync();
        return (db, owner);
    }

    [Fact]
    public async Task Update_SavesEveryEditableField()
    {
        var (db, owner) = await NewDb();
        var post = await AddPost(db, owner, PostVisibility.Public, "before");
        await new PostgresImageRepository(db).UpdateAsync(post.Id, edited =>
        {
            edited.Caption = "after";
            edited.Tags = ["sea"];
            edited.Visibility = PostVisibility.Unlisted;
            edited.License = PhotoLicense.CcByNcNd;
            edited.SetSensitivity(true, "Spiders");
            edited.Media[0].AltText = "A web";
            return Task.CompletedTask;
        });
        db.ChangeTracker.Clear();

        var stored = await db.ImagePosts.Include(x => x.Media).SingleAsync(x => x.Id == post.Id);
        Assert.Equal("after", stored.Caption);
        Assert.Equal(["sea"], stored.Tags);
        Assert.Equal(PostVisibility.Unlisted, stored.Visibility);
        Assert.Equal(PhotoLicense.CcByNcNd, stored.License);
        Assert.True(stored.Sensitive);
        Assert.Equal("Spiders", stored.ContentWarning);
        Assert.Equal("A web", stored.Media[0].AltText);
    }

    private static async Task<ImagePost> AddPost(AppDbContext db, LocalUser owner, PostVisibility visibility, string caption, DateTimeOffset? created = null, List<string>? tags = null)
    {
        var post = new ImagePost
        {
            OwnerId = owner.Id,
            Caption = caption,
            Visibility = visibility,
            Tags = tags ?? [],
            CreatedUtc = created ?? DateTimeOffset.UtcNow,
            Media = [new PostMedia { ObjectKey = "k.png", ContentType = "image/png" }]
        };
        db.ImagePosts.Add(post);
        await db.SaveChangesAsync();
        return post;
    }

    [Fact]
    public async Task Lists_PageBack_WithBefore()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var alice = new LocalUser { Username = "alice" };
        db.LocalUsers.Add(alice);
        var start = DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture);
        for (var i = 0; i < 5; i++)
        {
            db.ImagePosts.Add(new ImagePost { OwnerId = alice.Id, Caption = $"p{i}", CreatedUtc = start.AddMinutes(i) });
        }

        await db.SaveChangesAsync();
        var repo = new PostgresImageRepository(db);

        var first = await repo.ListPublicAsync(2);
        var second = await repo.ListPublicAsync(2, before: first[^1].CreatedUtc);
        var mine = await repo.ListForUserAsync("alice", 10, before: second[^1].CreatedUtc);

        Assert.Equal(["p4", "p3"], first.Select(x => x.Caption));
        Assert.Equal(["p2", "p1"], second.Select(x => x.Caption));
        Assert.Equal(["p0"], mine.Select(x => x.Caption));
    }

    [Theory]
    // A follower who follows again stays a follower, whatever the account's setting.
    [InlineData(true, false, false, true, true)]
    [InlineData(true, false, true, true, true)]
    // A request still waiting stays waiting on an account that approves by hand, and is approved on one that doesn't.
    [InlineData(false, false, false, false, false)]
    [InlineData(false, false, true, true, false)]
    // After a refusal it's a new request.
    [InlineData(false, true, false, false, false)]
    [InlineData(false, true, true, true, false)]
    public async Task UpsertPending_FollowingAgain(bool approved, bool rejected, bool autoApprove, bool expectApproved, bool expectSameApprovalTime)
    {
        var (db, owner) = await NewDb();
        var approvedAt = DateTimeOffset.UtcNow.AddDays(-3);
        db.FollowRequests.Add(new FollowRequest
        {
            LocalUserId = owner.Id,
            RemoteActorId = "https://social.example/users/x1",
            RemoteInbox = "https://social.example/inbox",
            ActivityId = "https://social.example/follows/1",
            Approved = approved,
            ApprovedUtc = approved ? approvedAt : null,
            Rejected = rejected
        });
        await db.SaveChangesAsync();
        var repository = new PostgresFollowRequestRepository(db);

        var stored = await repository.UpsertPendingAsync(new FollowRequest
        {
            LocalUserId = owner.Id,
            RemoteActorId = "https://social.example/users/x1",
            RemoteInbox = "https://social.example/inbox",
            ActivityId = "https://social.example/follows/2",
            Approved = autoApprove
        });

        Assert.Equal(expectApproved, stored.Approved);
        Assert.False(stored.Rejected);
        Assert.Equal("https://social.example/follows/2", stored.ActivityId);
        Assert.Equal(expectApproved, stored.ApprovedUtc is not null);
        Assert.Equal(expectSameApprovalTime, stored.ApprovedUtc == approvedAt);
        Assert.Single(db.FollowRequests);
    }

    [Fact]
    public void ResponseActivityId_IsPerFollow()
    {
        var request = new FollowRequest { ActivityId = "https://social.example/follows/1" };
        var first = request.ResponseActivityId("accept");
        Assert.Equal(first, request.ResponseActivityId("accept"));
        Assert.StartsWith($"accept:{request.Id}:", first);
        Assert.NotEqual(first, request.ResponseActivityId("reject"));
        request.ActivityId = "https://social.example/follows/2";
        Assert.NotEqual(first, request.ResponseActivityId("accept"));
    }
}
