using System.Text.Json;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

/// <summary>Accounts mentioned in captions: finding them, the federated Note, and who it's delivered to.</summary>
public sealed class MentionsTests
{
    private readonly AppDbContext _db = TestInbox.NewDb();
    private readonly LocalUser _alice;
    private readonly ImagePostingService _posting;

    public MentionsTests()
    {
        _alice = AddUser(_db, "alice");
        _posting = Posting(new WatermarkTests.NoRelays());
    }

    private ImagePostingService Posting(IRelayService relays) => new(
            new WatermarkTests.MemoryStorage(),
            new PostgresImageRepository(_db),
            new PostgresActivityRepository(_db),
            new ActivityPubService(InteractionKit.Options()),
            new PostgresUserRepository(_db),
            new PostgresFollowRequestRepository(_db),
            relays,
            new FakeImageProcessor(),
            new FixedMetadataReader(PhotoExif.Empty),
            new RecordingRenditionQueue(),
            NullLogger<ImagePostingService>.Instance,
            new PostgresAnnounceActivityRepository(_db),
            new Mentions(_db, new StubRemoteActors(), new PublicUrls(InteractionKit.Options()), NullLogger<Mentions>.Instance));

    [Theory]
    [InlineData("hi @Carol@Remote.Example.", "carol@remote.example")]
    [InlineData("(@a.b@x-y.co.uk), @bob", "a.b@x-y.co.uk bob")]
    [InlineData("mail me@foo.com, see https://m.example/@carol@remote.example", "")]
    [InlineData("@x@localhost @foo.bar @a@b.com@c", "")]
    public void Pattern_FindsHandles(string text, string expected)
        => Assert.Equal(expected, string.Join(' ', Mentions.Pattern().Matches(text).Select(Mentions.Written)));

    [Fact]
    public async Task Create_TagsLinksAddressesAndDeliversToMentions()
    {
        AddUser(_db, "Bob");

        var post = await CreateAsync("With @carol@remote.example, @bob and @nobody #fur");

        var sent = Assert.Single(await SentAsync());
        Assert.Equal(("Create", $"{Carol}/inbox"), (sent.Type, sent.DestinationInbox));
        var create = JsonDocument.Parse(sent.PayloadJson).RootElement;
        var note = create.GetProperty("object");
        Assert.Equal(
            [("Hashtag", "#fur"), ("Mention", "@carol@remote.example"), ("Mention", "@Bob@studiofed.example")],
            note.GetProperty("tag").EnumerateArray().Select(x => (x.GetProperty("type").GetString()!, x.GetProperty("name").GetString()!)));
        foreach (var addressed in new[] { create, note })
        {
            Assert.Equal([$"{Base}/users/alice/followers", Carol, $"{Base}/users/Bob"], addressed.GetProperty("cc").EnumerateArray().Select(x => x.GetString()));
        }

        var content = note.GetProperty("content").GetString()!;
        Assert.Contains($"<a href=\"{Carol}\" class=\"u-url mention\">@<span>carol@remote.example</span></a>", content);
        Assert.Contains($"<a href=\"{Base}/@Bob\" class=\"u-url mention\">@<span>Bob@studiofed.example</span></a>", content);
        Assert.Contains("and @nobody <a", content);
        Assert.Equal(2, (await StoredAsync(post)).Mentions.Count);
    }

    [Fact]
    public async Task Create_DeliversOnceToAMentionedFollower()
    {
        Follow(Carol);
        await CreateAsync("@carol@remote.example");
        Assert.Single(await SentAsync());
    }

    [Fact]
    public async Task Create_LeavesOutBlockedAccountsAndServers()
    {
        _db.BlockedDomains.Add(new BlockedDomain { Domain = "remote.example" });
        _db.BlockedUsers.Add(new BlockedUser { RemoteActorId = Dave });
        await _db.SaveChangesAsync();

        var post = await CreateAsync("@carol@remote.example @dave@other.example");

        Assert.Empty(post.Mentions);
        Assert.Empty(await SentAsync());
    }

    [Fact]
    public async Task FollowersOnly_MentionsOnlyFollowers_AndPrivateNobody()
    {
        Follow(Carol);

        var post = await CreateAsync("@carol@remote.example @dave@other.example", PostVisibility.FollowersOnly);
        Assert.Equal([Carol], post.Mentions.Select(x => x.Uri));
        Assert.Equal([$"{Carol}/inbox"], (await SentAsync()).Select(x => x.DestinationInbox));

        Assert.Empty((await CreateAsync("@carol@remote.example", PostVisibility.Private)).Mentions);
    }

    [Fact]
    public async Task Edit_SendsCreateToNewMentions_AndKeepsTellingFormerOnes()
    {
        var post = await CreateAsync("@carol@remote.example");
        await ClearAsync();

        post = await _posting.UpdatePostAsync(Request(), await StoredAsync(post), new PostEdits(Caption: "@dave@other.example"));

        Assert.Equal([("Create", $"{Dave}/inbox"), ("Update", $"{Carol}/inbox")], await SummaryAsync());
        var note = JsonDocument.Parse((await SentAsync())[0].PayloadJson).RootElement.GetProperty("object");
        Assert.Equal("@dave@other.example", Assert.Single(note.GetProperty("tag").EnumerateArray()).GetProperty("name").GetString());
        await ClearAsync();

        await _posting.DeletePostAsync(Request(), await StoredAsync(post));
        Assert.Equal([("Delete", $"{Dave}/inbox"), ("Delete", $"{Carol}/inbox")], await SummaryAsync());
    }

    [Theory]
    [InlineData(PostVisibility.Private, true)]
    [InlineData(PostVisibility.FollowersOnly, true)]
    [InlineData(PostVisibility.FollowersOnly, false)]
    public async Task Narrowing_DeletesFromMentions_UnlessAFollowerOnTheirServerKeepsThePost(PostVisibility to, bool deleted)
    {
        if (!deleted)
        {
            Follow("https://remote.example/users/erin");
        }

        var post = await CreateAsync("@carol@remote.example");
        await ClearAsync();

        post = await _posting.UpdatePostAsync(Request(), await StoredAsync(post), new PostEdits(Visibility: to));

        Assert.Empty(post.Mentions);
        Assert.Equal(deleted, (await SummaryAsync()).Contains(("Delete", $"{Carol}/inbox")));
    }

    [Fact]
    public async Task Edit_KeepsAMentionsNewId_WhenItMovedSinceThePostWasRead()
    {
        const string moved = "https://remote.example/ap/carol";
        _db.RemoteActors.Add(new RemoteActor { Uri = Carol, Username = "carol", Domain = "remote.example", Inbox = $"{Carol}/inbox" });
        await _db.SaveChangesAsync();
        var old = await StoredAsync(await CreateAsync("@carol@remote.example"));
        await ClearAsync();
        await RemoteActorIds.MoveAsync(_db, Carol, new RemoteActor { Uri = moved, Username = "carol", Domain = "remote.example", Inbox = $"{moved}/inbox" }, new ActivityPubService(InteractionKit.Options()), null, []);
        Assert.Equal([moved], (await StoredAsync(old)).Mentions.Select(x => x.Uri));

        await _posting.UpdatePostAsync(Request(), old, new PostEdits(Caption: "Hello @carol@remote.example"));

        var mention = Assert.Single((await StoredAsync(old)).Mentions);
        Assert.Equal((moved, $"{moved}/inbox"), (mention.Uri, mention.Inbox));
        Assert.Equal([("Update", $"{moved}/inbox")], await SummaryAsync());
        Assert.Equal(moved, (await SentAsync())[0].RecipientActorId);
    }

    [Fact]
    public async Task Edit_UsesAMentionsNewInbox_AndNamesThemInTheDelete()
    {
        var post = await CreateAsync("@carol@remote.example");
        await ClearAsync();
        _db.RemoteActors.Add(new RemoteActor { Uri = Carol, Username = "carol", Domain = "remote.example", Inbox = "https://remote.example/new/carol" });
        await _db.SaveChangesAsync();

        await _posting.UpdatePostAsync(Request(), await StoredAsync(post), new PostEdits(Caption: "Hello @carol@remote.example"));

        Assert.Equal("https://remote.example/new/carol", Assert.Single((await StoredAsync(post)).Mentions).Inbox);
        Assert.Equal([("Update", "https://remote.example/new/carol")], await SummaryAsync());
        await ClearAsync();

        await _posting.UpdatePostAsync(Request(), await StoredAsync(post), new PostEdits(Visibility: PostVisibility.Private));

        var delete = Assert.Single(await SentAsync());
        Assert.Equal(("Delete", "https://remote.example/new/carol", Carol), (delete.Type, delete.DestinationInbox, delete.RecipientActorId));
    }

    // Nobody is asked about a private post's mentions, but it was made public after this edit's copy was read.
    [Fact]
    public async Task Edit_LooksUpMentions_WhenThePostTurnsOutToBeVisible()
    {
        var post = await CreateAsync("Hello", PostVisibility.Private);
        var old = await StoredAsync(post);
        await _posting.UpdatePostAsync(Request(), await StoredAsync(post), new PostEdits(Visibility: PostVisibility.Public));
        await ClearAsync();

        var saved = await _posting.UpdatePostAsync(Request(), old, new PostEdits(Caption: "Hello @carol@remote.example"));

        Assert.Equal(Carol, Assert.Single(saved!.Mentions).Uri);
        Assert.Equal([("Create", $"{Carol}/inbox")], await SummaryAsync());
    }

    [Fact]
    public async Task Delete_GoesToAMentionsNewInbox()
    {
        var post = await CreateAsync("@carol@remote.example");
        await ClearAsync();
        _db.RemoteActors.Add(new RemoteActor { Uri = Carol, Username = "carol", Domain = "remote.example", Inbox = "https://remote.example/new/carol" });
        await _db.SaveChangesAsync();

        await _posting.DeletePostAsync(Request(), await StoredAsync(post));

        Assert.Equal([("Delete", "https://remote.example/new/carol")], await SummaryAsync());
    }

    // The same for a caption someone else changed while those it mentions couldn't see the post.
    [Theory]
    [InlineData(PostVisibility.Private)]
    [InlineData(PostVisibility.FollowersOnly)]
    public async Task Edit_ThatMakesAPostPublic_LooksUpMentionsAddedMeanwhile(PostVisibility before)
    {
        var post = await CreateAsync("Hello", before);
        var old = await StoredAsync(post);
        await _posting.UpdatePostAsync(Request(), await StoredAsync(post), new PostEdits(Caption: "Hello @carol@remote.example"));

        var saved = await _posting.UpdatePostAsync(Request(), old, new PostEdits(Visibility: PostVisibility.Public));

        Assert.Equal(("Hello @carol@remote.example", Carol), (saved!.Caption, Assert.Single(saved.Mentions).Uri));
        Assert.Equal([("Create", $"{Carol}/inbox")], await SummaryAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMentionStaysText_WhenTheDatabaseGivesUpOnIt(bool wrapped)
    {
        var error = new Npgsql.PostgresException("deadlock detected", "ERROR", "ERROR", "40P01");
        var mentions = new Mentions(_db, new FailingRemoteActors(wrapped ? new InvalidOperationException("Likely transient.", error) : error),
            new PublicUrls(InteractionKit.Options()), NullLogger<Mentions>.Instance);

        Assert.Empty(await mentions.ResolveAsync(Request(), "@carol@remote.example", []));
    }

    private sealed class FailingRemoteActors(Exception error) : IRemoteActors
    {
        public Task<RemoteActor?> ResolveHandleAsync(string username, string domain, CancellationToken cancellationToken = default) => throw error;
        public Task<RemoteActor?> GetAsync(string actorUri, bool refresh = false, CancellationToken cancellationToken = default) => throw error;
        public Task<RemoteActor?> GetByKeyIdAsync(string keyId, bool refresh = false, CancellationToken cancellationToken = default) => throw error;
        public Task<System.Text.Json.JsonDocument?> FetchObjectAsync(string uri, CancellationToken cancellationToken = default) => throw error;
    }

    // Or it would follow that person to their next inbox, away from the relay.
    [Fact]
    public async Task ADeliveryToARelay_NamesNobody_WhoeverSaysItsTheirInbox()
    {
        var posting = Posting(new OneRelay($"{Carol}/inbox"));

        var post = await posting.CreatePostAsync(Request(), "alice", "@carol@remote.example @dave@other.example", [new NewMedia(File())], PostVisibility.Public);
        await posting.DeletePostAsync(Request(), await StoredAsync(post));

        Assert.Equal([$"{Carol}/inbox", $"{Carol}/inbox"], (await SentAsync()).Where(x => x.RecipientActorId is null).Select(x => x.DestinationInbox));
        Assert.Equal([$"{Dave}/inbox", $"{Dave}/inbox"], (await SentAsync()).Where(x => x.RecipientActorId == Dave).Select(x => x.DestinationInbox));
    }

    private sealed class OneRelay(string inbox) : IRelayService
    {
        public Task<IReadOnlyList<string>> ListRelayInboxesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([inbox]);
        public Task<IReadOnlyList<string>> ListUnusedRelayInboxesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public object BuildRelayActor(HttpRequest request, string? publicKeyPem) => throw new NotSupportedException();
        public Task ProcessRelayInboxAsync(HttpRequest request, string payloadJson, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<RelaySubscription>> ListSubscriptionsAsync(int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://remote.example/inbox")]
    public async Task Edit_ThatMentionsSomeone_WhoseServerHasThePostThroughAComment_SendsItTheEditToo(string? shared)
    {
        const string commenter = "https://remote.example/users/erin";
        var author = shared is null ? Carol : commenter;
        var post = await CreateAsync("Hello");
        await ClearAsync();
        _db.RemoteActors.Add(new RemoteActor { Uri = author, Username = "x", Domain = "remote.example", Inbox = $"{author}/inbox", SharedInbox = shared });
        _db.Comments.Add(new Comment { PostId = post.Id, RemoteActorId = author, Uri = $"{author}/c", Content = "Nice" });
        await _db.SaveChangesAsync();

        await _posting.UpdatePostAsync(Request(), await StoredAsync(post), new PostEdits(Caption: "Hello @carol@remote.example"));

        Assert.Equal([("Create", $"{Carol}/inbox"), ("Update", shared ?? $"{Carol}/inbox")], await SummaryAsync());
    }

    // Its handle's domain isn't its id's, so it can't be found by the handle.
    [Fact]
    public async Task Edit_KeepsAMentionsNewId_WhenTheServersHandlesHaveAnotherDomain()
    {
        const string before = "https://social.remote.example/users/1", moved = "https://social.remote.example/ap/1";
        var post = await StoredAsync(await CreateAsync("@carol@remote.example"));
        var stored = await _db.ImagePosts.SingleAsync(x => x.Id == post.Id);
        // As read before the move, and as stored after it.
        post.Mentions = [.. post.Mentions.Select(x => x with { Uri = before, Inbox = $"{before}/inbox" })];
        stored.Mentions = [.. post.Mentions.Select(x => x with { Uri = moved, Inbox = $"{moved}/inbox" })];
        _db.RemoteActors.Add(new RemoteActor { Uri = moved, Username = "carol", Domain = "social.remote.example", Inbox = $"{moved}/inbox" });
        await _db.SaveChangesAsync();
        await ClearAsync();

        await _posting.UpdatePostAsync(Request(), post, new PostEdits(Caption: "Hello @carol@remote.example"));

        Assert.Equal(moved, Assert.Single((await StoredAsync(post)).Mentions).Uri);
        Assert.Equal([("Update", $"{moved}/inbox")], await SummaryAsync());
    }

    [Fact]
    public async Task ADelivery_NamesAMentionedPerson_UnlessItsForFollowersToo()
    {
        Follow(Dave);

        await CreateAsync("@carol@remote.example @dave@other.example");

        Assert.Equal([(Carol, $"{Carol}/inbox"), (null, $"{Dave}/inbox")], (await SentAsync()).OrderBy(x => x.RecipientActorId is null).Select(x => (x.RecipientActorId, x.DestinationInbox)));
    }

    private Task<ImagePost> CreateAsync(string caption, PostVisibility visibility = PostVisibility.Public)
        => _posting.CreatePostAsync(Request(), "alice", caption, [new NewMedia(File())], visibility);

    private Task<ImagePost> StoredAsync(ImagePost post)
        => _db.ImagePosts.AsNoTracking().Include(x => x.Owner).Include(x => x.Media).SingleAsync(x => x.Id == post.Id);

    private Task<List<FederatedActivity>> SentAsync()
        => _db.FederatedActivities.Where(x => x.DestinationInbox != null).OrderBy(x => x.Type).ThenBy(x => x.DestinationInbox).ToListAsync();

    private async Task<List<(string, string)>> SummaryAsync() => [.. (await SentAsync()).Select(x => (x.Type, x.DestinationInbox!))];

    private async Task ClearAsync()
    {
        _db.FederatedActivities.RemoveRange(_db.FederatedActivities);
        await _db.SaveChangesAsync();
    }

    private void Follow(string actor)
    {
        _db.FollowRequests.Add(new FollowRequest { LocalUserId = _alice.Id, RemoteActorId = actor, RemoteInbox = $"{actor}/inbox", ActivityId = $"{actor}#follow", Approved = true });
        _db.SaveChanges();
    }

    private static FormFile File()
        => new(new MemoryStream([1, 2, 3]), 0, 3, "file", "a.png") { Headers = new HeaderDictionary(), ContentType = "image/png" };
}
