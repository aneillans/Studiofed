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
        _posting = new ImagePostingService(
            new WatermarkTests.MemoryStorage(),
            new PostgresImageRepository(_db),
            new PostgresActivityRepository(_db),
            new ActivityPubService(InteractionKit.Options()),
            new PostgresUserRepository(_db),
            new PostgresFollowRequestRepository(_db),
            new WatermarkTests.NoRelays(),
            new FakeImageProcessor(),
            new FixedMetadataReader(PhotoExif.Empty),
            new RecordingRenditionQueue(),
            NullLogger<ImagePostingService>.Instance,
            new PostgresAnnounceActivityRepository(_db),
            new Mentions(_db, new StubRemoteActors(), new PublicUrls(InteractionKit.Options()), NullLogger<Mentions>.Instance));
    }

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
