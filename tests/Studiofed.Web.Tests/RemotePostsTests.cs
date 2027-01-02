using System.Globalization;
using System.Text.Json;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Studiofed.Web.Tests;

public sealed class RemotePostsTests
{
    private const string Carol = "https://remote.example/users/carol";
    private const string CarolFollowers = "https://remote.example/users/carol/followers";
    private const string Public = "https://www.w3.org/ns/activitystreams#Public";
    private const string Dave = "https://other.example/users/dave";

    // ---- what gets stored ----

    [Fact]
    public async Task Create_FromAFollowedAccount_StoresThePost_WithItsImagesInOrder()
    {
        var (db, posts) = New();
        Follow(db, accepted: true);

        await posts.HandleAsync(Activity("Create", Carol, Note("1", images: 2, tags: ["Sunset", "#sea"])), forwardedByRelay: false);

        var post = await db.RemotePosts.Include(x => x.Media).SingleAsync();
        Assert.Equal("https://remote.example/notes/1", post.Uri);
        Assert.Equal("Golden hour\nat the pier", post.Content);
        Assert.Equal(RemotePostVisibility.Public, post.Visibility);
        Assert.Equal(["sunset", "sea"], post.Tags);
        Assert.Equal("https://remote.example/@carol/1", post.Url);
        Assert.Equal(["https://media.remote.example/0.jpg", "https://media.remote.example/1.jpg"], post.Ordered.Select(m => m.Url));
        Assert.Equal(["alt 0", "alt 1"], post.Ordered.Select(m => m.AltText));
        Assert.Equal((1200, 800), (post.Cover!.Width!.Value, post.Cover.Height!.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task Create_IsIgnored_UnlessSomeoneHereHasAnAcceptedFollow(bool? accepted)
    {
        var (db, posts) = New();
        if (accepted is { } state)
        {
            Follow(db, state);
        }
        else
        {
            AddCarol(db);
        }

        await posts.HandleAsync(Activity("Create", Carol, Note("1")), false);

        Assert.Empty(db.RemotePosts);
    }

    [Fact]
    public async Task Create_KeepsTheLicenceThePostArrivedWith_AndAnUpdateChangesIt()
    {
        var (db, posts) = New();
        Follow(db, accepted: true);
        var note = Note("lic");
        note["license"] = "https://creativecommons.org/licenses/by-sa/4.0/";

        await posts.HandleAsync(Activity("Create", Carol, note), forwardedByRelay: false);

        var stored = await db.RemotePosts.AsNoTracking().SingleAsync();
        Assert.Equal(PhotoLicense.CcBySa, stored.License);

        var edited = Note("lic");
        edited["license"] = "https://example.com/unknown";
        edited["updated"] = DateTimeOffset.UtcNow.ToString("O");
        await posts.HandleAsync(Activity("Update", Carol, edited), forwardedByRelay: false);
        Assert.Null((await db.RemotePosts.AsNoTracking().SingleAsync()).License);
    }

    [Fact]
    public async Task Create_KeepsItsMentions_NamingBareOnesOnTheAuthorsHandleDomain_AndAnEditReplacesThem()
    {
        var (db, posts) = New();
        Follow(db, true);
        // The handle's domain can differ from the server's host name (WebFinger), so the actor's is used.
        var carol = await db.RemoteActors.SingleAsync();
        carol.Domain = "carol.social";
        await db.SaveChangesAsync();
        static System.Text.Json.Nodes.JsonObject Mention(string name, string href) => new() { ["type"] = "Mention", ["name"] = name, ["href"] = href };
        // As Mastodon sends them: the text shows every mention bare, the tag names someone elsewhere in full.
        var note = Note("m", content: "<p>With @ann, @zed and @dave@other.example</p>");
        var tags = note["tag"]!.AsArray();
        tags.Add(Mention("@ann", "https://remote.example/users/ann"));
        tags.Add(Mention("@zed@other.example", "https://other.example/users/zed"));
        tags.Add(Mention("@Dave@other.example", Dave));
        tags.Add(Mention("@ann", "https://remote.example/users/ann"));
        tags.Add(Mention("@bad", "javascript:alert(1)"));
        tags.Add(Mention("", "https://remote.example/users/nameless"));

        await posts.HandleAsync(Activity("Create", Carol, note), forwardedByRelay: false);

        var stored = await db.RemotePosts.AsNoTracking().SingleAsync();
        Assert.Equal(
            [("ann", "@ann@carol.social", "https://remote.example/users/ann"), ("zed", "@zed@other.example", "https://other.example/users/zed"), ("dave@other.example", "@dave@other.example", Dave)],
            stored.Mentions.Select(x => (x.Written, x.Handle, x.Uri)));

        var edited = Note("m", content: "<p>Just @zed now</p>");
        edited["tag"]!.AsArray().Add(Mention("@zed@other.example", "https://other.example/users/zed"));
        edited["updated"] = DateTimeOffset.UtcNow.ToString("O");
        await posts.HandleAsync(Activity("Update", Carol, edited), forwardedByRelay: false);

        Assert.Equal(["zed"], (await db.RemotePosts.AsNoTracking().SingleAsync()).Mentions.Select(x => x.Written));
    }

    [Fact]
    public async Task Refresh_AppliesThePostAsItsServerHasItNow()
    {
        var (db, posts, remote) = NewWithRemote();
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("1", content: "<p>With @ann</p>")), forwardedByRelay: false);
        Assert.Empty((await db.RemotePosts.AsNoTracking().SingleAsync()).Mentions);
        var now = Note("1", content: "<p>With @ann</p>", tags: ["sea"]);
        now["tag"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["type"] = "Mention", ["name"] = "@ann", ["href"] = "https://remote.example/users/ann" });
        remote.Objects["https://remote.example/notes/1"] = now.ToJsonString();

        var result = await posts.RefreshAsync("https://remote.example/notes/1");

        Assert.Equal(RefreshPostOutcome.Refreshed, result.Outcome);
        var stored = await db.RemotePosts.AsNoTracking().SingleAsync();
        Assert.Equal(["ann"], stored.Mentions.Select(x => x.Written));
        Assert.Equal(["sea"], stored.Tags);
        Assert.Equal(RefreshPostOutcome.NotStored, (await posts.RefreshAsync("https://remote.example/notes/other")).Outcome);
    }

    [Fact]
    public async Task Create_MatchesMentionsOfTheSameNameOnTwoServers_OnlyInFull()
    {
        var (db, posts) = New();
        Follow(db, true);
        var note = Note("same", content: "<p>@sam and @sam</p>");
        note["tag"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["type"] = "Mention", ["name"] = "@sam@one.example", ["href"] = "https://one.example/users/sam" });
        note["tag"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["type"] = "Mention", ["name"] = "@sam@two.example", ["href"] = "https://two.example/users/sam" });

        await posts.HandleAsync(Activity("Create", Carol, note), forwardedByRelay: false);

        // A bare @sam could be either, so neither is linked from it.
        Assert.Equal(["sam@one.example", "sam@two.example"], (await db.RemotePosts.AsNoTracking().SingleAsync()).Mentions.Select(x => x.Written));
    }

    [Fact]
    public async Task Refresh_KeepsThePostsOwnEditTime()
    {
        var (db, posts, remote) = NewWithRemote();
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("1")), forwardedByRelay: false);
        remote.Objects["https://remote.example/notes/1"] = Note("1").ToJsonString();

        await posts.RefreshAsync("https://remote.example/notes/1");
        Assert.Null((await db.RemotePosts.AsNoTracking().SingleAsync()).UpdatedUtc);

        var edited = Note("1");
        edited["updated"] = "2026-12-01T10:00:00Z";
        remote.Objects["https://remote.example/notes/1"] = edited.ToJsonString();
        await posts.RefreshAsync("https://remote.example/notes/1");
        Assert.Equal(DateTimeOffset.Parse("2026-12-01T10:00:00Z", CultureInfo.InvariantCulture), (await db.RemotePosts.AsNoTracking().SingleAsync()).UpdatedUtc);
    }

    [Fact]
    public async Task Refresh_KeepsPostsItCantJudge_FollowersOnly_UnaddressedOrAnUncheckedGif()
    {
        var (db, posts, remote) = NewWithRemote();
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("private", to: [CarolFollowers], cc: [])), forwardedByRelay: false);
        await posts.HandleAsync(Activity("Create", Carol, Note("bare")), forwardedByRelay: false);
        await posts.HandleAsync(Activity("Create", Carol, Note("video")), forwardedByRelay: false);
        Assert.Equal(RemotePostVisibility.FollowersOnly, (await db.RemotePosts.AsNoTracking().SingleAsync(x => x.Uri.EndsWith("/private"))).Visibility);

        // Mastodon answers 404 for a followers-only post to someone not following.
        remote.Gone.Add("https://remote.example/notes/private");
        var bare = Note("bare");
        bare.Remove("to");
        bare.Remove("cc");
        remote.Objects["https://remote.example/notes/bare"] = bare.ToJsonString();
        // Its video is its GIF, but the check couldn't say (no GIF checker here).
        remote.Objects["https://remote.example/notes/video"] = Note("video", images: 0, extra: [Attachment("https://media.remote.example/v.mp4", "video/mp4")]).ToJsonString();

        Assert.Equal(RefreshPostOutcome.Failed, (await posts.RefreshAsync("https://remote.example/notes/private")).Outcome);
        Assert.Equal(RefreshPostOutcome.Failed, (await posts.RefreshAsync("https://remote.example/notes/bare")).Outcome);
        Assert.Equal(RefreshPostOutcome.Refreshed, (await posts.RefreshAsync("https://remote.example/notes/video")).Outcome);
        Assert.NotEmpty((await db.RemotePosts.AsNoTracking().Include(x => x.Media).SingleAsync(x => x.Uri.EndsWith("/video"))).Media);
        Assert.Equal(3, await db.RemotePosts.CountAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public async Task AnEditThatDoesntSayWhoItsFor_StillTakesOutPhotos(int left)
    {
        var (db, posts, remote) = NewWithRemote();
        Follow(db, true);
        foreach (var slug in new[] { "1", "2" })
        {
            await posts.HandleAsync(Activity("Create", Carol, Note(slug, images: 2)), forwardedByRelay: false);
        }

        var update = System.Text.Json.Nodes.JsonNode.Parse(Activity("Update", Carol, Bare("1")).GetRawText())!.AsObject();
        update.Remove("to");
        await posts.HandleAsync(JsonSerializer.SerializeToElement(update), forwardedByRelay: false);
        remote.Objects["https://remote.example/notes/2"] = Bare("2").ToJsonString();
        var refreshed = await posts.RefreshAsync("https://remote.example/notes/2");

        db.ChangeTracker.Clear();
        var post = db.RemotePosts.Include(x => x.Media).SingleOrDefault(x => x.Uri.EndsWith("/1"));
        Assert.Equal(left == 0 ? null : (RemotePostVisibility.Public, left), post is null ? null : ((RemotePostVisibility, int)?)(post.Visibility, post.Media.Count));
        // What its server shows anyone who asks may leave that out, so then only one without any photos is clear.
        Assert.Equal(left == 0 ? RefreshPostOutcome.Removed : RefreshPostOutcome.Failed, refreshed.Outcome);

        System.Text.Json.Nodes.JsonObject Bare(string slug)
        {
            var note = Note(slug, images: left);
            note.Remove("to");
            note.Remove("cc");
            return note;
        }
    }

    [Fact]
    public async Task Backfill_ReadsEachOutboxOnce_WhenAPostCantBeDecided()
    {
        var (db, posts, remote) = NewWithRemote();
        var stored = await StoredBeforeAMoveAsync(db, posts);
        remote.Silent.Add(stored.Uri);
        var alice = await db.LocalUsers.FirstAsync();
        var author = await db.RemoteActors.SingleAsync();
        // Read after the one with the post, as they're read by key.
        foreach (var name in new[] { "0", "1", "2" })
        {
            var actor = new RemoteActor { Id = Guid.Parse($"ffffffff-ffff-ffff-ffff-fffffffffff{name}"), Uri = $"https://remote.example/users/{name}", Username = name, Domain = "remote.example", Inbox = "https://remote.example/inbox", OutboxUrl = $"https://remote.example/outbox/{name}" };
            db.AddRange(actor, new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = actor.Id, State = RemoteFollowState.Accepted, FollowActivityId = name });
        }

        (author.OutboxUrl, author.OutboxFetchedUtc) = ("https://remote.example/outbox/carol", null);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        remote.Objects["https://remote.example/outbox/carol"] = $"{{\"orderedItems\":[{Activity("Create", Carol, Note("new-1")).GetRawText()}]}}";

        Assert.Equal(4, await posts.BackfillAsync());

        Assert.Equal(0, await posts.BackfillAsync());
        Assert.Single(remote.Fetched, "https://remote.example/outbox/carol");
    }

    [Fact]
    public async Task Refresh_RemovesAPostNowDirect()
    {
        var (db, posts, remote) = NewWithRemote();
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("1")), forwardedByRelay: false);
        remote.Objects["https://remote.example/notes/1"] = Note("1", to: ["https://studiofed.example/users/alice"], cc: []).ToJsonString();

        var result = await posts.RefreshAsync("https://remote.example/notes/1");

        Assert.Equal((RefreshPostOutcome.Removed, "now a direct message"), (result.Outcome, result.Reason));
        Assert.Empty(db.RemotePosts);
    }

    [Fact]
    public async Task Refresh_RemovesAPostThatsGone_OrNoLongerAPhoto_AndLeavesOneThatCantBeFetched()
    {
        var (db, posts, remote) = NewWithRemote();
        Follow(db, true);
        foreach (var slug in new[] { "gone", "text", "down", "forged" })
        {
            await posts.HandleAsync(Activity("Create", Carol, Note(slug)), forwardedByRelay: false);
        }

        remote.Gone.Add("https://remote.example/notes/gone");
        remote.Objects["https://remote.example/notes/text"] = Note("text", images: 0).ToJsonString();
        remote.Objects["https://remote.example/notes/forged"] = Note("forged", attributedTo: Dave).ToJsonString();

        Assert.Equal(RefreshPostOutcome.Removed, (await posts.RefreshAsync("https://remote.example/notes/gone")).Outcome);
        Assert.Equal(RefreshPostOutcome.Removed, (await posts.RefreshAsync("https://remote.example/notes/text")).Outcome);
        Assert.Equal(RefreshPostOutcome.Failed, (await posts.RefreshAsync("https://remote.example/notes/down")).Outcome);
        Assert.Equal(RefreshPostOutcome.Failed, (await posts.RefreshAsync("https://remote.example/notes/forged")).Outcome);
        Assert.Equal(["https://remote.example/notes/down", "https://remote.example/notes/forged"], await db.RemotePosts.Select(x => x.Uri).OrderBy(x => x).ToListAsync());
    }

    [Fact]
    public async Task RefreshCommand_RefreshesTheChosenPosts_AndSkipsSuspendedServers()
    {
        var name = Guid.NewGuid().ToString();
        AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options);
        var remote = new StubRemoteActors();
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = "https://studiofed.example" });
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped(services, _ => NewDb());
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<IRemotePosts>(services,
            x => new RemotePosts(Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<AppDbContext>(x), remote, options, NullLogger<RemotePosts>.Instance));
        using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        using (var db = NewDb())
        {
            Follow(db, true);
            var dave = new RemoteActor { Uri = Dave, Username = "dave", Domain = "other.example", Inbox = $"{Dave}/inbox" };
            db.RemoteActors.Add(dave);
            db.BlockedDomains.Add(new BlockedDomain { Domain = "other.example", Severity = DomainBlockSeverity.Suspend });
            await db.SaveChangesAsync();
            var carol = await db.RemoteActors.SingleAsync(x => x.Uri == Carol);
            db.RemotePosts.Add(new RemotePost { Uri = "https://remote.example/notes/1", RemoteActorId = carol.Id, Content = "old", Visibility = RemotePostVisibility.Public, PublishedUtc = DateTimeOffset.UtcNow });
            db.RemotePosts.Add(new RemotePost { Uri = "https://other.example/notes/2", RemoteActorId = dave.Id, Content = "old", Visibility = RemotePostVisibility.Public, PublishedUtc = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        remote.Objects["https://remote.example/notes/1"] = Note("1").ToJsonString();

        Assert.Equal(0, await Studiofed.Web.Commands.RefreshRemotePostsCommand.RunAsync(provider, ["--all"]));

        using var check = NewDb();
        Assert.Equal("Golden hour\nat the pier", (await check.RemotePosts.SingleAsync(x => x.Uri == "https://remote.example/notes/1")).Content);
        Assert.Equal("old", (await check.RemotePosts.SingleAsync(x => x.Uri == "https://other.example/notes/2")).Content);
        Assert.DoesNotContain("https://other.example/notes/2", remote.Fetched);
        Assert.Equal(1, await Studiofed.Web.Commands.RefreshRemotePostsCommand.RunAsync(provider, ["--post", "https://remote.example/notes/missing"]));
        Assert.Equal(2, await Studiofed.Web.Commands.RefreshRemotePostsCommand.RunAsync(provider, []));
    }

    [Fact]
    public async Task Create_SkipsPostsWithoutAnImage_ButKeepsOtherAttachmentsAlongsideOne()
    {
        var (db, posts) = New();
        Follow(db, true);

        await posts.HandleAsync(Activity("Create", Carol, Note("text", images: 0)), false);
        await posts.HandleAsync(Activity("Create", Carol, Note("video", images: 0, extra: [Attachment("https://media.remote.example/v.mp4", "video/mp4")])), false);
        await posts.HandleAsync(Activity("Create", Carol, Note("mixed", images: 1, extra: [Attachment("https://media.remote.example/v.mp4", "video/mp4")])), false);

        var post = await db.RemotePosts.Include(x => x.Media).SingleAsync();
        Assert.EndsWith("/mixed", post.Uri);
        Assert.Equal([RemoteMediaKind.Image, RemoteMediaKind.Video], post.Ordered.Select(m => m.Kind));
    }

    [Fact]
    public async Task Create_ReadsVisibilityFromAddressing_AndSkipsDirectMessages()
    {
        var (db, posts) = New();
        Follow(db, true);

        await posts.HandleAsync(Activity("Create", Carol, Note("unlisted", to: [CarolFollowers], cc: [Public])), false);
        await posts.HandleAsync(Activity("Create", Carol, Note("followers", to: [CarolFollowers], cc: [])), false);
        await posts.HandleAsync(Activity("Create", Carol, Note("direct", to: ["https://studiofed.example/users/alice"], cc: [])), false);

        var stored = await db.RemotePosts.ToDictionaryAsync(x => x.Uri.Split('/').Last(), x => x.Visibility);
        Assert.Equal(RemotePostVisibility.Unlisted, stored["unlisted"]);
        Assert.Equal(RemotePostVisibility.FollowersOnly, stored["followers"]);
        Assert.False(stored.ContainsKey("direct"));
    }

    [Fact]
    public async Task Create_RefusesReplies_ObjectsAttributedToSomeoneElse_AndObjectsOnAnotherServer()
    {
        var (db, posts) = New();
        Follow(db, true);

        await posts.HandleAsync(Activity("Create", Carol, Note("reply", inReplyTo: "https://elsewhere.example/notes/9")), false);
        await posts.HandleAsync(Activity("Create", Carol, Note("theirs", attributedTo: "https://remote.example/users/dave")), false);
        await posts.HandleAsync(Activity("Create", Carol, Note("1", id: "https://elsewhere.example/notes/1")), false);

        Assert.Empty(db.RemotePosts);
    }

    [Fact]
    public async Task Create_DropsUnsafeLinks_AndPullsFutureDatesBackToNow()
    {
        var (db, posts) = New();
        Follow(db, true);
        var note = Note("1", images: 1, published: "2099-01-01T00:00:00Z",
            extra: [Attachment("javascript:alert(1)", "image/png"), Attachment("http://plain.remote.example/x.jpg", "image/jpeg")]);

        await posts.HandleAsync(Activity("Create", Carol, note), false);

        var post = await db.RemotePosts.Include(x => x.Media).SingleAsync();
        Assert.Single(post.Media);
        Assert.True(post.PublishedUtc <= DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Create_StoresAnOffsetPublishedTimeAsUtc()
    {
        var (db, posts) = New();
        Follow(db, true);

        await posts.HandleAsync(Activity("Create", Carol, Note("1", published: "2026-12-13T01:53:00+01:00")), false);

        var post = await db.RemotePosts.SingleAsync();
        Assert.Equal(TimeSpan.Zero, post.PublishedUtc.Offset);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 0, 53, 0, TimeSpan.Zero), post.PublishedUtc);
    }

    [Fact]
    public async Task Create_IsIgnored_FromABlockedServerOrAccount()
    {
        var (db, posts) = New();
        Follow(db, true);
        db.BlockedDomains.Add(new BlockedDomain { Domain = "REMOTE.example" });
        await db.SaveChangesAsync();

        await posts.HandleAsync(Activity("Create", Carol, Note("1")), false);

        Assert.Empty(db.RemotePosts);
    }

    [Fact]
    public async Task Create_SentTwice_IsStoredOnce()
    {
        var (db, posts) = New();
        Follow(db, true);

        await posts.HandleAsync(Activity("Create", Carol, Note("1")), false);
        await posts.HandleAsync(Activity("Create", Carol, Note("1")), false);

        Assert.Single(db.RemotePosts);
    }

    [Fact]
    public async Task Create_ByReference_IsFetchedFromItsServer()
    {
        var (db, posts, remote) = NewWithRemote();
        Follow(db, true);
        remote.Objects["https://remote.example/notes/1"] = Note("1").ToJsonString();

        await posts.HandleAsync(Activity("Create", Carol, JsonValue("https://remote.example/notes/1")), false);

        Assert.Single(db.RemotePosts);
    }

    [Fact]
    public async Task RelayForwardedCreate_IsFetchedFromItsOrigin_NotTrustedAsSent()
    {
        var (db, posts, remote) = NewWithRemote();
        Follow(db, true);
        remote.Objects["https://remote.example/notes/1"] = Note("1", content: "<p>from origin</p>").ToJsonString();
        var forwarded = Activity("Create", Carol, Note("1", content: "<p>forged</p>"));

        await posts.HandleAsync(forwarded, forwardedByRelay: true);
        await posts.HandleAsync(Activity("Create", Carol, JsonValue("https://remote.example/notes/2")), forwardedByRelay: true);

        Assert.Equal("from origin", (await db.RemotePosts.SingleAsync()).Content);
        Assert.Contains("https://remote.example/notes/2", remote.Fetched);
    }

    [Fact]
    public async Task RelayForwardedCreate_IsIgnored_WhenWhatComesBackIsSomethingElse()
    {
        var (db, posts, remote) = NewWithRemote();
        Follow(db, true);
        remote.Objects["https://remote.example/notes/1"] = Note("other").ToJsonString();

        await posts.HandleAsync(Activity("Create", Carol, JsonValue("https://remote.example/notes/1")), forwardedByRelay: true);

        Assert.Empty(db.RemotePosts);
    }

    // ---- relayed posts ----

    [Fact]
    public async Task RelaysAnnounce_KeepsThePublicPost_FromItsOrigin_WithoutAFollow()
    {
        var (db, posts, remote) = NewWithRemote();
        remote.Objects["https://remote.example/notes/1"] = Note("1", content: "<p>from origin</p>").ToJsonString();

        await posts.HandleAsync(Activity("Announce", "https://relay.example/actor", JsonValue("https://remote.example/notes/1")), forwardedByRelay: true);

        var post = await db.RemotePosts.Include(x => x.RemoteActor).SingleAsync();
        Assert.Equal(("from origin", Carol), (post.Content, post.RemoteActor!.Uri));
        Assert.NotNull(post.RelayedUtc);
        Assert.Empty(db.RemoteFollows);
    }

    [Theory]
    [InlineData("unlisted")]
    [InlineData("followers")]
    [InlineData("reply")]
    [InlineData("other-server")]
    public async Task RelaysAnnounce_KeepsNothing_ButPublicPhotoPostsFromTheirOwnServer(string kind)
    {
        var (db, posts, remote) = NewWithRemote();
        remote.Objects["https://remote.example/notes/1"] = (kind switch
        {
            "unlisted" => Note("1", to: [CarolFollowers], cc: [Public]),
            "followers" => Note("1", to: [CarolFollowers], cc: []),
            "reply" => Note("1", inReplyTo: "https://remote.example/notes/0"),
            _ => Note("1", attributedTo: Dave)
        }).ToJsonString();

        await posts.HandleAsync(Activity("Announce", "https://relay.example/actor", JsonValue("https://remote.example/notes/1")), forwardedByRelay: true);

        Assert.Empty(db.RemotePosts);
    }

    [Fact]
    public async Task RelayedPost_OutlivesAnUnfollow_ButNotItsRetention()
    {
        var (db, posts, remote) = NewWithRemote();
        remote.Objects["https://remote.example/notes/1"] = Note("1").ToJsonString();
        await posts.HandleAsync(Activity("Announce", "https://relay.example/actor", JsonValue("https://remote.example/notes/1")), forwardedByRelay: true);
        var carol = await db.RemoteActors.SingleAsync(x => x.Uri == Carol);

        await RemotePosts.PruneUnfollowedAsync(db, carol.Id);
        Assert.Single(db.RemotePosts);

        Assert.Equal(0, await posts.PruneRelayedAsync(0));
        Assert.Equal(0, await posts.PruneRelayedAsync(30));
        (await db.RemotePosts.SingleAsync()).RelayedUtc = DateTimeOffset.UtcNow.AddDays(-31);
        await db.SaveChangesAsync();

        Assert.Equal(1, await posts.PruneRelayedAsync(30));
        Assert.Empty(db.RemotePosts);
        Assert.Empty(db.RemotePostMedia);
    }

    [Fact]
    public async Task RelayedPost_PastRetention_StaysWhileItsAuthorIsFollowed()
    {
        var (db, posts, remote) = NewWithRemote();
        Follow(db, true);
        remote.Objects["https://remote.example/notes/1"] = Note("1").ToJsonString();
        await posts.HandleAsync(Activity("Announce", "https://relay.example/actor", JsonValue("https://remote.example/notes/1")), forwardedByRelay: true);
        (await db.RemotePosts.SingleAsync()).RelayedUtc = DateTimeOffset.UtcNow.AddDays(-31);
        await db.SaveChangesAsync();

        Assert.Equal(0, await posts.PruneRelayedAsync(30));

        var post = await db.RemotePosts.SingleAsync();
        Assert.Null(post.RelayedUtc);
    }

    [Fact]
    public async Task RelayForwardedDelete_CountsOnlyOnceTheOriginSaysItsGone()
    {
        var (db, posts, remote) = NewWithRemote();
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("1")), false);
        var forwarded = Activity("Delete", Carol, Tombstone("https://remote.example/notes/1"));

        await posts.HandleAsync(forwarded, forwardedByRelay: true);
        Assert.Single(db.RemotePosts);

        remote.Gone.Add("https://remote.example/notes/1");
        await posts.HandleAsync(forwarded, forwardedByRelay: true);
        Assert.Empty(db.RemotePosts);
    }

    [Fact]
    public async Task RelayForwardedAccountDelete_CountsOnlyOnceTheOriginSaysItsGone()
    {
        var (db, posts, remote) = NewWithRemote();
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("1")), false);

        await posts.HandleAsync(Activity("Delete", Carol, JsonValue(Carol)), forwardedByRelay: true);
        Assert.Single(db.RemotePosts);

        remote.Gone.Add(Carol);
        await posts.HandleAsync(Activity("Delete", Carol, JsonValue(Carol)), forwardedByRelay: true);
        Assert.Empty(db.RemotePosts);
        Assert.Empty(db.RemoteFollows);
    }

    [Fact]
    public async Task RelayForwardedUpdate_TakesWhatTheOriginNowSays_NotWhatWasSent()
    {
        var (db, posts, remote) = NewWithRemote();
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("1", images: 2)), false);
        remote.Objects["https://remote.example/notes/1"] = Note("1", images: 1, content: "<p>edited at origin</p>").ToJsonString();

        await posts.HandleAsync(Activity("Update", Carol, Note("1", content: "<p>forged</p>")), forwardedByRelay: true);

        var post = await db.RemotePosts.Include(x => x.Media).SingleAsync();
        Assert.Equal("edited at origin", post.Content);
        Assert.Single(post.Media);

        // Gone at its origin by the time the edit arrives: dropped.
        remote.Gone.Add("https://remote.example/notes/1");
        await posts.HandleAsync(Activity("Update", Carol, JsonValue("https://remote.example/notes/1")), forwardedByRelay: true);
        Assert.Empty(db.RemotePosts);
    }

    [Fact]
    public async Task RelayForwardedUpdate_FromAnotherAuthor_ChangesNothing()
    {
        var (db, posts, remote) = NewWithRemote();
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("1")), false);
        remote.Objects["https://remote.example/notes/1"] = Note("1", content: "<p>hijacked</p>", attributedTo: Dave).ToJsonString();

        await posts.HandleAsync(Activity("Update", Carol, JsonValue("https://remote.example/notes/1")), forwardedByRelay: true);

        Assert.Equal("Golden hour\nat the pier", (await db.RemotePosts.SingleAsync()).Content);
    }

    // ---- edits and deletions ----

    [Fact]
    public async Task Update_FromTheAuthor_ReplacesTextAndImages()
    {
        var (db, posts) = New();
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("1", images: 2)), false);

        await posts.HandleAsync(Activity("Update", Carol, Note("1", images: 1, content: "<p>edited</p>", sensitive: true, summary: "spoilers")), false);

        var post = await db.RemotePosts.Include(x => x.Media).SingleAsync();
        Assert.Equal(("edited", true, "spoilers"), (post.Content, post.Sensitive, post.ContentWarning));
        Assert.Single(post.Media);
        Assert.NotNull(post.UpdatedUtc);
        Assert.Single(db.RemotePostMedia);
    }

    [Theory]
    [InlineData("public", "unlisted", RemotePostVisibility.Unlisted)]
    [InlineData("public", "followers", RemotePostVisibility.FollowersOnly)]
    [InlineData("unlisted", "followers", RemotePostVisibility.FollowersOnly)]
    [InlineData("unlisted", "public", RemotePostVisibility.Unlisted)]
    [InlineData("followers", "unlisted", RemotePostVisibility.FollowersOnly)]
    [InlineData("followers", "public", RemotePostVisibility.FollowersOnly)]
    public async Task Update_NarrowsWhoCanSeeAPost_ButNeverWidensIt(string before, string after, RemotePostVisibility kept)
    {
        var (db, posts, remote) = NewWithRemote();
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Addressed(before)), false);

        await posts.HandleAsync(Activity("Update", Carol, Addressed(after, "<p>edited</p>")), false);

        var post = await db.RemotePosts.AsNoTracking().SingleAsync();
        Assert.Equal(("edited", kept), (post.Content, post.Visibility));

        // Nor does asking its server again widen it.
        remote.Objects[post.Uri] = Addressed("public", "<p>as it is now</p>").ToJsonString();
        await posts.RefreshAsync(post.Uri);
        post = await db.RemotePosts.AsNoTracking().SingleAsync();
        Assert.Equal(("as it is now", kept), (post.Content, post.Visibility));
    }

    [Fact]
    public async Task Update_NarrowingAPostToFollowers_HidesItFromEveryoneElse()
    {
        var (db, posts) = New();
        var alice = Follow(db, true);
        var bob = new LocalUser { Username = "bob" };
        db.LocalUsers.Add(bob);
        await posts.HandleAsync(Activity("Create", Carol, Addressed("public")), false);
        var id = (await db.RemotePosts.SingleAsync()).Id;
        Assert.IsType<OkObjectResult>(await RemoteApi(db, null).Get(id, CancellationToken.None));

        await posts.HandleAsync(Activity("Update", Carol, Addressed("followers")), false);

        Assert.IsType<NotFoundResult>(await RemoteApi(db, null).Get(id, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await RemoteApi(db, bob).Get(id, CancellationToken.None));
        Assert.IsType<OkObjectResult>(await RemoteApi(db, alice).Get(id, CancellationToken.None));
    }

    [Fact]
    public async Task Update_AddressedOnlyToSomeone_RemovesThePost()
    {
        var (db, posts) = New();
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Addressed("public")), false);

        await posts.HandleAsync(Activity("Update", Carol, Note("1", to: [Dave], cc: [])), false);

        Assert.Empty(db.RemotePosts);
    }

    [Fact]
    public async Task Update_OlderThanTheOneApplied_ChangesNothing()
    {
        var (db, posts) = New();
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("1")), false);
        await posts.HandleAsync(Activity("Update", Carol, Edited("second", "2026-12-01T10:00:00Z")), false);

        // The first edit arrives last. It had no images, which would remove the post.
        await posts.HandleAsync(Activity("Update", Carol, Edited("first", "2026-12-01T09:59:59Z", images: 0)), false);
        var post = await db.RemotePosts.AsNoTracking().SingleAsync();
        Assert.Equal(("second", DateTimeOffset.Parse("2026-12-01T10:00:00Z", CultureInfo.InvariantCulture)), (post.Content, post.OriginUpdatedUtc));

        // One from the same second counts, as does a later one, and one that gives no time.
        await posts.HandleAsync(Activity("Update", Carol, Edited("same second", "2026-12-01T10:00:00Z")), false);
        Assert.Equal("same second", (await db.RemotePosts.AsNoTracking().SingleAsync()).Content);
        await posts.HandleAsync(Activity("Update", Carol, Edited("third", "2026-12-01T12:00:00+01:00")), false);
        await posts.HandleAsync(Activity("Update", Carol, Edited("undated", null)), false);
        post = await db.RemotePosts.AsNoTracking().SingleAsync();
        Assert.Equal(("undated", DateTimeOffset.Parse("2026-12-01T11:00:00Z", CultureInfo.InvariantCulture)), (post.Content, post.OriginUpdatedUtc));
    }

    [Fact]
    public async Task Update_StoringAPostNotSeenBefore_KeepsItsEditTime_ForAnOlderOneArrivingNext()
    {
        var (db, posts) = New();
        Follow(db, true);

        await posts.HandleAsync(Activity("Update", Carol, Edited("second", "2026-12-01T10:00:00Z")), false);
        await posts.HandleAsync(Activity("Update", Carol, Edited("first", "2026-12-01T09:00:00Z")), false);

        Assert.Equal("second", (await db.RemotePosts.AsNoTracking().SingleAsync()).Content);
    }

    private static System.Text.Json.Nodes.JsonObject Edited(string content, string? updated, int images = 1)
    {
        var note = Note("1", images: images, content: $"<p>{content}</p>");
        note["updated"] = updated;
        return note;
    }

    private static System.Text.Json.Nodes.JsonObject Addressed(string visibility, string content = "<p>text</p>") => visibility switch
    {
        "public" => Note("1", content: content, to: [Public], cc: [CarolFollowers]),
        "unlisted" => Note("1", content: content, to: [CarolFollowers], cc: [Public]),
        _ => Note("1", content: content, to: [CarolFollowers], cc: [])
    };

    [Fact]
    public async Task Update_FromSomeoneElse_IsIgnored_AndOneRemovingEveryImage_DropsThePost()
    {
        var (db, posts) = New();
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("1")), false);

        await posts.HandleAsync(Activity("Update", "https://remote.example/users/dave", Note("1", content: "<p>hijacked</p>", attributedTo: "https://remote.example/users/dave")), false);
        Assert.Equal("Golden hour\nat the pier", (await db.RemotePosts.SingleAsync()).Content);

        await posts.HandleAsync(Activity("Update", Carol, Note("1", images: 0)), false);
        Assert.Empty(db.RemotePosts);
    }

    [Fact]
    public async Task Delete_ByTheAuthor_RemovesThePost_AndBySomeoneElse_DoesNot()
    {
        var (db, posts) = New();
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("1")), false);

        await posts.HandleAsync(Activity("Delete", "https://remote.example/users/dave", JsonValue("https://remote.example/notes/1")), false);
        Assert.Single(db.RemotePosts);

        await posts.HandleAsync(Activity("Delete", Carol, Tombstone("https://remote.example/notes/1")), false);
        Assert.Empty(db.RemotePosts);
        Assert.Empty(db.RemotePostMedia);
    }

    [Fact]
    public async Task DeletingTheAccount_RemovesItsPosts_AndFollowsBothWays()
    {
        var (db, posts) = New();
        var alice = Follow(db, true);
        db.FollowRequests.Add(new FollowRequest { LocalUserId = alice.Id, RemoteActorId = Carol, RemoteInbox = $"{Carol}/inbox", ActivityId = "f", Approved = true });
        await db.SaveChangesAsync();
        await posts.HandleAsync(Activity("Create", Carol, Note("1")), false);

        await posts.HandleAsync(Activity("Delete", Carol, JsonValue(Carol)), false);

        Assert.Empty(db.RemotePosts);
        Assert.Empty(db.RemoteFollows);
        Assert.Empty(db.FollowRequests);
    }

    [Fact]
    public async Task Unfollowing_DropsTheirPosts_OnlyWhenNobodyHereStillFollows()
    {
        var (db, posts) = New();
        var alice = Follow(db, true);
        var bob = AddUser(db, "bob");
        var carol = await db.RemoteActors.SingleAsync();
        db.RemoteFollows.Add(new RemoteFollow { LocalUserId = bob.Id, RemoteActorId = carol.Id, FollowActivityId = "b", State = RemoteFollowState.Accepted });
        await db.SaveChangesAsync();
        await posts.HandleAsync(Activity("Create", Carol, Note("1")), false);
        var follows = FollowsFor(db);

        await follows.UnfollowAsync(Request(), alice, new FollowTarget(null, carol));
        Assert.Single(db.RemotePosts);

        await follows.UnfollowAsync(Request(), bob, new FollowTarget(null, carol));
        Assert.Empty(db.RemotePosts);
    }

    // ---- reading them ----

    [Fact]
    public async Task Feed_MergesRemotePostsFromFollowedAccounts_ByDate()
    {
        var (db, posts) = New();
        var alice = Follow(db, true);
        db.ImagePosts.Add(new ImagePost { OwnerId = alice.Id, Caption = "mine", CreatedUtc = DateTimeOffset.UtcNow.AddHours(-1), Media = [new PostMedia { ObjectKey = "k" }] });
        await db.SaveChangesAsync();
        await posts.HandleAsync(Activity("Create", Carol, Note("new", published: DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O"))), false);
        await posts.HandleAsync(Activity("Create", Carol, Note("old", published: DateTimeOffset.UtcNow.AddDays(-1).ToString("O"))), false);

        var feed = await FeedFor(db, alice, limit: 2);
        var page2 = await FeedFor(db, alice, limit: 2, before: feed[1].GetProperty("createdUtc").GetDateTimeOffset());

        Assert.Equal(["new", "mine"], feed.Select(Caption));
        Assert.True(feed[0].GetProperty("remote").GetBoolean());
        Assert.Equal("carol@remote.example", feed[0].GetProperty("username").GetString());
        Assert.Equal("https://media.remote.example/0.jpg", feed[0].GetProperty("mediaUrl").GetString());
        Assert.Equal(["old"], page2.Select(Caption));
    }

    [Fact]
    public async Task Feed_LeavesOutRemotePosts_FromAccountsTheViewerDoesntFollow_OrBlockedServers()
    {
        var (db, posts) = New();
        Follow(db, true);
        var bob = AddUser(db, "bob");
        await posts.HandleAsync(Activity("Create", Carol, Note("1")), false);

        Assert.Empty(await FeedFor(db, bob));

        var alice = await db.LocalUsers.SingleAsync(x => x.Username == "alice");
        db.BlockedDomains.Add(new BlockedDomain { Domain = "remote.example" });
        await db.SaveChangesAsync();
        Assert.Empty(await FeedFor(db, alice));
    }

    [Fact]
    public async Task RemotePost_IsReadable_ByFollowersOnly_WhenFollowersOnly()
    {
        var (db, posts) = New();
        var alice = Follow(db, true);
        var bob = AddUser(db, "bob");
        await posts.HandleAsync(Activity("Create", Carol, Note("public")), false);
        await posts.HandleAsync(Activity("Create", Carol, Note("followers", to: [CarolFollowers], cc: [])), false);
        var ids = await db.RemotePosts.ToDictionaryAsync(x => x.Uri.Split('/').Last(), x => x.Id);

        Assert.IsType<OkObjectResult>(await RemoteApi(db, bob).Get(ids["public"], CancellationToken.None));
        Assert.IsType<NotFoundResult>(await RemoteApi(db, bob).Get(ids["followers"], CancellationToken.None));
        Assert.IsType<OkObjectResult>(await RemoteApi(db, alice).Get(ids["followers"], CancellationToken.None));
        // Signed out: what anyone may read, as Mastodon allows by default; or nothing when access is signed-in only.
        Assert.IsType<OkObjectResult>(await RemoteApi(db, null).Get(ids["public"], CancellationToken.None));
        Assert.IsType<NotFoundResult>(await RemoteApi(db, null).Get(ids["followers"], CancellationToken.None));
        Assert.IsType<UnauthorizedResult>(await RemoteApi(db, null, RemoteContentAccess.Authenticated).Get(ids["public"], CancellationToken.None));
        Assert.IsType<UnauthorizedResult>(await RemoteApi(db, null, RemoteContentAccess.Authenticated).ListForAccount("@carol@remote.example", 60, null, CancellationToken.None));
        Assert.IsType<OkObjectResult>(await RemoteApi(db, bob, RemoteContentAccess.Authenticated).Get(ids["public"], CancellationToken.None));

        var listed = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await RemoteApi(db, bob).ListForAccount("@carol@remote.example", 60, null, CancellationToken.None)).Value);
        Assert.Equal(1, listed.GetArrayLength());
        var listedSignedOut = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await RemoteApi(db, null).ListForAccount("@carol@remote.example", 60, null, CancellationToken.None)).Value);
        Assert.Equal(1, listedSignedOut.GetArrayLength());
    }

    [Fact]
    public async Task SharedInbox_StoresAPostFromAFollowedAccount_ThoughItNamesNoLocalUser()
    {
        var (db, posts) = New();
        Follow(db, true);
        var body = Activity("Create", Carol, Note("1")).GetRawText();
        var controller = SharedInbox(db, posts, body);
        controller.HttpContext.SignedBy(Carol);

        Assert.IsType<AcceptedResult>(await controller.SharedInbox(CancellationToken.None));
        Assert.Single(db.RemotePosts);
    }

    [Fact]
    public async Task SharedInbox_DoesntStoreAnUnconfirmedPostSignedBySomeoneElse()
    {
        var (db, posts) = New();
        Follow(db, true);
        var controller = SharedInbox(db, posts, Activity("Create", Carol, Note("1")).GetRawText());
        controller.HttpContext.SignedBy("https://evil.example/users/mallory");

        Assert.IsType<AcceptedResult>(await controller.SharedInbox(CancellationToken.None));
        Assert.Empty(db.RemotePosts);
    }

    // ---- GIFs sent as MP4 ----

    [Fact]
    public async Task Create_KeepsAPostWhoseOnlyAttachmentIsASilentMp4_AsAGif()
    {
        var gifs = new StubGifs("https://media.remote.example/clip.mp4");
        var (db, posts) = NewWithGifs(gifs);
        Follow(db, true);

        await posts.HandleAsync(Activity("Create", Carol, Note("1", images: 0, extra: [Attachment("https://media.remote.example/clip.mp4", "video/mp4", "a cat", 480)])), false);

        var post = await db.RemotePosts.Include(x => x.Media).SingleAsync();
        Assert.Equal(RemoteMediaKind.Gif, post.Cover!.Kind);
        Assert.Equal("https://media.remote.example/clip.mp4", post.Cover.Url);
        Assert.Equal(["https://media.remote.example/clip.mp4"], gifs.Checked);
    }

    [Fact]
    public async Task Create_StillIgnoresVideos_WithSound()
    {
        var gifs = new StubGifs();
        var (db, posts) = NewWithGifs(gifs);
        Follow(db, true);

        await posts.HandleAsync(Activity("Create", Carol, Note("1", images: 0, extra: [Attachment("https://media.remote.example/talk.mp4", "video/mp4")])), false);

        Assert.Empty(db.RemotePosts);
        Assert.Single(gifs.Checked);
    }

    [Fact]
    public async Task Create_OnlyChecksMp4s_AndAtMostAFew()
    {
        var gifs = new StubGifs();
        var (db, posts) = NewWithGifs(gifs);
        Follow(db, true);
        var videos = Enumerable.Range(0, 6).Select(i => Attachment($"https://media.remote.example/{i}.mp4", "video/mp4"))
            .Append(Attachment("https://media.remote.example/x.webm", "video/webm"))
            .ToArray();

        await posts.HandleAsync(Activity("Create", Carol, Note("1", images: 1, extra: videos)), false);

        Assert.Equal(RemotePosts.MaxGifChecks, gifs.Checked.Count);
        Assert.DoesNotContain("https://media.remote.example/x.webm", gifs.Checked);
        var post = await db.RemotePosts.Include(x => x.Media).SingleAsync();
        Assert.Equal(RemoteMediaKind.Image, post.Cover!.Kind);
    }

    [Fact]
    public void Parse_WithoutAGifCheck_LeavesVideoOnlyPostsOut()
    {
        var note = JsonSerializer.SerializeToElement(Note("1", images: 0, extra: [Attachment("https://media.remote.example/clip.mp4", "video/mp4")]));
        var carol = new RemoteActor { Uri = Carol, Username = "carol", Domain = "remote.example", Inbox = "https://remote.example/inbox" };

        Assert.Null(RemotePosts.Parse(note, null, carol));
        Assert.Equal(RemoteMediaKind.Gif, RemotePosts.Parse(note, null, carol, gifs: new HashSet<string> { "https://media.remote.example/clip.mp4" })!.Cover!.Kind);
    }

    private const string Clip = "https://media.remote.example/clip.mp4";

    private static System.Text.Json.Nodes.JsonObject OnlyClip(string content = "<p>Edited</p>") => Note("1", images: 0, content: content, extra: [Attachment(Clip, "video/mp4")]);

    private static async Task<int> CheckNowAsync(AppDbContext db, RemotePosts posts)
    {
        foreach (var post in db.RemotePosts)
        {
            post.MediaCheckUtc = DateTimeOffset.UtcNow.AddSeconds(-1);
        }

        await db.SaveChangesAsync();
        return await posts.CheckMediaAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEdit_KeepsThePost_WhileItsVideoCantBeChecked_AndSettlesItLater(bool isGif)
    {
        var gifs = new StubGifs(isGif ? [Clip] : []) { Unreachable = { Clip } };
        var (db, posts) = NewWithGifs(gifs);
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("1")), forwardedByRelay: false);

        await posts.HandleAsync(Activity("Update", Carol, OnlyClip()), forwardedByRelay: false);

        db.ChangeTracker.Clear();
        var kept = await db.RemotePosts.Include(x => x.Media).SingleAsync();
        Assert.Contains("Edited", kept.Content);
        // The author took the photo out, so it's gone already, and there's nothing to show.
        Assert.Equal((Clip, RemoteMediaKind.Video), (Assert.Single(kept.Media).Url, kept.Media[0].Kind));
        Assert.Equal(0, await FeedCountAsync(db));
        Assert.InRange(kept.MediaCheckUtc!.Value, DateTimeOffset.UtcNow.AddMinutes(5), DateTimeOffset.UtcNow.AddMinutes(15));
        Assert.Equal(0, await posts.CheckMediaAsync());

        // Still no answer.
        Assert.Equal(1, await CheckNowAsync(db, posts));
        Assert.Equal(1, (await db.RemotePosts.SingleAsync()).MediaChecks);
        Assert.Single(db.RemotePostMedia);

        gifs.Unreachable.Clear();
        await CheckNowAsync(db, posts);
        db.ChangeTracker.Clear();
        if (!isGif)
        {
            // A real video, which isn't shown.
            Assert.Empty(db.RemotePosts);
            return;
        }

        var shown = await db.RemotePosts.Include(x => x.Media).SingleAsync();
        Assert.Equal((Clip, RemoteMediaKind.Gif), (Assert.Single(shown.Media).Url, shown.Media[0].Kind));
        Assert.Null(shown.MediaCheckUtc);
        Assert.Null(shown.PendingMedia);
        Assert.Equal(1, await FeedCountAsync(db));
    }

    private static async Task<int> FeedCountAsync(AppDbContext db)
        => (await Timelines.HomeAsync(db, TestBoosts.For(db), db.RemoteFollows.First().LocalUserId, 10, null)).Entries.Count;

    [Fact]
    public async Task AnEdit_WhoseVideoCanNeverBeChecked_DoesntLeaveTheOldPhotosForGood()
    {
        var (db, posts) = NewWithGifs(new StubGifs { Unreachable = { Clip } });
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("1")), forwardedByRelay: false);
        await posts.HandleAsync(Activity("Update", Carol, OnlyClip()), forwardedByRelay: false);

        for (var i = 1; i < RemotePosts.MaxMediaChecks; i++)
        {
            await CheckNowAsync(db, posts);
            Assert.Single(db.RemotePosts);
        }

        // What's there counts as a video.
        await CheckNowAsync(db, posts);
        Assert.Empty(db.RemotePosts);
    }

    [Fact]
    public async Task ANewPost_WhoseVideoCouldntBeChecked_IsCheckedLater_AndByEdits()
    {
        var gifs = new StubGifs(Clip) { Unreachable = { Clip } };
        var (db, posts) = NewWithGifs(gifs);
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("1", extra: [Attachment(Clip, "video/mp4")])), forwardedByRelay: false);
        Assert.Equal(RemoteMediaKind.Video, db.RemotePostMedia.Single(x => x.Url == Clip).Kind);

        // With the photo gone and still no answer, it isn't taken for a post without photos.
        await posts.HandleAsync(Activity("Update", Carol, OnlyClip()), forwardedByRelay: false);
        Assert.Single(db.RemotePosts);

        gifs.Unreachable.Clear();
        await CheckNowAsync(db, posts);
        db.ChangeTracker.Clear();
        Assert.Equal((Clip, RemoteMediaKind.Gif), (db.RemotePostMedia.Single().Url, db.RemotePostMedia.Single().Kind));
    }

    [Fact]
    public async Task OnePostThatFails_DoesntHoldUpTheOthersMedia()
    {
        var gifs = new StubGifs(Clip) { Unreachable = { Clip } };
        var (db, posts) = NewWithGifs(gifs);
        Follow(db, true);
        foreach (var slug in new[] { "1", "2" })
        {
            await posts.HandleAsync(Activity("Create", Carol, Note(slug, extra: [Attachment(Clip, "video/mp4")])), forwardedByRelay: false);
        }

        gifs.Unreachable.Clear();
        gifs.FailOnce = new InvalidDataException("Broken");
        Assert.Equal(2, await CheckNowAsync(db, posts));

        db.ChangeTracker.Clear();
        Assert.Equal([0, 1], db.RemotePosts.Select(x => x.MediaChecks).OrderBy(x => x));
        Assert.Single(db.RemotePostMedia, x => x.Kind == RemoteMediaKind.Gif);
    }

    [Fact]
    public async Task AnEditOfTheText_AsksForNoMediaAgain_AndKeepsItsRows()
    {
        var gifs = new StubGifs(Clip);
        var (db, posts) = NewWithGifs(gifs);
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, OnlyClip("<p>First</p>")), forwardedByRelay: false);
        var before = (await db.RemotePostMedia.AsNoTracking().SingleAsync()).Id;
        gifs.Unreachable.Add(Clip);

        await posts.HandleAsync(Activity("Update", Carol, OnlyClip()), forwardedByRelay: false);

        db.ChangeTracker.Clear();
        Assert.Single(gifs.Checked);
        var media = Assert.Single(db.RemotePostMedia);
        Assert.Equal((before, RemoteMediaKind.Gif), (media.Id, media.Kind));
        Assert.Null(db.RemotePosts.Single().PendingMedia);
    }

    private static async Task<RemotePost> StoredBeforeAMoveAsync(AppDbContext db, RemotePosts posts)
    {
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("1")), forwardedByRelay: false);
        var post = await db.RemotePosts.Include(x => x.RemoteActor).SingleAsync();
        post.RemoteActor!.IdChangedUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        return post;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEdit_ReachesAPostWhoseServerGaveItANewId(bool oldAddressAnswers)
    {
        var (db, posts, remote) = NewWithRemote();
        var stored = await StoredBeforeAMoveAsync(db, posts);
        var edited = Note("new-1", content: "<p>Edited</p>");
        if (oldAddressAnswers)
        {
            remote.Objects[stored.Uri] = edited.ToJsonString();
        }
        else
        {
            remote.Gone.Add(stored.Uri);
        }

        await posts.HandleAsync(Activity("Update", Carol, edited), forwardedByRelay: false);

        db.ChangeTracker.Clear();
        var post = Assert.Single(db.RemotePosts);
        Assert.Equal((stored.Id, "https://remote.example/notes/new-1"), (post.Id, post.Uri));
        Assert.Contains("Edited", post.Content);
        Assert.Single(db.RemotePostMedia);

        await posts.HandleAsync(Activity("Delete", Carol, JsonValue("https://remote.example/notes/new-1")), forwardedByRelay: false);
        Assert.Empty(db.RemotePosts);
    }

    [Fact]
    public async Task APostWithANewId_IsTheSame_WhenItsOldAddressAnswersWithSomethingElse()
    {
        // As new software may, with its web page: neither a post nor gone.
        var (db, posts, _) = NewWithRemote();
        var stored = await StoredBeforeAMoveAsync(db, posts);

        await posts.HandleAsync(Activity("Create", Carol, Note("new-1")), forwardedByRelay: false);

        var post = Assert.Single(db.RemotePosts.AsNoTracking());
        Assert.Equal((stored.Id, "https://remote.example/notes/new-1"), (post.Id, post.Uri));
    }

    [Theory]
    [InlineData("0001-01-01T00:00:00Z")]
    [InlineData("9999-12-31T23:59:59.9999999Z")]
    public async Task APostWithoutARealTime_IsStored_AfterItsAuthorGotANewId(string published)
    {
        var (db, posts, _) = NewWithRemote();
        await StoredBeforeAMoveAsync(db, posts);
        var note = Note("2");
        note["published"] = published;

        await posts.HandleAsync(Activity("Create", Carol, note), forwardedByRelay: false);

        Assert.Equal(2, db.RemotePosts.Count());
    }

    [Fact]
    public async Task PostsOfTheSameMoment_KeepTheirOwnLikes_WhenTheirServerGivesThemNewIds()
    {
        var (db, posts, remote) = NewWithRemote();
        Follow(db, true);
        // Only two of three were stored.
        foreach (var name in new[] { "a", "b" })
        {
            await posts.HandleAsync(Activity("Create", Carol, Of(name, name)), forwardedByRelay: false);
            remote.Gone.Add($"https://remote.example/notes/{name}");
        }

        var before = db.RemotePosts.AsNoTracking().ToDictionary(x => x.Uri[^1..], x => x.Id);
        (await db.RemoteActors.SingleAsync()).IdChangedUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        foreach (var name in new[] { "c", "b", "a" })
        {
            await posts.HandleAsync(Activity("Create", Carol, Of($"new-{name}", name)), forwardedByRelay: false);
        }

        var after = db.RemotePosts.AsNoTracking().ToDictionary(x => x.Uri[^5..], x => x.Id);
        Assert.Equal(3, after.Count);
        Assert.Equal((before["a"], before["b"]), (after["new-a"], after["new-b"]));

        static System.Text.Json.Nodes.JsonObject Of(string id, string name)
            => Note(id, images: 0, content: "", extra: [Attachment($"https://media.remote.example/{name}.jpg", "image/jpeg")]);
    }

    [Fact]
    public async Task APostWithANewId_IsntStoredTwice_WhileItsOldAddressDoesntAnswer()
    {
        var (db, posts, remote) = NewWithRemote();
        var stored = await StoredBeforeAMoveAsync(db, posts);
        // From before its server had https; it's asked over https.
        stored.Uri = "http://remote.example/notes/1";
        stored.RemoteActor!.OutboxUrl = "https://remote.example/outbox";
        await db.SaveChangesAsync();
        const string old = "https://remote.example/notes/1";
        remote.Silent.Add(old);
        var create = Activity("Create", Carol, Note("new-1"));

        // Refused, so its server sends it again.
        await Assert.ThrowsAnyAsync<Exception>(() => posts.HandleAsync(create, forwardedByRelay: false));
        // Nobody sends what's in an outbox again, so that's passed over.
        remote.Objects["https://remote.example/outbox"] = $"{{\"orderedItems\":[{create.GetRawText()}]}}";
        Assert.Equal(1, await posts.BackfillAsync());
        Assert.Equal("http://remote.example/notes/1", Assert.Single(db.RemotePosts.AsNoTracking()).Uri);

        remote.Silent.Clear();
        remote.Gone.Add(old);
        await posts.HandleAsync(create, forwardedByRelay: false);

        Assert.Equal((stored.Id, "https://remote.example/notes/new-1"), (Assert.Single(db.RemotePosts.AsNoTracking()).Id, db.RemotePosts.AsNoTracking().Single().Uri));
    }

    [Fact]
    public async Task APostWithANewId_ThatCantBeStored_IsLeftOut_NotSentAgainForDays()
    {
        var refuse = new Refuse();
        var db = new AppDbContext(TestInbox.NewOptions(refuse));
        var remote = new StubRemoteActors();
        var posts = new RemotePosts(db, remote, InteractionKit.Options(), NullLogger<RemotePosts>.Instance);
        var stored = await StoredBeforeAMoveAsync(db, posts);
        remote.Gone.Add(stored.Uri);
        refuse.On = true;

        await posts.HandleAsync(Activity("Update", Carol, Note("new-1", content: "<p>Edited</p>")), forwardedByRelay: false);

        refuse.On = false;
        Assert.Equal("https://remote.example/notes/1", Assert.Single(db.RemotePosts).Uri);
    }

    // As Postgres does for a null character.
    private sealed class Refuse : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public bool On { get; set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => On && eventData.Context!.ChangeTracker.Entries<RemotePost>().Any(x => x.State == EntityState.Modified)
                ? throw new DbUpdateException("refused", new Npgsql.PostgresException("invalid byte sequence", "ERROR", "ERROR", "22021"))
                : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    [Fact]
    public async Task ABoostOfAPostThatsHiddenForNow_IsntListed_ButCanBeTakenBack()
    {
        var (db, posts) = NewWithGifs(new StubGifs { Unreachable = { Clip } });
        var bob = AddUser(db, "bob");
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("1")), forwardedByRelay: false);
        var (boosts, id) = (TestBoosts.For(db), db.RemotePosts.Single().Id);
        var controller = new Studiofed.Web.Controllers.ApiRemotePostsController(db, new InteractionKit.Viewers(bob), TestLikes.For(db), boosts, InteractionKit.Options())
        {
            ControllerContext = new() { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };
        Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await controller.Boost(id, default));
        Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await controller.Like(id, default));
        Assert.Single(await boosts.ListAsync([bob.Id], null, 10));

        await posts.HandleAsync(Activity("Update", Carol, OnlyClip()), forwardedByRelay: false);
        db.ChangeTracker.Clear();

        Assert.Empty(await boosts.ListAsync([bob.Id], null, 10));
        Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundResult>(await controller.Like(id, default));
        Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await controller.Unboost(id, default));
        Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await controller.Unlike(id, default));
        Assert.Empty(db.RemotePostBoosts);
    }

    [Fact]
    public async Task ACheckWithNothingToCheck_IsntDueForever()
    {
        var (db, posts) = NewWithGifs(new StubGifs());
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("1")), forwardedByRelay: false);

        Assert.Equal(1, await CheckNowAsync(db, posts));

        Assert.Equal(0, await posts.CheckMediaAsync());
        Assert.Single(db.RemotePosts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APostOfTheSameMoment_IsAnother_WhenThatIsntCertain(bool followersOnly)
    {
        var (db, posts, remote) = NewWithRemote();
        var stored = await StoredBeforeAMoveAsync(db, posts);
        if (followersOnly)
        {
            // Mastodon says 404 of these to anyone who doesn't follow.
            stored.Visibility = RemotePostVisibility.FollowersOnly;
        }
        else
        {
            // It came after the move, so it has the id it's meant to have.
            stored.ReceivedUtc = DateTimeOffset.UtcNow.AddMinutes(1);
        }

        await db.SaveChangesAsync();
        remote.Gone.Add(stored.Uri);

        await posts.HandleAsync(Activity("Create", Carol, Note("2")), forwardedByRelay: false);

        Assert.Equal(2, db.RemotePosts.Count());
    }

    [Fact]
    public async Task AGif_AfterManyVideos_IsFoundInTheEnd()
    {
        // Two that never answer come first.
        var videos = Enumerable.Range(0, 9).Select(i => $"https://media.remote.example/{i}.mp4").ToList();
        var gifs = new StubGifs(Clip) { Unreachable = { videos[0], videos[1] } };
        var (db, posts) = NewWithGifs(gifs);
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, Note("1")), forwardedByRelay: false);

        await posts.HandleAsync(Activity("Update", Carol, Note("1", images: 0, extra: [.. videos.Append(Clip).Select(x => Attachment(x, "video/mp4"))])), forwardedByRelay: false);

        Assert.Equal(RemotePosts.MaxGifChecks, gifs.Checked.Count);
        for (var i = 1; i < RemotePosts.MaxMediaChecks && !gifs.Checked.Contains(Clip); i++)
        {
            await CheckNowAsync(db, posts);
        }

        db.ChangeTracker.Clear();
        Assert.Equal(RemoteMediaKind.Gif, db.RemotePostMedia.Single(x => x.Url == Clip).Kind);
        // What has been settled isn't asked for again.
        Assert.All(videos.Skip(2), x => Assert.InRange(gifs.Checked.Count(y => y == x), 0, 1));
    }

    [Fact]
    public async Task AKnownGif_IsFound_WhereverItComesInAnEdit()
    {
        var gifs = new StubGifs(Clip);
        var (db, posts) = NewWithGifs(gifs);
        Follow(db, true);
        await posts.HandleAsync(Activity("Create", Carol, OnlyClip()), forwardedByRelay: false);
        var videos = Enumerable.Range(0, RemotePosts.MaxGifChecks).Select(i => Attachment($"https://media.remote.example/{i}.mp4", "video/mp4"));

        await posts.HandleAsync(Activity("Update", Carol, Note("1", images: 0, extra: [.. videos, Attachment(Clip, "video/mp4")])), forwardedByRelay: false);

        Assert.Single(db.RemotePosts);
        Assert.Equal(RemoteMediaKind.Gif, db.RemotePostMedia.Single(x => x.Url == Clip).Kind);
    }

    [Fact]
    public async Task APostOfTheSameMoment_IsAnother_WhenTheStoredOneIsStillThere()
    {
        var (db, posts, remote) = NewWithRemote();
        var stored = await StoredBeforeAMoveAsync(db, posts);
        remote.Objects[stored.Uri] = Note("1").ToJsonString();

        await posts.HandleAsync(Activity("Create", Carol, Note("3")), forwardedByRelay: false);

        Assert.Equal(["https://remote.example/notes/1", "https://remote.example/notes/3"], db.RemotePosts.Select(x => x.Uri).OrderBy(x => x));
    }

    private sealed class StubGifs(params string[] gifs) : IRemoteGifs
    {
        public List<string> Checked { get; } = [];

        /// <summary>Whose server doesn't answer.</summary>
        public HashSet<string> Unreachable { get; } = [];
        public Exception? FailOnce { get; set; }

        public Task<bool?> IsGifAsync(string url, CancellationToken cancellationToken = default)
        {
            Checked.Add(url);
            if (FailOnce is { } failure)
            {
                FailOnce = null;
                throw failure;
            }

            return Task.FromResult<bool?>(Unreachable.Contains(url) ? null : gifs.Contains(url));
        }
    }

    private static (AppDbContext, RemotePosts) NewWithGifs(IRemoteGifs gifs)
    {
        var db = TestInbox.NewDb();
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = "https://studiofed.example" });
        return (db, new RemotePosts(db, new StubRemoteActors(), options, NullLogger<RemotePosts>.Instance, gifs));
    }

    [Fact]
    public async Task Fetch_KeepsAPublicPostAsRelayed_FromAnAccountNobodyFollows_WithItsTimeInUtc()
    {
        var (db, posts, remote) = NewWithRemote();
        AddCarol(db);
        remote.Objects["https://remote.example/notes/1"] = Note("1", published: "2026-12-13T01:53:00+01:00").ToJsonString();

        var result = await posts.FetchAsync("https://remote.example/notes/1", dryRun: false);

        Assert.Equal(FetchPostOutcome.Stored, result.Outcome);
        var post = await db.RemotePosts.SingleAsync();
        Assert.NotNull(post.RelayedUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 0, 53, 0, TimeSpan.Zero), post.PublishedUtc);
        Assert.Equal(TimeSpan.Zero, post.PublishedUtc.Offset);

        Assert.Equal(FetchPostOutcome.AlreadyStored, (await posts.FetchAsync("https://remote.example/notes/1", dryRun: false)).Outcome);
        Assert.Single(db.RemotePosts);
    }

    [Fact]
    public async Task Fetch_DryRun_ReportsWhatItWouldKeep_WithoutSaving()
    {
        var (db, posts, remote) = NewWithRemote();
        AddCarol(db);
        remote.Objects["https://remote.example/notes/1"] = Note("1", images: 2).ToJsonString();

        var result = await posts.FetchAsync("https://remote.example/notes/1", dryRun: true);

        Assert.Equal(FetchPostOutcome.WouldStore, result.Outcome);
        Assert.Equal(2, result.Post!.Media.Count);
        Assert.Empty(db.RemotePosts);
    }

    [Fact]
    public async Task Fetch_SaysWhyAPostIsntKept()
    {
        var (db, posts, remote) = NewWithRemote();
        AddCarol(db);
        remote.Objects["https://remote.example/notes/2"] = Note("other").ToJsonString();
        remote.Objects["https://remote.example/notes/3"] = Note("3", images: 0).ToJsonString();
        remote.Objects["https://remote.example/notes/4"] = Note("4", to: [CarolFollowers], cc: [Public]).ToJsonString();

        var missing = await posts.FetchAsync("https://remote.example/notes/1", dryRun: false);
        var otherId = await posts.FetchAsync("https://remote.example/notes/2", dryRun: false);
        var noPhotos = await posts.FetchAsync("https://remote.example/notes/3", dryRun: false);
        var unlisted = await posts.FetchAsync("https://remote.example/notes/4", dryRun: false);

        Assert.All([missing, otherId, noPhotos, unlisted], x => Assert.Equal(FetchPostOutcome.Rejected, x.Outcome));
        Assert.Equal("couldn't be fetched from its server", missing.Reason);
        Assert.Contains("different id", otherId.Reason);
        Assert.Equal("no photos or video, or a direct message", noPhotos.Reason);
        Assert.Equal("unlisted post by an account nobody here follows", unlisted.Reason);
        Assert.Empty(db.RemotePosts);
    }

    [Fact]
    public async Task Fetch_KeepsAnUnlistedPost_FromAFollowedAccount_NotAsRelayed()
    {
        var (db, posts, remote) = NewWithRemote();
        Follow(db, true);
        remote.Objects["https://remote.example/notes/4"] = Note("4", to: [CarolFollowers], cc: [Public]).ToJsonString();

        var result = await posts.FetchAsync("https://remote.example/notes/4", dryRun: false);

        Assert.Equal(FetchPostOutcome.Stored, result.Outcome);
        var post = await db.RemotePosts.SingleAsync();
        Assert.Equal(RemotePostVisibility.Unlisted, post.Visibility);
        Assert.Null(post.RelayedUtc);
    }

    [Fact]
    public void FetchPostsCommand_DescribesTheOutcome_AndWhatWasParsed()
    {
        var post = new RemotePost
        {
            Uri = "https://remote.example/notes/1",
            Visibility = RemotePostVisibility.Public,
            PublishedUtc = new DateTimeOffset(2026, 12, 13, 0, 53, 0, TimeSpan.Zero),
            RelayedUtc = DateTimeOffset.UtcNow,
            Media = [new RemotePostMedia { Url = "https://media.remote.example/0.jpg", Kind = RemoteMediaKind.Image }]
        };

        var stored = Studiofed.Web.Commands.FetchPostsCommand.Describe(post.Uri, new FetchPostResult(FetchPostOutcome.Stored, null, post));
        var failed = Studiofed.Web.Commands.FetchPostsCommand.Describe(post.Uri, new FetchPostResult(FetchPostOutcome.Failed, "Cannot write DateTimeOffset", post));

        Assert.Equal($"stored: {post.Uri}{Environment.NewLine}  published 2026-12-13T00:53:00.0000000+00:00, public, 1 image, relayed", stored);
        Assert.StartsWith($"failed: {post.Uri}: Cannot write DateTimeOffset", failed);
    }

    // ---- helpers ----

    private static (AppDbContext, RemotePosts) New()
    {
        var (db, posts, _) = NewWithRemote();
        return (db, posts);
    }

    private static (AppDbContext, RemotePosts, StubRemoteActors) NewWithRemote()
    {
        var db = TestInbox.NewDb();
        var remote = new StubRemoteActors();
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = "https://studiofed.example" });
        return (db, new RemotePosts(db, remote, options, NullLogger<RemotePosts>.Instance), remote);
    }

    private static LocalUser AddUser(AppDbContext db, string username)
    {
        var user = new LocalUser { Username = username };
        db.LocalUsers.Add(user);
        db.SaveChanges();
        return user;
    }

    private static RemoteActor AddCarol(AppDbContext db)
    {
        var carol = new RemoteActor { Uri = Carol, Username = "carol", Domain = "remote.example", DisplayName = "Carol", FollowersUrl = CarolFollowers, Inbox = $"{Carol}/inbox", AvatarUrl = "https://media.remote.example/carol.png" };
        db.RemoteActors.Add(carol);
        db.SaveChanges();
        return carol;
    }

    // alice follows carol; returns alice.
    private static LocalUser Follow(AppDbContext db, bool accepted)
    {
        var alice = AddUser(db, "alice");
        var carol = AddCarol(db);
        db.RemoteFollows.Add(new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = carol.Id, FollowActivityId = "a", State = accepted ? RemoteFollowState.Accepted : RemoteFollowState.Pending });
        db.SaveChanges();
        return alice;
    }

    private static JsonElement Activity(string type, string actor, System.Text.Json.Nodes.JsonNode obj)
        => JsonSerializer.SerializeToElement(new System.Text.Json.Nodes.JsonObject
        {
            ["id"] = $"{actor}#{type.ToLowerInvariant()}-{Guid.NewGuid():N}",
            ["type"] = type,
            ["actor"] = actor,
            ["to"] = new System.Text.Json.Nodes.JsonArray(Public),
            ["object"] = obj
        });

    private static System.Text.Json.Nodes.JsonNode JsonValue(string value) => System.Text.Json.Nodes.JsonValue.Create(value);

    private static System.Text.Json.Nodes.JsonNode Tombstone(string id) => new System.Text.Json.Nodes.JsonObject { ["id"] = id, ["type"] = "Tombstone" };

    private static System.Text.Json.Nodes.JsonObject Attachment(string url, string mediaType, string? name = null, int? width = null)
    {
        var item = new System.Text.Json.Nodes.JsonObject { ["type"] = "Document", ["mediaType"] = mediaType, ["url"] = url, ["name"] = name };
        if (width is { } w)
        {
            item["width"] = w;
            item["height"] = w * 2 / 3;
        }

        return item;
    }

    private static System.Text.Json.Nodes.JsonObject Note(
        string slug,
        int images = 1,
        string content = "<p>Golden hour<br>at the pier</p>",
        string[]? to = null,
        string[]? cc = null,
        string[]? tags = null,
        string? inReplyTo = null,
        string? attributedTo = null,
        string? id = null,
        string? published = null,
        bool sensitive = false,
        string? summary = null,
        System.Text.Json.Nodes.JsonObject[]? extra = null)
    {
        var attachments = new System.Text.Json.Nodes.JsonArray();
        for (var i = 0; i < images; i++)
        {
            attachments.Add(Attachment($"https://media.remote.example/{i}.jpg", "image/jpeg", $"alt {i}", 1200));
        }

        foreach (var item in extra ?? [])
        {
            attachments.Add(item);
        }

        var note = new System.Text.Json.Nodes.JsonObject
        {
            ["id"] = id ?? $"https://remote.example/notes/{slug}",
            ["type"] = "Note",
            ["attributedTo"] = attributedTo ?? Carol,
            ["content"] = content,
            ["url"] = $"https://remote.example/@carol/{slug}",
            ["published"] = published ?? DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"),
            ["to"] = new System.Text.Json.Nodes.JsonArray([.. (to ?? [Public]).Select(x => (System.Text.Json.Nodes.JsonNode?)x)]),
            ["cc"] = new System.Text.Json.Nodes.JsonArray([.. (cc ?? [CarolFollowers]).Select(x => (System.Text.Json.Nodes.JsonNode?)x)]),
            ["sensitive"] = sensitive,
            ["summary"] = summary,
            ["attachment"] = attachments,
            ["tag"] = new System.Text.Json.Nodes.JsonArray([.. (tags ?? []).Select(t => (System.Text.Json.Nodes.JsonNode?)new System.Text.Json.Nodes.JsonObject { ["type"] = "Hashtag", ["name"] = t.StartsWith('#') ? t : $"#{t}" })])
        };
        if (inReplyTo is not null)
        {
            note["inReplyTo"] = inReplyTo;
        }

        return note;
    }

    private static Follows FollowsFor(AppDbContext db)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = "https://studiofed.example" });
        return new Follows(db, new StubRemoteActors(), new ActivityPubService(options), new PostgresActivityRepository(db), new PublicUrls(options));
    }

    private static HttpRequest Request()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("studiofed.example");
        return context.Request;
    }

    private static async Task<List<JsonElement>> FeedFor(AppDbContext db, LocalUser viewer, int limit = 30, DateTimeOffset? before = null)
    {
        var controller = new ApiFeedController(db, new FixedViewer(viewer), TestLikes.For(db), TestBoosts.For(db))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var result = Assert.IsType<OkObjectResult>(await controller.Get(limit, before, CancellationToken.None));
        return [.. JsonSerializer.SerializeToElement(result.Value, JsonSerializerOptions.Web).EnumerateArray()];
    }

    private static string? Caption(JsonElement post) => post.GetProperty("caption").GetString() is { } c && c.StartsWith("Golden", StringComparison.Ordinal) ? post.GetProperty("url").GetString()!.Split('/').Last() : post.GetProperty("caption").GetString();

    private static ApiRemotePostsController RemoteApi(AppDbContext db, LocalUser? viewer, RemoteContentAccess access = RemoteContentAccess.Public)
        => new(db, new FixedViewer(viewer), TestLikes.For(db), TestBoosts.For(db), Microsoft.Extensions.Options.Options.Create(new FederationOptions { RemoteContentAccess = access }))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

    private static FederationController SharedInbox(AppDbContext db, RemotePosts posts, string body)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = "https://studiofed.example" });
        var controller = new FederationController(
            new ActivityPubService(options),
            new PostgresActivityRepository(db),
            new PostgresUserRepository(db),
            new PostgresFollowRequestRepository(db),
            new NoInbox(),
            new PostgresImageRepository(db),
            TestLikes.For(db),
            new PostgresAnnounceActivityRepository(db),
            new NoFollows(),
            TestInbox.Trust(db),
            options,
            posts)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("studiofed.example");
        controller.HttpContext.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(body));
        return controller;
    }

    private sealed class NoInbox : IFederationInboxService
    {
        public Task ProcessInboundAsync(string username, string payloadJson, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FixedViewer(LocalUser? viewer) : IAuthService
    {
        public Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default)
            => Task.FromResult(viewer is null ? null : new AuthUser(viewer.Id, viewer.Username, null, UserRole.User, null));

        public Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
