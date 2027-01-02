using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Import.Pixelfed;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

/// <summary>
/// The Pixelfed import, the addresses it keeps working (Federation:PixelfedCompatibility) and the matching of
/// other servers' activities to imported posts. Pixelfed ran at https://studiofed.example, as Studiofed now does.
/// </summary>
public sealed class PixelfedImportTests
{
    private const long Andy = 100;
    private const long Bea = 101;
    private const long Carol = 200;
    private const long Dave = 201;
    private const long Erin = 202;
    private const long Blocked = 203;
    private const string CarolUri = "https://pixelfed.social/users/carol";
    private const string DaveUri = "https://mastodon.example/users/dave";
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];
    private static readonly (string Public, string Private) AndyKeys = NewKeys();

    [Fact]
    public async Task Import_CreatesTheAccount_WithPixelfedKeysPasswordAndProfile()
    {
        var kit = new Kit();
        var report = await kit.RunAsync(Sample());

        Assert.Empty(report.Errors);
        var andy = await kit.Db.LocalUsers.SingleAsync(x => x.Username == "andy");
        Assert.Equal("Andy N", andy.DisplayName);
        Assert.Equal("Takes photos & walks.", andy.Summary);
        Assert.Equal("andy@example.com", andy.Email);
        Assert.Equal(UserRole.Admin, andy.Role);
        Assert.True(andy.AutoApproveFollows);
        Assert.StartsWith("$2y$", andy.PasswordHash);
        Assert.Equal(new DateTimeOffset(2025, 3, 9, 13, 0, 0, TimeSpan.Zero), andy.CreatedUtc);
        Assert.True(SameKey(AndyKeys.Public, andy.PublicKeyPem!));
        Assert.True(SameKey(AndyKeys.Public, PublicHalf(andy.PrivateKeyPem!)));
        Assert.NotNull(andy.IconUrl);
        Assert.True(kit.Storage.Objects.ContainsKey(andy.IconUrl!));
        Assert.Equal("/@andy", (await kit.Db.LegacyRedirects.FindAsync("/i/web/profile/100"))!.Location);

        var bea = await kit.Db.LocalUsers.SingleAsync(x => x.Username == "bea");
        Assert.False(bea.AutoApproveFollows);
        Assert.Equal(UserRole.User, bea.Role);
        Assert.Contains(report.Warnings, x => x.Contains("bea") && x.Contains("two-factor") && x.Contains("set it up again"));
    }

    [Fact]
    public async Task Import_KeepsPixelfedIds_AndStoresTheImagesInOrder()
    {
        var kit = new Kit();
        await kit.RunAsync(Sample());

        var post = await kit.Db.ImagePosts.Include(x => x.Media).SingleAsync(x => x.LegacyUri == $"{Base}/p/andy/1000");
        Assert.Equal("Sunset over the hills #sunset", post.Caption);
        Assert.Equal(["sunset"], post.Tags);
        Assert.Equal(PostVisibility.Public, post.Visibility);
        Assert.Equal(new DateTimeOffset(2025, 4, 1, 18, 0, 0, TimeSpan.Zero), post.CreatedUtc);
        var media = post.Ordered;
        Assert.Equal(2, media.Count);
        Assert.Equal("The first one", media[0].AltText);
        Assert.Equal("LKO2?U%2Tw=w", media[0].BlurHash);
        Assert.Null(media[1].AltText);
        Assert.All(media, x => Assert.Equal("image/jpeg", x.ContentType));
        Assert.All(media, x => Assert.Equal((1200, 800), (x.Width!.Value, x.Height!.Value)));
        Assert.Equal(kit.Files.Bytes["https://cdn.example/m/one.jpg"], kit.Storage.Objects[media[0].ObjectKey].Content);
        Assert.Equal(kit.Files.Bytes["public/m/_v2/100/two.jpg"], kit.Storage.Objects[media[1].ObjectKey].Content);
        // The account watermarks its licence (the default), so the renditions made during the import carry it.
        Assert.Equal(PhotoLicense.AllRightsReserved, post.License);
        Assert.All(media, x => Assert.All(MediaRenditionService.KeysFor(x.ObjectKey, new Watermark("© All rights reserved")), key => Assert.True(kit.Storage.Objects.ContainsKey(key))));

        var outbox = await kit.Db.FederatedActivities.SingleAsync(x => x.ActivityId == $"{post.Id}:create");
        Assert.Null(outbox.DestinationInbox);
        using var create = JsonDocument.Parse(outbox.PayloadJson);
        Assert.Equal($"{Base}/p/andy/1000", create.RootElement.GetProperty("object").GetProperty("id").GetString());
        Assert.Equal(post.CreatedUtc, outbox.CreatedUtc);

        Assert.Equal($"/photo/{post.Id}", (await kit.Db.LegacyRedirects.FindAsync("/i/web/post/1000"))!.Location);
        Assert.Equal(MediaUrls.PostMedia(post.Id, media[1].Id), (await kit.Db.LegacyRedirects.FindAsync("/storage/m/_v2/100/two.jpg"))!.Location);
        Assert.Equal(MediaUrls.PostMedia(post.Id, media[1].Id), (await kit.Db.LegacyRedirects.FindAsync("/storage/m/_v2/100/two_thumb.jpg"))!.Location);
    }

    [Fact]
    public async Task Import_CarriesLicences_AndAccountSettings()
    {
        var kit = new Kit();
        await kit.RunAsync(Sample());

        // Pixelfed's licence ids: none (all rights reserved), 16 (CC BY-NC-ND), and a default of 14 (CC BY-NC-SA).
        Assert.Equal(PhotoLicense.AllRightsReserved, (await kit.Db.ImagePosts.SingleAsync(x => x.LegacyUri == $"{Base}/p/andy/1000")).License);
        Assert.Equal(PhotoLicense.CcByNcNd, (await kit.Db.ImagePosts.SingleAsync(x => x.LegacyUri == $"{Base}/p/andy/1001")).License);
        var andy = await kit.Db.LocalUsers.SingleAsync(x => x.Username == "andy");
        var bea = await kit.Db.LocalUsers.SingleAsync(x => x.Username == "bea");
        Assert.Equal((PhotoLicense.CcByNcSa, true), (andy.DefaultLicense, andy.ExpandContentWarnings));
        Assert.Equal((PhotoLicense.AllRightsReserved, false), (bea.DefaultLicense, bea.ExpandContentWarnings));
    }

    [Fact]
    public async Task Import_MapsVisibility_AndLeavesOutWhatStudiofedCantShow()
    {
        var kit = new Kit();
        var report = await kit.RunAsync(Sample());

        var unlisted = await kit.Db.ImagePosts.Include(x => x.Media).SingleAsync(x => x.LegacyUri == $"{Base}/p/andy/1001");
        Assert.Equal(PostVisibility.Unlisted, unlisted.Visibility);
        Assert.Single(unlisted.Media);
        Assert.Contains(report.Warnings, x => x.Contains("/p/andy/1001") && x.Contains("video"));
        Assert.Equal((true, "Bright flashes"), (unlisted.Sensitive, unlisted.ContentWarning));

        var followersOnly = await kit.Db.ImagePosts.SingleAsync(x => x.LegacyUri == $"{Base}/p/andy/1002");
        Assert.Equal(PostVisibility.FollowersOnly, followersOnly.Visibility);
        // Pixelfed ignores cw_summary on a status that isn't marked NSFW, so the import does too.
        Assert.Equal((false, (string?)null), (followersOnly.Sensitive, followersOnly.ContentWarning));
        Assert.False((await kit.Db.ImagePosts.SingleAsync(x => x.LegacyUri == $"{Base}/p/andy/1000")).Sensitive);
        Assert.False(await kit.Db.FederatedActivities.AnyAsync(x => x.ActivityId == $"{followersOnly.Id}:create"));

        Assert.False(await kit.Db.ImagePosts.AnyAsync(x => x.LegacyUri == $"{Base}/p/andy/1003"));
        Assert.False(await kit.Db.ImagePosts.AnyAsync(x => x.LegacyUri == $"{Base}/p/andy/1004"));
        Assert.Equal(1, report.Skipped["posts: direct message or draft"]);
        Assert.Equal(1, report.Skipped["posts: text only"]);
        Assert.Equal(3, report.Count("posts"));
        Assert.Equal(4, report.Count("images"));
    }

    [Fact]
    public async Task Import_BringsBoostsByAccountsHere_Once_WithoutSendingThem()
    {
        var kit = new Kit();
        var data = Sample();
        var daves = data.Statuses.Single(x => x.ReblogOfId is not null);
        data.Statuses.AddRange(
        [
            daves with { Id = 3001, ProfileId = Bea, Uri = null, CreatedAt = At(2025, 4, 6) },
            daves with { Id = 3002, ProfileId = Bea, Uri = null, CreatedAt = At(2025, 4, 7) },
            daves with { Id = 3003, ProfileId = Bea, Uri = null, ReblogOfId = 1002 }
        ]);

        await kit.RunAsync(data);
        await kit.RunAsync(data);

        var bea = await kit.Db.LocalUsers.SingleAsync(x => x.Username == "bea");
        var boost = await kit.Db.AnnounceActivities.SingleAsync(x => x.LocalUserId != null);
        Assert.Equal(bea.Id, boost.LocalUserId);
        Assert.Equal((await kit.Db.ImagePosts.SingleAsync(x => x.LegacyUri == $"{Base}/p/andy/1000")).Id, boost.PostId);
        Assert.Equal($"{Base}/p/bea/3001/activity", boost.ActivityId);
        Assert.Equal(At(2025, 4, 6), boost.CreatedUtc);
        Assert.DoesNotContain(await kit.Db.FederatedActivities.ToListAsync(), x => x.Type == "Announce");
    }

    [Fact]
    public async Task Import_BringsCommentsLikesAndBoosts()
    {
        var kit = new Kit();
        var report = await kit.RunAsync(Sample());
        var post = await kit.Db.ImagePosts.SingleAsync(x => x.LegacyUri == $"{Base}/p/andy/1000");
        var andy = await kit.Db.LocalUsers.SingleAsync(x => x.Username == "andy");

        var comments = await kit.Db.Comments.Where(x => x.PostId == post.Id).OrderBy(x => x.CreatedUtc).ToListAsync();
        Assert.Equal(2, comments.Count);
        Assert.Equal(CarolUri, comments[0].RemoteActorId);
        Assert.Equal("https://pixelfed.social/p/carol/2000", comments[0].Uri);
        Assert.Equal("Lovely light!", comments[0].Content);
        Assert.Equal(andy.Id, comments[1].LocalUserId);
        Assert.Equal($"{Base}/p/andy/2001", comments[1].Uri);
        Assert.Equal("Thanks", comments[1].Content);
        Assert.Equal("Gushing", comments[1].ContentWarning);
        Assert.Null(comments[0].ContentWarning);
        Assert.Equal(1, report.Skipped["comments: reply to a comment"]);

        var likes = await kit.Db.LikeActivities.Where(x => x.PostId == post.Id).ToListAsync();
        Assert.Equal(3, likes.Count);
        Assert.Contains(likes, x => x.RemoteActorId == CarolUri);
        Assert.Contains(likes, x => x.RemoteActorId == DaveUri);
        Assert.Contains(likes, x => x.LocalUserId == andy.Id);
        Assert.Equal(1, report.Skipped["likes: like of a post from another server"]);
        Assert.Equal(1, report.Skipped["likes: like of a comment"]);

        var boost = await kit.Db.AnnounceActivities.SingleAsync();
        Assert.Equal(post.Id, boost.PostId);
        Assert.Equal(DaveUri, boost.RemoteActorId);
        Assert.Equal("https://mastodon.example/users/dave/statuses/3000/activity", boost.ActivityId);

        var carol = await kit.Db.RemoteActors.SingleAsync(x => x.Uri == CarolUri);
        Assert.Equal("carol", carol.Username);
        Assert.Equal("pixelfed.social", carol.Domain);
        Assert.Equal($"{CarolUri}/inbox", carol.Inbox);
        Assert.Equal("https://pixelfed.social/f/inbox", carol.SharedInbox);
        Assert.Equal("Carol likes cameras", carol.Summary);
    }

    [Fact]
    public async Task Import_TurnsPublicCollectionsIntoAlbums()
    {
        var kit = new Kit();
        var data = Sample();
        data.Collections.Add(new PfCollection(7, Andy, "Best of", "My favourites", "public", At(2025, 4, 1)));
        data.Collections.Add(new PfCollection(8, Andy, "Drafts", null, "draft", At(2025, 4, 2)));
        data.CollectionItems.Add(new PfCollectionItem(7, 2, "App\\Status", 1000));
        data.CollectionItems.Add(new PfCollectionItem(7, 1, "App\\Status", 424242));

        var report = await kit.RunAsync(data);

        var album = await kit.Db.Albums.Include(x => x.Items).SingleAsync();
        var post = await kit.Db.ImagePosts.SingleAsync(x => x.LegacyUri == $"{Base}/p/andy/1000");
        Assert.Equal(("Best of", "My favourites", AlbumKind.Manual), (album.Title, album.Description, album.Kind));
        Assert.Equal(post.Id, Assert.Single(album.Items).PostId);
        Assert.Equal(1, report.Imported["albums"]);
        Assert.Equal(1, report.Skipped["albums: private or draft collection"]);
        Assert.Equal(1, report.Skipped["album posts: post that wasn't imported"]);
        Assert.Equal($"/@andy/albums/{album.Id}", (await kit.Db.LegacyRedirects.FindAsync("/c/7"))!.Location);

        var again = await kit.RunAsync(data);
        Assert.Equal(1, again.AlreadyThere["albums"]);
        Assert.Single(await kit.Db.Albums.ToListAsync());
    }

    [Fact]
    public async Task Import_BringsFollowsBothWays_AndWaitingRequests()
    {
        var kit = new Kit();
        var report = await kit.RunAsync(Sample());
        var andy = await kit.Db.LocalUsers.SingleAsync(x => x.Username == "andy");
        var bea = await kit.Db.LocalUsers.SingleAsync(x => x.Username == "bea");

        var follower = await kit.Db.FollowRequests.SingleAsync(x => x.LocalUserId == andy.Id && x.RemoteActorId == CarolUri);
        Assert.True(follower.Approved);
        Assert.Null(follower.FollowerUserId);
        Assert.Equal($"{CarolUri}/inbox", follower.RemoteInbox);

        var local = await kit.Db.FollowRequests.SingleAsync(x => x.LocalUserId == andy.Id && x.FollowerUserId == bea.Id);
        Assert.True(local.Approved);
        Assert.Equal($"{Base}/users/bea", local.RemoteActorId);
        Assert.Equal(string.Empty, local.RemoteInbox);

        var following = await kit.Db.RemoteFollows.Include(x => x.RemoteActor).SingleAsync(x => x.LocalUserId == andy.Id);
        Assert.Equal(DaveUri, following.RemoteActor!.Uri);
        Assert.Equal(RemoteFollowState.Accepted, following.State);
        Assert.Null(following.RemoteActor.OutboxFetchedUtc);

        var waiting = await kit.Db.FollowRequests.SingleAsync(x => x.LocalUserId == bea.Id);
        Assert.False(waiting.Approved);
        Assert.Equal("https://pixelfed.social/users/erin#follows/77", waiting.ActivityId);
        Assert.Equal(1, report.Count("follow requests"));
    }

    [Fact]
    public async Task Import_SendsNothingToOtherServers()
    {
        var kit = new Kit();
        await kit.RunAsync(Sample());

        Assert.False(await kit.Db.FederatedActivities.AnyAsync(x => x.DestinationInbox != null));
        Assert.All(await kit.Db.FederatedActivities.ToListAsync(), x => Assert.Equal("Create", x.Type));
    }

    [Fact]
    public async Task Import_RefusesAnotherDomain_UnlessAllowed_AndThenLeavesFollowsOut()
    {
        var kit = new Kit();
        var refused = await Assert.ThrowsAsync<PixelfedImportException>(() => kit.RunAsync(Sample(), appUrl: "https://pixelfed.example"));
        Assert.Contains("--allow-domain-change", refused.Message);
        Assert.False(await kit.Db.LocalUsers.AnyAsync());

        var report = await kit.RunAsync(Sample(), appUrl: "https://pixelfed.example", allowDomainChange: true);

        Assert.True(await kit.Db.ImagePosts.AnyAsync(x => x.LegacyUri == $"{Base}/p/andy/1000"));
        Assert.False(await kit.Db.FollowRequests.AnyAsync());
        Assert.False(await kit.Db.RemoteFollows.AnyAsync());
        Assert.Equal(4, report.Skipped["follows: the domain changed, and they follow the old address"]);
    }

    [Fact]
    public async Task Import_NeedsPublicBaseUrl()
    {
        var kit = new Kit(baseUrl: null);
        var refused = await Assert.ThrowsAsync<PixelfedImportException>(() => kit.RunAsync(Sample()));
        Assert.Contains("PublicBaseUrl", refused.Message);
    }

    [Fact]
    public async Task Import_RunAgain_AddsNothingNew()
    {
        var kit = new Kit();
        await kit.RunAsync(Sample());
        var counts = await kit.CountsAsync();
        var objects = kit.Storage.Objects.Count;

        var again = await kit.RunAsync(Sample());

        Assert.Empty(again.Imported);
        Assert.Equal(counts, await kit.CountsAsync());
        Assert.Equal(objects, kit.Storage.Objects.Count);
        Assert.Equal(3, again.AlreadyThere["posts"]);
        Assert.Equal(2, again.AlreadyThere["users"]);
        Assert.Equal(1, again.AlreadyThere["followers"]);
    }

    [Fact]
    public async Task DryRun_ReportsWithoutWritingOrReadingFiles()
    {
        var kit = new Kit();
        var report = await kit.RunAsync(Sample(), dryRun: true);

        Assert.Equal(3, report.Count("posts"));
        Assert.Equal(2, report.Count("users"));
        Assert.Equal(3, report.Count("likes"));
        Assert.Equal(1, report.Count("followers"));
        Assert.Equal((0, 0, 0, 0, 0), await kit.CountsAsync());
        Assert.Empty(kit.Storage.Objects);
        Assert.Empty(kit.Files.Requested);
    }

    [Fact]
    public async Task Import_LeavesOutAPostWhoseImageCantBeRead_AndRetriesItNextTime()
    {
        var kit = new Kit();
        kit.Files.Bytes.Remove("public/m/_v2/100/four.jpg");

        var report = await kit.RunAsync(Sample());

        Assert.Contains(report.Errors, x => x.Contains("/p/andy/1002"));
        Assert.False(await kit.Db.ImagePosts.AnyAsync(x => x.LegacyUri == $"{Base}/p/andy/1002"));
        Assert.False(await kit.Db.LegacyRedirects.AnyAsync(x => x.Path == "/i/web/post/1002"));
        Assert.Equal(2, await kit.Db.ImagePosts.CountAsync());

        kit.Files.Bytes["public/m/_v2/100/four.jpg"] = Jpeg;
        var retry = await kit.RunAsync(Sample());

        Assert.Empty(retry.Errors);
        Assert.Equal(1, retry.Count("posts"));
        Assert.True(await kit.Db.ImagePosts.AnyAsync(x => x.LegacyUri == $"{Base}/p/andy/1002"));
    }

    [Fact]
    public async Task Import_WarnsOfImagesThatCantBeDecoded_AndKeepsTheirPosts()
    {
        var kit = new Kit { Damaged = true };

        var report = await kit.RunAsync(Sample());

        Assert.Empty(report.Errors);
        Assert.Contains(report.Warnings, x => x.Contains("/p/andy/1002") && x.Contains("four.jpg") && x.Contains("can't be decoded"));
        Assert.True(await kit.Db.ImagePosts.AnyAsync(x => x.LegacyUri == $"{Base}/p/andy/1002"));
    }

    [Fact]
    public async Task Import_TakesOverAnEmptyAccount_ButNotOneWithPosts()
    {
        var kit = new Kit();
        var empty = AddUser(kit.Db, "andy");

        var report = await kit.RunAsync(Sample());

        Assert.Equal(empty.Id, (await kit.Db.LocalUsers.SingleAsync(x => x.Username == "andy")).Id);
        Assert.Contains(report.Warnings, x => x.Contains("took over"));
        Assert.True(await kit.Db.ImagePosts.AnyAsync(x => x.OwnerId == empty.Id));

        var other = new Kit();
        var busy = AddUser(other.Db, "Andy");
        AddPost(other.Db, busy);

        var refused = await other.RunAsync(Sample());

        Assert.Contains(refused.Errors, x => x.Contains("already has posts"));
        Assert.False(await other.Db.ImagePosts.AnyAsync(x => x.LegacyUri != null && x.OwnerId == busy.Id));
        Assert.True(await other.Db.LocalUsers.AnyAsync(x => x.Username == "bea"));
    }

    [Fact]
    public async Task Import_CopiesServerBlocks_AndSkipsBlockedAccounts()
    {
        var kit = new Kit();
        var report = await kit.RunAsync(Sample());

        var block = await kit.Db.BlockedDomains.SingleAsync();
        Assert.Equal("bad.example", block.Domain);
        Assert.Equal(DomainBlockSeverity.Suspend, block.Severity);
        Assert.False(await kit.Db.RemoteActors.AnyAsync(x => x.Domain == "bad.example"));
        Assert.False(await kit.Db.LikeActivities.AnyAsync(x => x.RemoteActorId!.Contains("bad.example")));
        Assert.Equal(1, report.Skipped["likes: account deleted, unknown or blocked"]);
    }

    [Fact]
    public async Task Import_CountsAccountFilters_WithoutImportingThem()
    {
        var kit = new Kit();
        var report = await kit.RunAsync(Sample());

        Assert.Equal(1, report.Skipped["account blocks and mutes: Studiofed's blocks apply to the whole server: add the ones you want in Admin"]);
        Assert.False(await kit.Db.BlockedUsers.AnyAsync());
    }

    [Fact]
    public async Task Import_GivesANewKey_WhenPixelfedsKeysDontMatch()
    {
        var data = Sample();
        var other = NewKeys();
        var andy = data.Profiles.Single(x => x.Id == Andy);
        data.Profiles[data.Profiles.IndexOf(andy)] = andy with { PublicKey = other.Public };
        var kit = new Kit();

        var report = await kit.RunAsync(data);

        var user = await kit.Db.LocalUsers.SingleAsync(x => x.Username == "andy");
        Assert.False(SameKey(AndyKeys.Public, user.PublicKeyPem!));
        Assert.True(SameKey(user.PublicKeyPem!, PublicHalf(user.PrivateKeyPem!)));
        Assert.Contains(report.Warnings, x => x.Contains("new one"));
    }

    private const string OldServer = "https://pixelfed.example";

    /// <summary>Sample() as read for --user andy.</summary>
    private static PixelfedData AndyOnly()
    {
        var data = Sample();
        data.Users.RemoveAll(x => x.ProfileId != Andy);
        return data;
    }

    /// <summary>AndyOnly() with a public collection of andy's holding 1000 and 1001.</summary>
    private static PixelfedData SampleWithAlbum()
    {
        var data = AndyOnly();
        data.Collections.Add(new PfCollection(7, Andy, "Best of", "My favourites", "public", At(2025, 4, 1)));
        data.CollectionItems.Add(new PfCollectionItem(7, 1, "App\\Status", 1001));
        data.CollectionItems.Add(new PfCollectionItem(7, 2, "App\\Status", 1000));
        return data;
    }

    [Fact]
    public async Task PostsOnly_CopiesPostsAndAlbums_IntoTheExistingAccount_WithItsOwnAddresses()
    {
        var kit = new Kit();
        var andy = AddUser(kit.Db, "andy");
        andy.PasswordHash = "studiofed-hash";
        andy.DisplayName = "Andy here";
        (andy.PublicKeyPem, andy.PrivateKeyPem) = UserKeys.Generate();
        var keys = andy.PublicKeyPem;
        await kit.Db.SaveChangesAsync();

        var report = await kit.RunAsync(SampleWithAlbum(), appUrl: OldServer, postsOnly: true, targets: []);

        Assert.Empty(report.Errors);
        Assert.Equal(3, report.Count("posts"));
        Assert.Equal(4, report.Count("images"));
        Assert.Equal(1, report.Count("albums"));
        Assert.Equal("andy", report.Accounts["andy"]);

        var post = await kit.Db.ImagePosts.Include(x => x.Media).SingleAsync(x => x.ImportedFrom == $"{OldServer}/p/andy/1000");
        Assert.Equal(andy.Id, post.OwnerId);
        Assert.Null(post.LegacyUri);
        Assert.Equal("Sunset over the hills #sunset", post.Caption);
        Assert.Equal(["sunset"], post.Tags);
        Assert.Equal(new DateTimeOffset(2025, 4, 1, 18, 0, 0, TimeSpan.Zero), post.CreatedUtc);
        Assert.Equal(["The first one", null], post.Ordered.Select(x => x.AltText));
        var unlisted = await kit.Db.ImagePosts.SingleAsync(x => x.ImportedFrom == $"{OldServer}/p/andy/1001");
        Assert.Equal((PostVisibility.Unlisted, true, "Bright flashes", PhotoLicense.CcByNcNd), (unlisted.Visibility, unlisted.Sensitive, unlisted.ContentWarning, unlisted.License));
        Assert.Equal(PostVisibility.FollowersOnly, (await kit.Db.ImagePosts.SingleAsync(x => x.ImportedFrom == $"{OldServer}/p/andy/1002")).Visibility);

        // Listed in the outbox under this server's own address, sent nowhere.
        var outbox = await kit.Db.FederatedActivities.SingleAsync(x => x.ActivityId == $"{post.Id}:create");
        using var create = JsonDocument.Parse(outbox.PayloadJson);
        Assert.Equal($"{Base}/posts/{post.Id}", create.RootElement.GetProperty("object").GetProperty("id").GetString());
        Assert.False(await kit.Db.FederatedActivities.AnyAsync(x => x.DestinationInbox != null));

        var album = await kit.Db.Albums.Include(x => x.Items).SingleAsync();
        Assert.Equal(($"{OldServer}/c/7", "Best of", andy.Id), (album.ImportedFrom, album.Title, album.OwnerId));
        Assert.Equal([unlisted.Id, post.Id], album.Items.OrderBy(x => x.Position).Select(x => x.PostId));

        // Pixelfed keeps its addresses, and the account stays as it was.
        Assert.False(await kit.Db.LegacyRedirects.AnyAsync());
        var after = await kit.Db.LocalUsers.SingleAsync(x => x.Id == andy.Id);
        Assert.Equal(("studiofed-hash", "Andy here", keys, (string?)null, (string?)null), (after.PasswordHash, after.DisplayName, after.PublicKeyPem, after.Email, after.IconUrl));
        Assert.False(await kit.Db.LocalUsers.AnyAsync(x => x.Username == "bea"));
    }

    [Fact]
    public async Task PostsOnly_LeavesEverythingElseOnPixelfed()
    {
        var kit = new Kit();
        AddUser(kit.Db, "andy");

        var report = await kit.RunAsync(Sample(), appUrl: OldServer, postsOnly: true);

        Assert.Equal((1, 3, 0, 0, 0), await kit.CountsAsync());
        Assert.False(await kit.Db.AnnounceActivities.AnyAsync());
        Assert.False(await kit.Db.RemoteActors.AnyAsync());
        Assert.False(await kit.Db.BlockedDomains.AnyAsync());
        Assert.Equal(["images", "posts"], report.Imported.Keys);
        Assert.DoesNotContain(report.Skipped.Keys, x => x.StartsWith("comments", StringComparison.Ordinal) || x.StartsWith("likes", StringComparison.Ordinal) || x.StartsWith("follows", StringComparison.Ordinal) || x.StartsWith("account blocks", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PostsOnly_GoesToAnotherName_AndKeepsTheAccountsOwnPosts()
    {
        var kit = new Kit();
        var andrew = AddUser(kit.Db, "andrew");
        var own = AddPost(kit.Db, andrew);

        var report = await kit.RunAsync(AndyOnly(), appUrl: OldServer, postsOnly: true, targets: new() { ["ANDY"] = "Andrew" });

        Assert.Empty(report.Errors);
        Assert.Equal("andrew", report.Accounts["andy"]);
        Assert.Equal(4, await kit.Db.ImagePosts.CountAsync(x => x.OwnerId == andrew.Id));
        Assert.True(await kit.Db.ImagePosts.AnyAsync(x => x.Id == own.Id));
        Assert.True(await kit.Db.ImagePosts.AnyAsync(x => x.ImportedFrom == $"{OldServer}/p/andy/1000" && x.OwnerId == andrew.Id));
    }

    [Fact]
    public async Task PostsOnly_NeedsAnActiveAccountHere()
    {
        var kit = new Kit();
        var data = Sample();

        var missing = await kit.RunAsync(data, appUrl: OldServer, postsOnly: true);

        Assert.Contains(missing.Errors, x => x.Contains("no account named andy"));
        Assert.Contains(missing.Errors, x => x.Contains("no account named bea"));
        Assert.False(await kit.Db.ImagePosts.AnyAsync());
        Assert.False(await kit.Db.LocalUsers.AnyAsync());

        var suspended = AddUser(kit.Db, "andy");
        suspended.SuspendedUtc = DateTimeOffset.UtcNow;
        await kit.Db.SaveChangesAsync();

        var refused = await kit.RunAsync(data, appUrl: OldServer, postsOnly: true);

        Assert.Contains(refused.Errors, x => x.Contains("suspended or deleted"));
        Assert.False(await kit.Db.ImagePosts.IgnoreQueryFilters().AnyAsync());
    }

    [Fact]
    public async Task PostsOnly_PointsOutAMissingAlias()
    {
        var kit = new Kit();
        var andy = AddUser(kit.Db, "andy");

        var report = await kit.RunAsync(Sample(), appUrl: OldServer, postsOnly: true);
        Assert.Contains(report.Warnings, x => x.Contains($"{OldServer}/users/andy") && x.Contains("alias"));

        andy.AlsoKnownAs = [$"{OldServer}/users/andy"];
        await kit.Db.SaveChangesAsync();
        var again = await kit.RunAsync(Sample(), appUrl: OldServer, postsOnly: true);
        Assert.DoesNotContain(again.Warnings, x => x.Contains("alias"));
    }

    [Fact]
    public async Task PostsOnly_RunAgain_AddsNothingNew_AndRetriesFailures()
    {
        var kit = new Kit();
        AddUser(kit.Db, "andy");
        kit.Files.Bytes.Remove("public/m/_v2/100/four.jpg");

        var first = await kit.RunAsync(SampleWithAlbum(), appUrl: OldServer, postsOnly: true);

        Assert.Contains(first.Errors, x => x.Contains($"{OldServer}/p/andy/1002"));
        Assert.Equal(2, await kit.Db.ImagePosts.CountAsync());

        kit.Files.Bytes["public/m/_v2/100/four.jpg"] = Jpeg;
        var objects = kit.Storage.Objects.Count;
        var again = await kit.RunAsync(SampleWithAlbum(), appUrl: OldServer, postsOnly: true);

        Assert.Empty(again.Errors);
        Assert.Equal(1, again.Count("posts"));
        Assert.Equal(2, again.AlreadyThere["posts"]);
        Assert.Equal(1, again.AlreadyThere["albums"]);
        Assert.Equal(3, await kit.Db.ImagePosts.CountAsync());
        Assert.Single(await kit.Db.Albums.ToListAsync());
        Assert.True(kit.Storage.Objects.Count > objects);
    }

    [Fact]
    public async Task PostsOnly_DryRun_WritesAndReadsNothing()
    {
        var kit = new Kit();
        AddUser(kit.Db, "andy");

        var report = await kit.RunAsync(SampleWithAlbum(), appUrl: OldServer, postsOnly: true, dryRun: true);

        Assert.Equal((3, 1), (report.Count("posts"), report.Count("albums")));
        Assert.False(await kit.Db.ImagePosts.AnyAsync());
        Assert.False(await kit.Db.Albums.AnyAsync());
        Assert.Empty(kit.Files.Requested);
    }

    [Fact]
    public async Task PostsOnly_CopiesFromTheSameDomainToo_WithoutPixelfedIds()
    {
        var kit = new Kit();
        AddUser(kit.Db, "andy");

        await kit.RunAsync(Sample(), postsOnly: true);

        Assert.True(await kit.Db.ImagePosts.AnyAsync(x => x.ImportedFrom == $"{Base}/p/andy/1000" && x.LegacyUri == null));
    }

    [Fact]
    public async Task Source_PostsOnly_ReadsOnlyTheAccountsOwnPosts()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        // No likes, followers, avatars or instances tables: a posts-only read never asks for them.
        await Execute(connection, """
            CREATE TABLE users (id INTEGER, profile_id INTEGER, username TEXT, deleted_at TEXT);
            CREATE TABLE profiles (id INTEGER, domain TEXT, username TEXT, deleted_at TEXT);
            CREATE TABLE statuses (id INTEGER, profile_id INTEGER, in_reply_to_id INTEGER, reblog_of_id INTEGER, deleted_at TEXT);
            CREATE TABLE media (id INTEGER, status_id INTEGER);
            CREATE TABLE hashtags (id INTEGER, name TEXT);
            CREATE TABLE status_hashtags (status_id INTEGER, hashtag_id INTEGER);
            CREATE TABLE collections (id INTEGER, profile_id INTEGER, title TEXT, visibility TEXT);
            CREATE TABLE collection_items (collection_id INTEGER, "order" INTEGER, object_type TEXT, object_id INTEGER);
            INSERT INTO users VALUES (1, 100, 'andy', NULL);
            INSERT INTO profiles VALUES (100, NULL, 'andy', NULL), (200, 'x.example', 'carol', NULL);
            INSERT INTO statuses VALUES (1, 100, NULL, NULL, NULL), (2, 100, NULL, NULL, '2025-01-01'), (3, 200, 1, NULL, NULL);
            INSERT INTO collections VALUES (7, 100, 'Best', 'public');
            INSERT INTO collection_items VALUES (7, 1, 'App\Status', 1);
            """);

        var data = await PixelfedSource.ReadAsync(connection, ["andy"], postsOnly: true);

        Assert.Equal(1L, Assert.Single(data.Statuses).Id);
        Assert.Equal("andy", Assert.Single(data.Profiles).Username);
        Assert.Equal(7L, Assert.Single(data.Collections).Id);
        Assert.Single(data.CollectionItems);
        Assert.Empty(data.Likes);
        Assert.Empty(data.Followers);
    }

    [Fact]
    public void Command_ReadsPostsOnly_AndNameMappings()
    {
        Assert.True(PixelfedImportCommand.TryParse(
            ["--app-url", "https://p.example", "--source", "x", "--posts-only", "--user", "andy=andrew", "--user", "bea"], out var parsed, out _));
        Assert.True(parsed.PostsOnly);
        Assert.Equal(["andy", "bea"], parsed.Users);
        Assert.Equal("andrew", parsed.Targets["ANDY"]);
        Assert.Single(parsed.Targets);

        Assert.False(PixelfedImportCommand.TryParse(["--app-url", "https://p.example", "--source", "x", "--posts-only"], out _, out var noUser));
        Assert.Contains("--user", noUser);
        Assert.False(PixelfedImportCommand.TryParse(["--app-url", "https://p.example", "--source", "x", "--user", "andy=andrew"], out _, out var notPostsOnly));
        Assert.Contains("--posts-only", notPostsOnly);
        Assert.False(PixelfedImportCommand.TryParse(["--app-url", "https://p.example", "--source", "x", "--posts-only", "--user", "andy="], out _, out var empty));
        Assert.Contains("andy=", empty);
    }

    [Theory]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xDB }, "image/jpg", "image/jpeg", ".jpg")]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, "image/jpeg", "image/png", ".png")]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x45, 0x42, 0x50 }, null, "image/webp", ".webp")]
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 }, null, "image/gif", ".gif")]
    [InlineData(new byte[] { 0, 0, 0, 0x18, 0x66, 0x74, 0x79, 0x70, 0x68, 0x65, 0x69, 0x63 }, "image/heic", "image/heic", ".heic")]
    [InlineData(new byte[] { 1, 2, 3 }, "image/jpg", "image/jpeg", ".jpeg")]
    public void Sniff_TakesTheTypeFromTheBytes(byte[] bytes, string? mime, string type, string extension)
        => Assert.Equal((type, extension), PixelfedImporter.Sniff(bytes, "public/m/x.jpeg", mime));

    [Fact]
    public void KeyPair_AcceptsPkcs1AndPkcs8_AndRefusesAMismatch()
    {
        using var rsa = RSA.Create(2048);
        var published = rsa.ExportSubjectPublicKeyInfoPem();

        Assert.True(SameKey(published, PixelfedImporter.KeyPair(rsa.ExportRSAPrivateKeyPem(), published)!.Value.PublicKeyPem));
        Assert.True(SameKey(published, PixelfedImporter.KeyPair(rsa.ExportPkcs8PrivateKeyPem(), null)!.Value.PublicKeyPem));
        Assert.Null(PixelfedImporter.KeyPair(rsa.ExportPkcs8PrivateKeyPem(), NewKeys().Public));
        Assert.Null(PixelfedImporter.KeyPair("not a key", published));
        Assert.Null(PixelfedImporter.KeyPair(null, published));
    }

    [Fact]
    public async Task Compat_ServesAnImportedPost_AtItsPixelfedAddress()
    {
        var kit = new Kit();
        await kit.RunAsync(Sample());
        var post = await kit.Db.ImagePosts.SingleAsync(x => x.LegacyUri == $"{Base}/p/andy/1000");

        var json = Json(await Compat(kit.Db).Status("andy", "1000", CancellationToken.None));
        Assert.Equal($"{Base}/p/andy/1000", json.GetProperty("id").GetString());
        Assert.Equal($"{Base}/photo/{post.Id}", json.GetProperty("url").GetString());
        Assert.Equal(3, json.GetProperty("likesCount").GetInt32());
        Assert.Equal(1, json.GetProperty("sharesCount").GetInt32());
        Assert.Equal(2, json.GetProperty("repliesCount").GetInt32());

        var browser = Compat(kit.Db);
        browser.Request.Headers.Accept = "text/html";
        Assert.Equal($"/photo/{post.Id}", Assert.IsType<RedirectResult>(await browser.Status("andy", "1000", CancellationToken.None)).Url);

        Assert.IsType<NotFoundResult>(await Compat(kit.Db).Status("andy", "1002", CancellationToken.None));
        Assert.IsType<NotFoundResult>(await Compat(kit.Db).Status("andy", "999", CancellationToken.None));
        Assert.IsType<NotFoundResult>(await Compat(kit.Db, enabled: false).Status("andy", "1000", CancellationToken.None));
    }

    [Fact]
    public async Task Compat_ServesAnImportedComment()
    {
        var kit = new Kit();
        await kit.RunAsync(Sample());

        var json = Json(await Compat(kit.Db).Status("andy", "2001", CancellationToken.None));

        Assert.Equal($"{Base}/p/andy/2001", json.GetProperty("id").GetString());
        Assert.Equal($"{Base}/p/andy/1000", json.GetProperty("inReplyTo").GetString());
        Assert.Equal($"{Base}/users/andy", json.GetProperty("attributedTo").GetString());
    }

    [Theory]
    [InlineData("/i/web/post/1000", true)]
    [InlineData("/i/web/profile/100", true)]
    [InlineData("/storage/m/_v2/100/two.jpg", true)]
    [InlineData("/i/web/post/424242", false)]
    public async Task Compat_RedirectsPixelfedPagesAndImages(string path, bool known)
    {
        var kit = new Kit();
        await kit.RunAsync(Sample());

        var controller = Compat(kit.Db);
        controller.Request.Path = path;
        var result = await controller.Moved(CancellationToken.None);

        if (known)
        {
            var location = (await kit.Db.LegacyRedirects.FindAsync(path))!.Location;
            Assert.Equal(location, Assert.IsType<RedirectResult>(result).Url);
        }
        else
        {
            Assert.IsType<NotFoundResult>(result);
        }

        var off = Compat(kit.Db, enabled: false);
        off.Request.Path = path;
        Assert.IsType<NotFoundResult>(await off.Moved(CancellationToken.None));
    }

    [Fact]
    public async Task Compat_SendsBrowsersOnOtherPixelfedPages_ToTheHomePage()
    {
        await using var db = NewDb();
        var browser = Compat(db);
        browser.Request.Path = "/i/web/discover";
        browser.Request.Headers.Accept = "text/html";
        var image = Compat(db);
        image.Request.Path = "/storage/m/missing.jpg";
        image.Request.Headers.Accept = "text/html";

        Assert.Equal("/", Assert.IsType<RedirectResult>(await browser.Moved(CancellationToken.None)).Url);
        Assert.IsType<NotFoundResult>(await image.Moved(CancellationToken.None));
    }

    [Fact]
    public async Task PixelfedsServerActorInbox_AcceptsAndIgnores_OnlyWithCompatibility()
    {
        await using var db = NewDb();

        Assert.IsType<AcceptedResult>(Compat(db).InstanceActorInbox());
        Assert.IsType<NotFoundResult>(Compat(db, enabled: false).InstanceActorInbox());
    }

    [Theory]
    [InlineData("/f/inbox", false, false)]
    [InlineData("/f/inbox", true, true)]
    [InlineData("/users/inbox", false, true)]
    public async Task SharedInbox_AnswersAtPixelfedsAddress_OnlyWithCompatibility(string path, bool enabled, bool accepted)
    {
        await using var db = NewDb();
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = Base, PixelfedCompatibility = enabled });
        var controller = new FederationController(
            new ActivityPubService(options), new PostgresActivityRepository(db), new PostgresUserRepository(db), new PostgresFollowRequestRepository(db),
            new NoInbox(), new PostgresImageRepository(db), TestLikes.For(db), new PostgresAnnounceActivityRepository(db), new NoFollows(),
            TestInbox.Trust(db), options)
        {
            ControllerContext = Context()
        };
        controller.HttpContext.Request.Path = path;
        controller.HttpContext.SignedBy(InteractionKit.Carol);
        controller.HttpContext.Request.Body = new MemoryStream("{\"type\":\"Like\",\"actor\":\"https://remote.example/users/carol\"}"u8.ToArray());

        var result = await controller.SharedInbox(CancellationToken.None);

        if (accepted)
        {
            Assert.IsType<AcceptedResult>(result);
        }
        else
        {
            Assert.IsType<NotFoundResult>(result);
        }
    }

    [Fact]
    public async Task Likes_OfAnImportedPost_MatchItsPixelfedId_EvenUndoneByContent()
    {
        var kit = new Kit();
        await kit.RunAsync(Sample());
        AddCarol(kit.Db);
        var post = await kit.Db.ImagePosts.SingleAsync(x => x.LegacyUri == $"{Base}/p/andy/1001");
        var likes = TestLikes.For(kit.Db);
        const string actor = InteractionKit.Carol;

        await likes.HandleAsync(Request(), Activity("Like", actor, JsonValue.Create($"{Base}/p/andy/1001"), id: $"{actor}#likes/1"), CancellationToken.None);
        Assert.True(await kit.Db.LikeActivities.AnyAsync(x => x.PostId == post.Id && x.RemoteActorId == actor));

        var undone = new JsonObject { ["type"] = "Like", ["actor"] = actor, ["object"] = $"{Base}/p/andy/1001" };
        await likes.HandleAsync(Request(), Activity("Undo", actor, undone), CancellationToken.None);
        Assert.False(await kit.Db.LikeActivities.AnyAsync(x => x.PostId == post.Id && x.RemoteActorId == actor));

        // An imported like, whose own id Pixelfed didn't keep, is undone by what it liked.
        var imported = await kit.Db.LikeActivities.SingleAsync(x => x.RemoteActorId == CarolUri);
        var original = new JsonObject { ["id"] = $"{CarolUri}#likes/5000", ["type"] = "Like", ["actor"] = CarolUri, ["object"] = $"{Base}/p/andy/1000" };
        await likes.HandleAsync(Request(), Activity("Undo", CarolUri, original), CancellationToken.None);
        Assert.False(await kit.Db.LikeActivities.AnyAsync(x => x.Id == imported.Id));
    }

    [Fact]
    public async Task Replies_ToAnImportedPost_MatchItsPixelfedId()
    {
        var kit = new Kit();
        await kit.RunAsync(Sample());
        AddCarol(kit.Db);
        var post = await kit.Db.ImagePosts.SingleAsync(x => x.LegacyUri == $"{Base}/p/andy/1001");
        var note = new JsonObject
        {
            ["id"] = "https://remote.example/notes/9",
            ["type"] = "Note",
            ["attributedTo"] = InteractionKit.Carol,
            ["inReplyTo"] = $"{Base}/p/andy/1001",
            ["content"] = "<p>Nice</p>",
            ["to"] = new JsonArray(ActivityPubJson.PublicAudience)
        };

        await CommentsFor(kit.Db).HandleAsync(Request(), Activity("Create", InteractionKit.Carol, note, to: [ActivityPubJson.PublicAudience]), CancellationToken.None);

        Assert.True(await kit.Db.Comments.AnyAsync(x => x.PostId == post.Id && x.Uri == "https://remote.example/notes/9"));
    }

    [Fact]
    public async Task Boosts_OfAnImportedPost_MatchItsPixelfedId()
    {
        var kit = new Kit();
        await kit.RunAsync(Sample());
        var post = await kit.Db.ImagePosts.SingleAsync(x => x.LegacyUri == $"{Base}/p/andy/1001");
        var announce = Activity("Announce", InteractionKit.Carol, JsonValue.Create($"{Base}/p/andy/1001"), id: "https://remote.example/announces/1");

        await BoostsFor(kit.Db).HandleAsync(Request(), announce, CancellationToken.None);

        Assert.True(await kit.Db.AnnounceActivities.AnyAsync(x => x.PostId == post.Id && x.RemoteActorId == InteractionKit.Carol));
    }

    [Fact]
    public void ActivityPub_NamesAnImportedPost_ByItsPixelfedId()
    {
        var owner = new LocalUser { Username = "andy" };
        var post = new ImagePost { Owner = owner, OwnerId = owner.Id, LegacyUri = $"{Base}/p/andy/1000", Media = [new PostMedia { ObjectKey = "k", ContentType = "image/jpeg" }] };
        var activityPub = new ActivityPubService(InteractionKit.Options());

        var create = JsonSerializer.SerializeToElement(activityPub.BuildCreateActivity(Request(), post));
        var delete = JsonSerializer.SerializeToElement(activityPub.BuildDeleteActivity(Request(), post, PostVisibility.Public));

        Assert.Equal($"{Base}/p/andy/1000", create.GetProperty("object").GetProperty("id").GetString());
        Assert.Equal($"{Base}/p/andy/1000#create", create.GetProperty("id").GetString());
        Assert.Equal($"{Base}/p/andy/1000", delete.GetProperty("object").GetProperty("id").GetString());
        Assert.Equal($"{Base}/posts/{post.Id}/likes", JsonSerializer.SerializeToElement(activityPub.BuildImageObject(Request(), post, 0, 0, 0)).GetProperty("likes").GetString());
    }

    [Fact]
    public async Task Source_ReadsAPixelfedDatabase()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await Execute(connection, """
            CREATE TABLE users (id INTEGER, profile_id INTEGER, username TEXT, email TEXT, password TEXT, is_admin INTEGER, status TEXT, "2fa_enabled" INTEGER, created_at TEXT, deleted_at TEXT);
            CREATE TABLE profiles (id INTEGER, user_id INTEGER, domain TEXT, username TEXT, name TEXT, bio TEXT, is_private INTEGER, private_key TEXT, public_key TEXT, remote_url TEXT, inbox_url TEXT, sharedInbox TEXT, outbox_url TEXT, followers_url TEXT, key_id TEXT, avatar_url TEXT, status TEXT, created_at TEXT, updated_at TEXT, last_fetched_at TEXT, deleted_at TEXT);
            CREATE TABLE statuses (id INTEGER, profile_id INTEGER, uri TEXT, url TEXT, object_url TEXT, caption TEXT, rendered TEXT, type TEXT, scope TEXT, visibility TEXT, in_reply_to_id INTEGER, reblog_of_id INTEGER, is_nsfw INTEGER, cw_summary TEXT, created_at TEXT, edited_at TEXT, deleted_at TEXT);
            CREATE TABLE media (id INTEGER, status_id INTEGER, "order" INTEGER, mime TEXT, media_path TEXT, thumbnail_path TEXT, cdn_url TEXT, thumbnail_url TEXT, caption TEXT, width INTEGER, height INTEGER, blurhash TEXT, deleted_at TEXT);
            CREATE TABLE likes (id INTEGER, profile_id INTEGER, status_id INTEGER, is_comment INTEGER, created_at TEXT, deleted_at TEXT);
            CREATE TABLE followers (id INTEGER, profile_id INTEGER, following_id INTEGER, created_at TEXT);
            CREATE TABLE avatars (profile_id INTEGER, media_path TEXT, cdn_url TEXT, remote_url TEXT, is_remote INTEGER, deleted_at TEXT);
            CREATE TABLE hashtags (id INTEGER, name TEXT);
            CREATE TABLE status_hashtags (status_id INTEGER, hashtag_id INTEGER);
            CREATE TABLE instances (domain TEXT, banned INTEGER);
            INSERT INTO users VALUES (1, 100, 'andy', 'andy@example.com', '$2y$10$abc', 1, NULL, 0, '2025-03-09 13:00:00', NULL);
            INSERT INTO users VALUES (2, 102, 'gone', NULL, NULL, 0, 'deleted', 0, NULL, NULL);
            INSERT INTO profiles VALUES (100, 1, NULL, 'andy', 'Andy', 'Hi', 0, 'priv', 'pub', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, '2025-03-09 13:00:00', NULL, NULL, NULL);
            INSERT INTO profiles VALUES (200, NULL, 'pixelfed.social', '@carol@pixelfed.social', 'Carol', NULL, 0, NULL, 'pk', 'https://pixelfed.social/users/carol', 'https://pixelfed.social/users/carol/inbox', 'https://pixelfed.social/f/inbox', NULL, NULL, 'https://pixelfed.social/users/carol#main-key', NULL, NULL, NULL, NULL, '2026-01-01 00:00:00', NULL);
            INSERT INTO profiles VALUES (300, NULL, 'elsewhere.example', '@zed@elsewhere.example', 'Zed', NULL, 0, NULL, NULL, 'https://elsewhere.example/users/zed', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL);
            INSERT INTO statuses VALUES (1000, 100, NULL, NULL, NULL, 'Hills', NULL, 'photo:album', 'public', 'public', NULL, NULL, 1, NULL, '2025-04-01 18:00:00', NULL, NULL);
            INSERT INTO statuses VALUES (1001, 100, NULL, NULL, NULL, 'Gone', NULL, 'photo', 'public', 'public', NULL, NULL, 0, NULL, NULL, NULL, '2025-05-01 00:00:00');
            INSERT INTO statuses VALUES (2000, 200, 'https://pixelfed.social/p/carol/2000', NULL, NULL, 'Nice', '<p>Nice</p>', 'reply', 'public', 'public', 1000, NULL, 0, NULL, NULL, NULL, NULL);
            INSERT INTO statuses VALUES (5000, 300, 'https://elsewhere.example/s/5000', NULL, NULL, 'Unrelated', NULL, 'text', 'public', 'public', NULL, NULL, 0, NULL, NULL, NULL, NULL);
            INSERT INTO media VALUES (1, 1000, 1, 'image/jpg', 'public/m/b.jpg', NULL, NULL, NULL, NULL, 10, 20, NULL, NULL);
            INSERT INTO media VALUES (2, 1000, 0, 'image/jpg', 'public/m/a.jpg', NULL, 'https://cdn.example/a.jpg', NULL, 'Alt', NULL, NULL, 'hash', NULL);
            INSERT INTO likes VALUES (1, 200, 1000, 0, '2025-04-02 00:00:00', NULL);
            INSERT INTO followers VALUES (1, 200, 100, '2025-03-10 00:00:00');
            INSERT INTO avatars VALUES (100, 'public/avatars/100/a.jpg', NULL, NULL, 0, NULL);
            INSERT INTO hashtags VALUES (7, 'Hills');
            INSERT INTO status_hashtags VALUES (1000, 7);
            INSERT INTO instances VALUES ('bad.example', 1);
            INSERT INTO instances VALUES ('fine.example', 0);
            """);

        var data = await PixelfedSource.ReadAsync(connection, null);

        var user = Assert.Single(data.Users);
        Assert.Equal(("andy", "$2y$10$abc", true, (long?)100), (user.Username, user.PasswordHash, user.IsAdmin, user.ProfileId));
        Assert.Equal(new DateTimeOffset(2025, 3, 9, 13, 0, 0, TimeSpan.Zero), user.CreatedAt);
        Assert.Equal([100L, 200L], data.Profiles.Select(x => x.Id).Order());
        var carol = data.Profiles.Single(x => x.Id == 200);
        Assert.Equal(("https://pixelfed.social/f/inbox", "https://pixelfed.social/users/carol#main-key", false), (carol.SharedInbox, carol.KeyId, carol.IsLocal));
        Assert.Equal([1000L, 2000L], data.Statuses.Select(x => x.Id).Order());
        Assert.True(data.Statuses.Single(x => x.Id == 1000).IsNsfw);
        Assert.Equal(1000L, data.Statuses.Single(x => x.Id == 2000).InReplyToId);
        Assert.Equal([0, 1], data.Media.OrderBy(x => x.Order).Select(x => x.Order));
        Assert.Equal("https://cdn.example/a.jpg", data.Media.Single(x => x.Order == 0).CdnUrl);
        Assert.Equal((10, 20), (data.Media.Single(x => x.Order == 1).Width, data.Media.Single(x => x.Order == 1).Height));
        Assert.Single(data.Likes);
        Assert.Single(data.Followers);
        Assert.Empty(data.FollowRequests);
        Assert.Equal("Hills", Assert.Single(data.Hashtags).Name);
        Assert.Equal("public/avatars/100/a.jpg", Assert.Single(data.Avatars).MediaPath);
        Assert.Contains(data.Instances, x => x is { Domain: "bad.example", Banned: true });
        Assert.Contains(data.Instances, x => x is { Domain: "fine.example", Banned: false });
    }

    [Fact]
    public async Task Source_ReadsOnlyTheNamedAccounts()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await Execute(connection, """
            CREATE TABLE users (id INTEGER, profile_id INTEGER, username TEXT, deleted_at TEXT);
            CREATE TABLE profiles (id INTEGER, domain TEXT, username TEXT, deleted_at TEXT);
            CREATE TABLE statuses (id INTEGER, profile_id INTEGER, in_reply_to_id INTEGER, reblog_of_id INTEGER, deleted_at TEXT);
            CREATE TABLE media (id INTEGER, status_id INTEGER);
            CREATE TABLE likes (id INTEGER, profile_id INTEGER, status_id INTEGER);
            CREATE TABLE followers (id INTEGER, profile_id INTEGER, following_id INTEGER);
            CREATE TABLE avatars (profile_id INTEGER);
            CREATE TABLE hashtags (id INTEGER, name TEXT);
            CREATE TABLE status_hashtags (status_id INTEGER, hashtag_id INTEGER);
            CREATE TABLE instances (domain TEXT);
            INSERT INTO users VALUES (1, 100, 'andy', NULL), (2, 101, 'bea', NULL);
            INSERT INTO profiles VALUES (100, NULL, 'andy', NULL), (101, NULL, 'bea', NULL);
            INSERT INTO statuses VALUES (1, 100, NULL, NULL, NULL), (2, 101, NULL, NULL, NULL);
            """);

        var data = await PixelfedSource.ReadAsync(connection, ["BEA"]);

        Assert.Equal("bea", Assert.Single(data.Users).Username);
        Assert.Equal(2L, Assert.Single(data.Statuses).Id);
    }

    [Fact]
    public void Command_ReadsItsOptions()
    {
        Assert.True(PixelfedImportCommand.TryParse(
            ["--app-url", "https://p.example", "--source", "Server=x", "--user", "andy", "--user", "bea", "--dry-run", "--media-dir", "/srv/storage/app", "--source-type", "Postgres"],
            out var parsed, out _));
        Assert.Equal(("https://p.example", "Server=x", "postgres", "/srv/storage/app", true), (parsed.AppUrl, parsed.Source, parsed.SourceType, parsed.MediaDir, parsed.DryRun));
        Assert.Equal(["andy", "bea"], parsed.Users);

        Assert.False(PixelfedImportCommand.TryParse(["--source", "Server=x"], out _, out var missing));
        Assert.Contains("--app-url", missing);
        Assert.False(PixelfedImportCommand.TryParse(["--app-url", "--dry-run"], out _, out var noValue));
        Assert.Contains("needs a value", noValue);
        Assert.False(PixelfedImportCommand.TryParse(["--app-url", "https://p.example", "--source", "x", "--source-type", "sqlite"], out _, out var badType));
        Assert.Contains("mysql or postgres", badType);
    }

    [Fact]
    public void Files_TryTheStoredUrl_ThenTheMediaUrl_ThenPixelfedsStorage()
    {
        using var http = new HttpClient();
        var files = new PixelfedFiles(http, "https://p.example", null, "https://bucket.example/", 1000, NullLogger.Instance);

        var urls = files.Urls(new PixelfedFile("public/m/_v2/1/a.jpg", "https://cdn.example/public/m/_v2/1/a.jpg")).ToList();

        Assert.Equal(
            ["https://cdn.example/public/m/_v2/1/a.jpg", "https://bucket.example/public/m/_v2/1/a.jpg", "https://p.example/storage/m/_v2/1/a.jpg"],
            urls);
    }

    [Fact]
    public async Task Files_ReadFromTheMediaFolder_AndStayInsideIt()
    {
        var root = Directory.CreateTempSubdirectory("pixelfed-files-");
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "public", "m"));
            await File.WriteAllBytesAsync(Path.Combine(root.FullName, "public", "m", "a.jpg"), Jpeg);
            using var http = new HttpClient(new RefusingHandler());
            var files = new PixelfedFiles(http, "https://p.example", root.FullName, null, 1000, NullLogger.Instance);

            Assert.Equal(Jpeg, await files.ReadAsync(new PixelfedFile("public/m/a.jpg", null)));
            Assert.Null(await files.ReadAsync(new PixelfedFile("../../etc/passwd", null)));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CopyUpdate_QueuesEachPostsUpdate_OncePerInbox_SpreadOut()
    {
        var kit = new Kit();
        await kit.RunAsync(Sample());
        var andy = await kit.Db.LocalUsers.SingleAsync(x => x.Username == "andy");
        // A second follower on carol's server shares her inbox.
        kit.Db.FollowRequests.Add(new FollowRequest { LocalUserId = andy.Id, RemoteActorId = "https://pixelfed.social/users/zed", RemoteInbox = $"{CarolUri}/inbox", ActivityId = "z", Approved = true });
        await kit.Db.SaveChangesAsync();
        var before = DateTimeOffset.UtcNow;

        var report = await CopyUpdater(kit.Db).RunAsync(new PixelfedCopyUpdateOptions { Interval = TimeSpan.FromSeconds(10) });

        Assert.Equal((3, 4, TimeSpan.FromSeconds(20)), (report.Posts, report.Deliveries, report.Spread));
        var updates = await kit.Db.FederatedActivities.Where(x => x.Type == "Update").ToListAsync();
        Assert.Equal(4, updates.Count);
        Assert.Equal([$"{CarolUri}/inbox", "https://relay.example/inbox"], updates.Where(x => x.PayloadJson.Contains("/p/andy/1000")).Select(x => x.DestinationInbox).Order());
        Assert.Equal([$"{CarolUri}/inbox"], updates.Where(x => x.PayloadJson.Contains("/p/andy/1002")).Select(x => x.DestinationInbox));

        var first = updates.First(x => x.PayloadJson.Contains("/p/andy/1000"));
        var third = updates.Single(x => x.PayloadJson.Contains("/p/andy/1002"));
        Assert.InRange(first.NextRetryUtc!.Value, before, DateTimeOffset.UtcNow);
        Assert.Equal(TimeSpan.FromSeconds(20), third.NextRetryUtc!.Value - first.NextRetryUtc.Value);

        using var update = JsonDocument.Parse(first.PayloadJson);
        var note = update.RootElement.GetProperty("object");
        var post = await kit.Db.ImagePosts.Include(x => x.Media).SingleAsync(x => x.LegacyUri == $"{Base}/p/andy/1000");
        Assert.Equal($"{Base}/p/andy/1000", note.GetProperty("id").GetString());
        Assert.Equal(post.UpdatedUtc, note.GetProperty("updated").GetDateTimeOffset());
        Assert.Equal(
            post.Ordered.Select(m => $"{Base}{Watermarks.Versioned(MediaUrls.PostMedia(post.Id, m.Id), new Watermark("© All rights reserved"))}"),
            note.GetProperty("attachment").EnumerateArray().Select(a => a.GetProperty("url").GetString()));
    }

    [Fact]
    public async Task CopyUpdate_DryRun_QueuesNothing_AndUserLimitsIt()
    {
        var kit = new Kit();
        await kit.RunAsync(Sample());

        var dry = await CopyUpdater(kit.Db).RunAsync(new PixelfedCopyUpdateOptions { DryRun = true });
        var bea = await CopyUpdater(kit.Db).RunAsync(new PixelfedCopyUpdateOptions { Users = ["BEA"] });

        Assert.Equal((3, 4), (dry.Posts, dry.Deliveries));
        Assert.Equal((0, 0), (bea.Posts, bea.Deliveries));
        Assert.False(await kit.Db.FederatedActivities.AnyAsync(x => x.Type == "Update"));
        Assert.All(await kit.Db.ImagePosts.ToListAsync(), x => Assert.Null(x.UpdatedUtc));
    }

    [Theory]
    [InlineData(200, "image/webp", true)]
    [InlineData(404, "text/html", false)]
    [InlineData(200, "text/html", false)]
    public async Task CopyUpdate_ChecksTheDomainServesStudiofedFirst(int status, string type, bool ready)
    {
        var kit = new Kit();
        await kit.RunAsync(Sample());
        using var http = new HttpClient(new FixedResponse(status, type));

        var problem = await PixelfedCopyUpdateCommand.CheckServingAsync(kit.Db, http, Base, CancellationToken.None);

        if (ready)
        {
            Assert.Null(problem);
        }
        else
        {
            Assert.Contains("Point the domain at Studiofed first", problem);
        }
    }

    [Fact]
    public void CopyUpdateCommand_ReadsItsOptions()
    {
        Assert.True(PixelfedCopyUpdateCommand.TryParse(["--user", "andy", "--interval", "0.5", "--dry-run", "--skip-check"], out var parsed, out _));
        Assert.Equal((TimeSpan.FromMilliseconds(500), true, true), (parsed.Interval, parsed.DryRun, parsed.SkipCheck));
        Assert.Equal(["andy"], parsed.Users);
        Assert.False(PixelfedCopyUpdateCommand.TryParse(["--interval", "soon"], out _, out var problem));
        Assert.Contains("seconds", problem);
    }

    private static PixelfedCopyUpdater CopyUpdater(AppDbContext db)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = Base });
        return new PixelfedCopyUpdater(db, new ActivityPubService(options), new OneRelay(), options);
    }

    private static PixelfedCompatController Compat(AppDbContext db, bool enabled = true)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = Base, PixelfedCompatibility = enabled });
        return new PixelfedCompatController(db, new ActivityPubService(options), TestLikes.For(db), new PostgresAnnounceActivityRepository(db),
            CommentsFor(db), new PublicUrls(options), options)
        {
            ControllerContext = Context()
        };
    }

    private static AppDbContext NewDb()
        => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task Execute(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static (string Public, string Private) NewKeys()
    {
        using var rsa = RSA.Create(2048);
        return (rsa.ExportSubjectPublicKeyInfoPem(), rsa.ExportPkcs8PrivateKeyPem());
    }

    private static string PublicHalf(string privateKeyPem)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        return rsa.ExportSubjectPublicKeyInfoPem();
    }

    private static bool SameKey(string a, string b)
    {
        using var x = RSA.Create();
        using var y = RSA.Create();
        x.ImportFromPem(a);
        y.ImportFromPem(b);
        return x.ExportParameters(false).Modulus!.AsSpan().SequenceEqual(y.ExportParameters(false).Modulus);
    }

    private static DateTimeOffset At(int year, int month, int day, int hour = 0) => new(year, month, day, hour, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// andy (an admin, with keys, an avatar and posts) and bea (private, two-factor) here; carol (pixelfed.social)
    /// and dave (mastodon.example) who like, reply, boost and follow; erin waiting to follow bea; and someone on a
    /// server Pixelfed blocked.
    /// </summary>
    private static PixelfedData Sample()
    {
        var hash = BCrypt.Net.BCrypt.HashPassword("pixelfed-password").Replace("$2a$", "$2y$");
        return new PixelfedData
        {
            Users =
            [
                new PfUser(1, Andy, "andy", "Andy@Example.com", hash, true, null, false, At(2025, 3, 9, 13), null),
                new PfUser(2, Bea, "bea", "bea@example.com", hash, false, null, true, At(2025, 3, 10), null)
            ],
            Profiles =
            [
                Local(Andy, "andy", "Andy N", "Takes photos &amp; walks.", isPrivate: false, AndyKeys),
                Local(Bea, "bea", null, null, isPrivate: true, NewKeys()),
                Remote(Carol, "carol", "pixelfed.social", CarolUri, "https://pixelfed.social/f/inbox", "<p>Carol likes cameras</p>"),
                Remote(Dave, "dave", "mastodon.example", DaveUri, "https://mastodon.example/inbox", null),
                Remote(Erin, "erin", "pixelfed.social", "https://pixelfed.social/users/erin", "https://pixelfed.social/f/inbox", null),
                Remote(Blocked, "mallory", "bad.example", "https://bad.example/users/mallory", null, null)
            ],
            Statuses =
            [
                Status(1000, Andy, "Sunset over the hills #sunset", "public", At(2025, 4, 1, 18)),
                Status(1001, Andy, "Unlisted", "unlisted", At(2025, 4, 2)) with { IsNsfw = true, CwSummary = " Bright flashes " },
                Status(1002, Andy, "Followers only", "private", At(2025, 4, 3)) with { CwSummary = "Left over" },
                Status(1003, Andy, "A direct message", "direct", At(2025, 4, 4)),
                Status(1004, Andy, "Just words", "public", At(2025, 4, 5)),
                Status(2000, Carol, "Lovely light!", "public", At(2025, 4, 1, 19)) with
                {
                    InReplyToId = 1000, Uri = "https://pixelfed.social/p/carol/2000", Rendered = "<p>Lovely light!</p>"
                },
                Status(2001, Andy, "Thanks", "public", At(2025, 4, 1, 20)) with { InReplyToId = 1000, IsNsfw = true, CwSummary = "Gushing" },
                Status(2002, Dave, "Agreed", "public", At(2025, 4, 1, 21)) with { InReplyToId = 2000, Uri = "https://mastodon.example/users/dave/statuses/2002" },
                Status(3000, Dave, null, "public", At(2025, 4, 2)) with { ReblogOfId = 1000, Uri = "https://mastodon.example/users/dave/statuses/3000/activity" }
            ],
            Media =
            [
                new PfMedia(11, 1000, 1, "image/jpg", "public/m/_v2/100/two.jpg", "public/m/_v2/100/two_thumb.jpg", null, null, null, 1080, 720, null, null),
                new PfMedia(10, 1000, 0, "image/jpg", "public/m/_v2/100/one.jpg", null, "https://cdn.example/m/one.jpg", null, " The first one ", 1080, 720, "LKO2?U%2Tw=w", null),
                new PfMedia(12, 1001, 0, "image/png", "public/m/_v2/100/three.png", null, null, null, null, null, null, null, null, License: 16),
                new PfMedia(13, 1001, 1, "video/mp4", "public/m/_v2/100/clip.mp4", null, null, null, null, null, null, null, null),
                new PfMedia(14, 1002, 0, "image/jpeg", "public/m/_v2/100/four.jpg", null, null, null, null, null, null, null, null),
                new PfMedia(15, 1003, 0, "image/jpeg", "public/m/_v2/100/five.jpg", null, null, null, null, null, null, null, null),
                new PfMedia(16, 1000, 2, "image/jpeg", "public/m/_v2/100/deleted.jpg", null, null, null, null, null, null, null, At(2025, 4, 1))
            ],
            Likes =
            [
                new PfLike(1, Carol, 1000, false, At(2025, 4, 2), null),
                new PfLike(2, Dave, 1000, false, At(2025, 4, 2), null),
                new PfLike(3, Andy, 1000, false, At(2025, 4, 2), null),
                new PfLike(4, Andy, 9999, false, At(2025, 4, 2), null),
                new PfLike(5, Carol, 2001, true, At(2025, 4, 2), null),
                new PfLike(6, Blocked, 1000, false, At(2025, 4, 2), null),
                new PfLike(7, Dave, 1001, false, At(2025, 4, 2), At(2025, 4, 3))
            ],
            Followers =
            [
                new PfFollower(1, Carol, Andy, At(2025, 3, 11)),
                new PfFollower(2, Andy, Dave, At(2025, 3, 12)),
                new PfFollower(3, Bea, Andy, At(2025, 3, 13))
            ],
            FollowRequests = [new PfFollowRequest(9, Erin, Bea, "{\"id\":\"https://pixelfed.social/users/erin#follows/77\",\"type\":\"Follow\"}", false, At(2025, 3, 14))],
            Avatars = [new PfAvatar(Andy, "public/avatars/100/avatar.jpg", null, null, false, null), new PfAvatar(Bea, "public/avatars/default.jpg", null, null, false, null)],
            Hashtags = [new PfHashtag(1000, "Sunset")],
            Instances = [new PfInstance("bad.example", true), new PfInstance("fine.example", false)],
            UserFilters = [new PfUserFilter(Andy, Dave, "mute")],
            UserSettings = [new PfUserSetting(1, AlwaysShowCw: true, ComposeSettings: """{"default_license":14,"media_descriptions":true}"""), new PfUserSetting(2, false, "not json")]
        };

        static PfProfile Local(long id, string username, string? name, string? bio, bool isPrivate, (string Public, string Private) keys)
            => new(id, id - 99, null, username, name, bio, isPrivate, keys.Private, keys.Public, null, null, null, null, null, null, null, null, At(2025, 3, 9), null, null, null);

        static PfProfile Remote(long id, string name, string domain, string uri, string? sharedInbox, string? bio)
            => new(id, null, domain, $"@{name}@{domain}", char.ToUpperInvariant(name[0]) + name[1..], bio, false, null, "pk", uri, $"{uri}/inbox", sharedInbox, $"{uri}/outbox", $"{uri}/followers", $"{uri}#main-key", null, null, At(2025, 1, 1), At(2025, 1, 1), At(2026, 1, 1), null);

        static PfStatus Status(long id, long profile, string? caption, string visibility, DateTimeOffset created)
            => new(id, profile, null, null, null, caption, null, "photo", visibility, visibility, null, null, false, null, created, null, null);
    }

    private sealed class Kit
    {
        public Kit(string? baseUrl = Base)
        {
            BaseUrl = baseUrl;
            foreach (var key in new[] { "https://cdn.example/m/one.jpg", "public/m/_v2/100/two.jpg", "public/m/_v2/100/four.jpg", "public/m/_v2/100/five.jpg", "public/avatars/100/avatar.jpg" })
            {
                Files.Bytes[key] = [.. Jpeg, (byte)key.Length];
            }

            Files.Bytes["public/m/_v2/100/three.png"] = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 9];
        }

        public string? BaseUrl { get; }
        public AppDbContext Db { get; } = NewDb();
        public SavingStorage Storage { get; } = new();
        public FakeFiles Files { get; } = new();
        public bool Damaged { get; init; }

        public Task<PixelfedImportReport> RunAsync(
            PixelfedData data, string appUrl = Base, bool dryRun = false, bool allowDomainChange = false, bool postsOnly = false, Dictionary<string, string>? targets = null)
        {
            var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = BaseUrl });
            var processor = new FakeImageProcessor { Dimensions = (1200, 800), Damaged = Damaged };
            var importer = new PixelfedImporter(
                Db,
                Storage,
                processor,
                new FixedMetadataReader(PhotoExif.Empty),
                new MediaRenditionService(Storage, processor, NullLogger<MediaRenditionService>.Instance),
                new ActivityPubService(options),
                new PublicUrls(options),
                NullLogger<PixelfedImporter>.Instance);
            return importer.RunAsync(data, Files, new PixelfedImportOptions
            {
                AppUrl = appUrl,
                DryRun = dryRun,
                AllowDomainChange = allowDomainChange,
                PostsOnly = postsOnly,
                Targets = targets ?? []
            });
        }

        public async Task<(int Users, int Posts, int Likes, int Comments, int Follows)> CountsAsync()
            => (await Db.LocalUsers.CountAsync(), await Db.ImagePosts.CountAsync(), await Db.LikeActivities.CountAsync(), await Db.Comments.CountAsync(),
                await Db.FollowRequests.CountAsync() + await Db.RemoteFollows.CountAsync());
    }

    private sealed class FakeFiles : IPixelfedFiles
    {
        public Dictionary<string, byte[]> Bytes { get; } = [];
        public List<PixelfedFile> Requested { get; } = [];

        public Task<byte[]?> ReadAsync(PixelfedFile file, CancellationToken cancellationToken = default)
        {
            Requested.Add(file);
            return Task.FromResult(
                (file.Url is not null && Bytes.TryGetValue(file.Url, out var byUrl) ? byUrl : null)
                ?? (file.Path is not null && Bytes.TryGetValue(file.Path, out var byPath) ? byPath : null));
        }
    }

    private sealed class SavingStorage : IMediaStorage
    {
        public Dictionary<string, (byte[] Content, string ContentType)> Objects { get; } = [];

        public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([.. Objects.Keys.Where(x => x.StartsWith(prefix, StringComparison.Ordinal))]);

        public async Task<string> SaveAsync(IFormFile file, CancellationToken cancellationToken = default)
        {
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, cancellationToken);
            var key = $"2026/12/10/{Guid.NewGuid():N}{Path.GetExtension(file.FileName)}";
            Objects[key] = (buffer.ToArray(), file.ContentType);
            return key;
        }

        public Task SaveObjectAsync(string objectKey, byte[] content, string contentType, CancellationToken cancellationToken = default)
        {
            Objects[objectKey] = (content, contentType);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default)
        {
            Objects.Remove(objectKey);
            return Task.CompletedTask;
        }

        public Task<MediaObject?> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default)
            => Task.FromResult(Objects.TryGetValue(objectKey, out var stored)
                ? new MediaObject(new MemoryStream(stored.Content), stored.ContentType, stored.Content.Length, null, null)
                : null);
    }

    private sealed class FixedResponse(int status, string type) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = new ByteArrayContent([]) };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
            return Task.FromResult(response);
        }
    }

    private sealed class OneRelay : IRelayService
    {
        public Task<IReadOnlyList<string>> ListRelayInboxesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(["https://relay.example/inbox"]);

        public object BuildRelayActor(HttpRequest request, string? publicKeyPem) => throw new NotSupportedException();
        public Task ProcessRelayInboxAsync(HttpRequest request, string payloadJson, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<RelaySubscription>> ListSubscriptionsAsync(int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RefusingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("No network in tests.");
    }
}
