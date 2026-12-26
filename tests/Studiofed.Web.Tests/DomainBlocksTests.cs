using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

public sealed class DomainBlocksTests
{
    [Theory]
    [InlineData("example.com", "example.com")]
    [InlineData("  Example.COM. ", "example.com")]
    [InlineData("https://Mastodon.Example/users/bob", "mastodon.example")]
    [InlineData("bücher.example", "xn--bcher-kva.example")]
    [InlineData("", null)]
    [InlineData("not a domain", null)]
    [InlineData("https://", null)]
    public void NormalizeDomain_GivesTheLowerCaseAsciiHost(string input, string? expected)
        => Assert.Equal(expected, DomainBlocks.NormalizeDomain(input));

    [Fact]
    public void Variants_AreTheHostAndEachDomainAboveIt()
        => Assert.Equal(["a.b.example.com", "b.example.com", "example.com", "com"], DomainBlocks.Variants("a.b.example.com"));

    [Theory]
    [InlineData("example.com", "exa****.*om")]
    [InlineData("a.b", "a.*")]
    [InlineData("mastodon.social", "mast****.***ial")]
    public void Obfuscate_MasksTheMiddle_AsMastodonDoes(string domain, string expected)
        => Assert.Equal(expected, DomainBlocks.Obfuscate(domain));

    [Fact]
    public async Task RuleFor_IsTheMostSpecificBlock_CoveringSubdomains()
    {
        var db = TestInbox.NewDb();
        db.BlockedDomains.Add(new BlockedDomain { Domain = "example.com", Severity = DomainBlockSeverity.Suspend });
        db.BlockedDomains.Add(new BlockedDomain { Domain = "ok.example.com", Severity = DomainBlockSeverity.Noop, RejectMedia = true });
        await db.SaveChangesAsync();

        Assert.Equal("example.com", (await DomainBlocks.RuleForAsync(db, "https://deep.sub.Example.com/users/x"))?.Domain);
        Assert.Equal("ok.example.com", (await DomainBlocks.RuleForAsync(db, "a.ok.example.com"))?.Domain);
        Assert.Null(await DomainBlocks.RuleForAsync(db, "notexample.com"));
        Assert.Null(await DomainBlocks.RuleForAsync(db, null));
        Assert.True(await DomainBlocks.IsSuspendedAsync(db, "x.example.com"));
        Assert.False(await DomainBlocks.IsSuspendedAsync(db, "x.ok.example.com"));
    }

    [Fact]
    public void ParseCsv_HandlesQuotesLineBreaksBomAndBlankLines()
    {
        var rows = DomainBlocks.ParseCsv("﻿#domain,#public_comment\r\na.example,\"spam, and \"\"worse\"\"\"\r\n\r\nb.example,\"two\nlines\"\n");

        Assert.Equal(3, rows.Count);
        Assert.Equal(["#domain", "#public_comment"], rows[0]);
        Assert.Equal(["a.example", "spam, and \"worse\""], rows[1]);
        Assert.Equal(["b.example", "two\nlines"], rows[2]);
    }

    [Fact]
    public async Task Import_ReadsMastodonsExport()
    {
        var db = TestInbox.NewDb();
        db.BlockedDomains.Add(new BlockedDomain { Domain = "already.example", PurgedUtc = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        const string Csv = """
            #domain,#severity,#reject_media,#reject_reports,#public_comment,#obfuscate
            suspended.example,suspend,false,false,Harassment,false
            Limited.Example,SILENCE,true,true,"Spam, mostly",true
            media.example,noop,true,false,,false
            sub.already.example,suspend,false,false,,false
            bad domain,suspend,false,false,,false
            weird.example,bogus,false,false,,false
            suspended.example,silence,false,false,,false
            """;

        var (result, error) = await TestDomainBlocks.For(db).ImportAsync(Csv, "list.csv", Base);

        Assert.Null(error);
        Assert.Equal(3, result!.Imported);
        Assert.Equal(["sub.already.example", "suspended.example"], result.Existing);
        Assert.Equal(["bad domain", "weird.example"], result.Invalid);

        var suspended = await db.BlockedDomains.SingleAsync(x => x.Domain == "suspended.example");
        Assert.Equal(DomainBlockSeverity.Suspend, suspended.Severity);
        Assert.Equal("Harassment", suspended.PublicComment);
        Assert.StartsWith("Imported from list.csv on ", suspended.Reason);
        Assert.Null(suspended.PurgedUtc);
        Assert.Equal(Base, suspended.BaseUrl);

        var limited = await db.BlockedDomains.SingleAsync(x => x.Domain == "limited.example");
        Assert.Equal(DomainBlockSeverity.Silence, limited.Severity);
        Assert.True(limited.RejectMedia && limited.RejectReports && limited.Obfuscate);
        Assert.Equal("Spam, mostly", limited.PublicComment);
        // Its custom emoji are still to be removed.
        Assert.Null(limited.PurgedUtc);

        var media = await db.BlockedDomains.SingleAsync(x => x.Domain == "media.example");
        Assert.Equal(DomainBlockSeverity.Noop, media.Severity);
        Assert.True(media.RejectMedia);
    }

    [Fact]
    public async Task PreviewingAnImport_SavesNothing_AndPutsServersWithFollowsFirst()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        AddCarol(db);
        AddRemoteFollower(db, alice, Carol);
        db.RemoteFollows.Add(new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = db.RemoteActors.Local.Single().Id, FollowActivityId = "f", State = RemoteFollowState.Accepted });
        db.BlockedDomains.Add(new BlockedDomain { Domain = "already.example" });
        await db.SaveChangesAsync();

        // Carol is on remote.example, which a block of "example" covers.
        var (preview, error) = await TestDomainBlocks.For(db).PreviewImportAsync("""
            #domain,#severity,#reject_media,#reject_reports,#public_comment,#obfuscate
            quiet.test,silence,true,false,Spam,false
            example,,,,,
            sub.already.example,suspend,,,,
            bad domain,suspend,,,,
            """);

        Assert.Null(error);
        Assert.Equal(
            [new DomainBlockPreviewRow("example", "suspend", "", false, false, false, 1, 1), new DomainBlockPreviewRow("quiet.test", "silence", "Spam", true, false, false, 0, 0)],
            preview!.Blocks);
        Assert.Equal(["sub.already.example"], preview.Existing);
        Assert.Equal(["bad domain"], preview.Invalid);
        Assert.Single(db.BlockedDomains);
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task Previewing_ListsASubdomain_EvenWhenTheFileHasItsParentToo()
    {
        var db = TestInbox.NewDb();
        const string csv = "example.com\nspam.example.com\nSPAM.example.com";

        var (preview, _) = await TestDomainBlocks.For(db).PreviewImportAsync(csv);

        Assert.Equal(["example.com", "spam.example.com"], preview!.Blocks.Select(x => x.Domain));
        Assert.Empty(preview.Existing);

        // Without its parent it's blocked itself; with it, the parent's block covers it.
        Assert.Equal(1, (await TestDomainBlocks.For(db).ImportAsync(csv, null, Base, ["spam.example.com"])).Result!.Imported);
        Assert.Equal("spam.example.com", Assert.Single(db.BlockedDomains).Domain);
        var other = TestInbox.NewDb();
        await TestDomainBlocks.For(other).ImportAsync(csv, null, Base, ["example.com", "spam.example.com"]);
        Assert.Equal("example.com", Assert.Single(other.BlockedDomains).Domain);
    }

    [Fact]
    public async Task Import_OfChosenDomains_LeavesTheRestAlone()
    {
        var db = TestInbox.NewDb();

        var (result, _) = await TestDomainBlocks.For(db).ImportAsync("one.example\nTwo.example\nthree.example", null, Base, ["two.example", "never-listed.example"]);

        Assert.Equal(1, result!.Imported);
        Assert.Equal("two.example", Assert.Single(db.BlockedDomains).Domain);
        Assert.Equal(0, (await TestDomainBlocks.For(db).ImportAsync("one.example", null, Base, [])).Result!.Imported);
    }

    [Fact]
    public async Task Import_TakesAPlainListOfDomains_AsSuspensions()
    {
        var db = TestInbox.NewDb();

        var (result, _) = await TestDomainBlocks.For(db).ImportAsync("one.example\ntwo.example\n\nthree.example", null, Base);

        Assert.Equal(3, result!.Imported);
        Assert.All(await db.BlockedDomains.ToListAsync(), x => Assert.Equal(DomainBlockSeverity.Suspend, x.Severity));
        Assert.Contains(await db.BlockedDomains.ToListAsync(), x => x.Domain == "one.example");
    }

    [Fact]
    public async Task Import_RefusesAnEmptyOrOversizedFile()
    {
        var db = TestInbox.NewDb();
        var blocks = TestDomainBlocks.For(db);

        Assert.NotNull((await blocks.ImportAsync("  \n", null, Base)).Error);
        var big = string.Join('\n', Enumerable.Range(0, DomainBlocks.MaxImportRows + 1).Select(i => $"d{i}.example"));
        Assert.NotNull((await blocks.ImportAsync(big, null, Base)).Error);
        Assert.Empty(db.BlockedDomains);
    }

    [Fact]
    public async Task Add_Validates_AndRefusesADuplicate()
    {
        var db = TestInbox.NewDb();
        var blocks = TestDomainBlocks.For(db);

        Assert.NotNull((await blocks.AddAsync(new DomainBlockEdit("not a domain"), Base)).Error);
        Assert.NotNull((await blocks.AddAsync(new DomainBlockEdit("x.example", Reason: new string('x', DomainBlocks.MaxCommentLength + 1)), Base)).Error);
        var (block, error) = await blocks.AddAsync(new DomainBlockEdit("https://X.example/", DomainBlockSeverity.Silence, " note ", " public "), Base);
        Assert.Null(error);
        Assert.Equal("x.example", block!.Domain);
        Assert.Equal("note", block.Reason);
        Assert.Equal("public", block.PublicComment);
        Assert.NotNull(block.PurgedUtc);
        Assert.Contains("already blocked", (await blocks.AddAsync(new DomainBlockEdit("x.example"), Base)).Error);
    }

    [Fact]
    public async Task Controller_AddsListsImportsAndLifts_ForAdminsOnly()
    {
        var db = TestInbox.NewDb();
        var controller = Moderation(db, admin: true);

        var added = Assert.IsType<OkObjectResult>(await controller.BlockDomain(new BlockDomainRequest("bad.example", "silence", PublicComment: "spam"), default));
        Assert.Equal("silence", Assert.IsType<DomainBlockView>(added.Value).Severity);
        Assert.IsType<ConflictObjectResult>(await controller.BlockDomain(new BlockDomainRequest("bad.example"), default));
        Assert.IsType<BadRequestObjectResult>(await controller.BlockDomain(new BlockDomainRequest("ok.example", "limit"), default));
        Assert.IsType<BadRequestObjectResult>(await controller.BlockDomain(new BlockDomainRequest("not a domain"), default));
        var imported = Assert.IsType<OkObjectResult>(await controller.ImportBlockedDomains(new ImportDomainBlocksRequest("worse.example", "x.csv"), default));
        Assert.Equal(1, Assert.IsType<DomainBlockImportResult>(imported.Value).Imported);
        Assert.IsType<BadRequestObjectResult>(await controller.ImportBlockedDomains(new ImportDomainBlocksRequest(null, null), default));

        var list = Json(await controller.ListBlockedDomains("worse", cancellationToken: default));
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        Assert.Equal("suspend", list.GetProperty("blocks")[0].GetProperty("severity").GetString());

        var id = (await db.BlockedDomains.SingleAsync(x => x.Domain == "worse.example")).Id;
        Assert.IsType<NoContentResult>(await controller.UnblockDomain(id, default));
        Assert.IsType<NotFoundResult>(await controller.UnblockDomain(id, default));

        var staff = Moderation(db, admin: false);
        Assert.IsType<UnauthorizedResult>(await staff.BlockDomain(new BlockDomainRequest("x.example"), default));
        Assert.IsType<UnauthorizedResult>(await staff.ImportBlockedDomains(new ImportDomainBlocksRequest("x.example", null), default));
        Assert.IsType<UnauthorizedResult>(await staff.ListBlockedDomains(cancellationToken: default));
        Assert.IsType<UnauthorizedResult>(await staff.SaveDomainBlockSettings(new DomainBlockSettings("all", "all"), default));
    }

    [Fact]
    public async Task Purge_RemovesWhatIsKeptFromASuspendedServer_AndEndsFollowsBothWays()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var alicePost = AddPost(db, alice);
        var carol = AddCarol(db);
        var sub = new RemoteActor { Uri = "https://sub.remote.example/users/sam", Username = "sam", Domain = "sub.remote.example", Inbox = "https://sub.remote.example/users/sam/inbox" };
        var other = new RemoteActor { Uri = "https://elsewhere.example/users/erin", Username = "erin", Domain = "elsewhere.example", Inbox = "https://elsewhere.example/users/erin/inbox" };
        db.RemoteActors.AddRange(sub, other);
        await db.SaveChangesAsync();

        var carolPost = AddRemotePost(db);
        var otherPost = new RemotePost { Uri = "https://elsewhere.example/notes/1", RemoteActorId = other.Id, Content = "Kept" };
        db.RemotePosts.Add(otherPost);
        AddRemoteFollower(db, alice, Carol);
        AddRemoteFollower(db, alice, sub.Uri, approved: false);
        AddRemoteFollower(db, alice, other.Uri);
        db.RemoteFollows.Add(new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = carol.Id, FollowActivityId = $"{Base}/users/alice#follows/1", State = RemoteFollowState.Accepted });
        db.RemoteFollows.Add(new RemoteFollow { LocalUserId = bob.Id, RemoteActorId = other.Id, FollowActivityId = $"{Base}/users/bob#follows/2", State = RemoteFollowState.Accepted });
        db.RemotePostBoosts.Add(new RemotePostBoost { RemotePostId = carolPost.Id, LocalUserId = bob.Id, ActivityId = $"{Base}/users/bob#boosts/1" });
        db.RemotePostLikes.Add(new RemotePostLike { RemotePostId = carolPost.Id, LocalUserId = alice.Id, ActivityId = $"{Base}/users/alice#likes/1" });
        db.RemoteBoosts.Add(new RemoteBoost { BoosterId = sub.Id, RemotePostId = otherPost.Id, ActivityId = "https://sub.remote.example/boosts/1" });
        db.LikeActivities.Add(new LikeActivity { PostId = alicePost.Id, RemoteActorId = Carol, ActivityId = "https://remote.example/likes/1" });
        db.AnnounceActivities.Add(new AnnounceActivity { PostId = alicePost.Id, RemoteActorId = sub.Uri, ActivityId = "https://sub.remote.example/announces/1" });
        db.Comments.Add(new Comment { PostId = alicePost.Id, RemoteActorId = Carol, Uri = "https://remote.example/notes/reply", Content = "Hi" });
        db.Comments.Add(new Comment { PostId = alicePost.Id, RemoteActorId = other.Uri, Uri = "https://elsewhere.example/notes/reply", Content = "Hello" });
        await db.SaveChangesAsync();

        var blocks = TestDomainBlocks.For(db);
        var (block, _) = await blocks.AddAsync(new DomainBlockEdit("remote.example"), Base);
        Assert.Null(block!.PurgedUtc);

        Assert.Equal(1, await blocks.RunDueAsync());
        Assert.Equal(0, await blocks.RunDueAsync());

        db.ChangeTracker.Clear();
        Assert.NotNull((await db.BlockedDomains.SingleAsync()).PurgedUtc);

        // Carol's follow of alice was rejected; sam's pending request just went. Alice's follow of carol was undone.
        var reject = Assert.Single(db.FederatedActivities, x => x.Type == "Reject");
        Assert.Equal(carol.Inbox, reject.DestinationInbox);
        Assert.Equal("alice", reject.Username);
        Assert.Contains(Carol, reject.PayloadJson);
        var undoFollow = Assert.Single(db.FederatedActivities, x => x.Type == "Undo" && x.Username == "alice");
        Assert.Equal(carol.Inbox, undoFollow.DestinationInbox);
        Assert.Contains($"{Base}/users/alice#follows/1", undoFollow.PayloadJson);
        // Bob's boost of carol's post was undone too.
        Assert.Contains(db.FederatedActivities, x => x.Type == "Undo" && x.Username == "bob" && x.PayloadJson.Contains("#boosts/1"));

        Assert.Equal([other.Uri], db.FollowRequests.Select(x => x.RemoteActorId));
        Assert.Equal([other.Id], db.RemoteFollows.Select(x => x.RemoteActorId));
        Assert.Equal([otherPost.Id], db.RemotePosts.Select(x => x.Id));
        Assert.Empty(db.RemotePostBoosts);
        Assert.Empty(db.RemotePostLikes);
        Assert.Empty(db.RemoteBoosts);
        Assert.Empty(db.LikeActivities);
        Assert.Empty(db.AnnounceActivities);
        Assert.Equal([other.Uri], db.Comments.Select(x => x.RemoteActorId));
        // Their account records stay, as Mastodon keeps them.
        Assert.Equal(3, db.RemoteActors.Count());
    }

    [Fact]
    public async Task Purge_ThatFailsForSomeServers_GoesOnWithTheRest_AndTriesThemAgain()
    {
        var saves = new FailingSaves();
        var db = new AppDbContext(TestInbox.NewOptions(saves));
        var alice = AddUser(db, "alice");
        var start = DateTimeOffset.UtcNow.AddDays(-1);
        for (var i = 0; i < 7; i++)
        {
            var uri = $"https://s{i}.example/users/bob";
            db.RemoteActors.Add(new RemoteActor { Uri = uri, Username = "bob", Domain = $"s{i}.example", Inbox = $"{uri}/inbox" });
            AddRemoteFollower(db, alice, uri);
            db.BlockedDomains.Add(new BlockedDomain { Domain = $"s{i}.example", Severity = DomainBlockSeverity.Suspend, CreatedUtc = start.AddMinutes(i) });
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var blocks = TestDomainBlocks.For(db);

        // The six oldest fail.
        saves.Refuse = x => x is FollowRequest follow && !follow.RemoteActorId.Contains("s6.");
        Assert.Equal(1, await blocks.RunDueAsync());
        Assert.Equal(["s6.example"], db.BlockedDomains.AsNoTracking().Where(x => x.PurgedUtc != null).Select(x => x.Domain));
        Assert.Equal(6, db.FollowRequests.AsNoTracking().Count());

        saves.Refuse = null;
        Assert.Equal(6, await blocks.RunDueAsync());
        Assert.Empty(db.FollowRequests.AsNoTracking());
        Assert.Equal(7, db.FederatedActivities.AsNoTracking().Count(x => x.Type == "Reject"));
    }

    [Fact]
    public async Task Purge_IsNotNeededForALimitedServer_OrABlockMadeBeforePurgesExisted()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        AddCarol(db);
        AddRemoteFollower(db, alice, Carol);
        db.BlockedDomains.Add(new BlockedDomain { Domain = "old.example", PurgedUtc = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        var blocks = TestDomainBlocks.For(db);

        await blocks.AddAsync(new DomainBlockEdit("remote.example", DomainBlockSeverity.Silence), Base);

        Assert.Equal(0, await blocks.RunDueAsync());
        Assert.Single(db.FollowRequests);
        Assert.Empty(db.FederatedActivities);
    }

    [Fact]
    public async Task Federated_LeavesOutLimitedServers_ButTheirPostsStayReachable()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var post = AddRemotePost(db);
        db.RemoteFollows.Add(new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = post.RemoteActorId, FollowActivityId = "f", State = RemoteFollowState.Accepted });
        db.BlockedDomains.Add(new BlockedDomain { Domain = "remote.example", Severity = DomainBlockSeverity.Silence });
        await db.SaveChangesAsync();

        // Out of the public timeline, even for someone following the author, as on Mastodon...
        Assert.Empty(JsonArray(await Timelines(db, alice).Federated(cancellationToken: default)));
        // ...but still there for direct links and their followers' feed.
        Assert.IsType<OkObjectResult>(await RemotePosts(db, null).Get(post.Id, default));
        Assert.Single(JsonArray(await new ApiFeedController(db, new Viewers(alice), TestLikes.For(db), TestBoosts.For(db)) { ControllerContext = Context() }.Get(cancellationToken: default)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALimitedAccount_IsLeftOutOnlyWhereALimitedServerWouldBe_AndABlockedOneEverywhere(bool onlyLimited)
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var post = AddRemotePost(db);
        var author = db.RemoteActors.Local.Single(x => x.Id == post.RemoteActorId);
        db.RemoteFollows.Add(new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = author.Id, FollowActivityId = "f", State = RemoteFollowState.Accepted });
        db.BlockedUsers.Add(new BlockedUser { RemoteActorId = author.Uri, ShadowSilence = onlyLimited });
        await db.SaveChangesAsync();

        Assert.Empty(JsonArray(await Timelines(db, alice).Federated(cancellationToken: default)));
        Assert.Equal(onlyLimited, await RemotePosts(db, null).Get(post.Id, default) is OkObjectResult);
        Assert.Equal(onlyLimited ? 1 : 0, JsonArray(await new ApiFeedController(db, new Viewers(alice), TestLikes.For(db), TestBoosts.For(db)) { ControllerContext = Context() }.Get(cancellationToken: default)).Count());
    }

    [Fact]
    public async Task SuspendedSubdomains_AreLeftOutEverywhere()
    {
        var db = TestInbox.NewDb();
        var post = AddRemotePost(db);
        db.BlockedDomains.Add(new BlockedDomain { Domain = "example", Severity = DomainBlockSeverity.Suspend });
        await db.SaveChangesAsync();

        Assert.IsType<NotFoundResult>(await RemotePosts(db, null).Get(post.Id, default));
        Assert.Empty(JsonArray(await Timelines(db, null).Federated(cancellationToken: default)));
    }

    [Fact]
    public async Task RejectMedia_LeavesTheImagesOutOfResponses()
    {
        var db = TestInbox.NewDb();
        var post = AddRemotePost(db);
        db.BlockedDomains.Add(new BlockedDomain { Domain = "remote.example", Severity = DomainBlockSeverity.Noop, RejectMedia = true });
        await db.SaveChangesAsync();

        var row = JsonArray(await Timelines(db, null).Federated(cancellationToken: default)).Single();

        Assert.True(row.GetProperty("mediaHidden").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, row.GetProperty("mediaUrl").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, row.GetProperty("media")[0].GetProperty("url").ValueKind);
        Assert.Equal(post.Uri, row.GetProperty("url").GetString());
    }

    [Fact]
    public async Task RejectMedia_DoesNotTouchOtherServers()
    {
        var db = TestInbox.NewDb();
        AddRemotePost(db);
        db.BlockedDomains.Add(new BlockedDomain { Domain = "other.example", Severity = DomainBlockSeverity.Noop, RejectMedia = true });
        await db.SaveChangesAsync();

        var row = JsonArray(await Timelines(db, null).Federated(cancellationToken: default)).Single();

        Assert.False(row.GetProperty("mediaHidden").GetBoolean());
        Assert.Equal("https://media.remote.example/0.jpg", row.GetProperty("mediaUrl").GetString());
    }

    [Fact]
    public async Task Follows_CantLookUpAccountsOnASuspendedServer()
    {
        var db = TestInbox.NewDb();
        AddCarol(db);
        db.BlockedDomains.Add(new BlockedDomain { Domain = "remote.example", Severity = DomainBlockSeverity.Suspend });
        await db.SaveChangesAsync();
        var follows = FollowsFor(db);

        Assert.Null(await follows.ResolveAsync("carol@remote.example", Request()));
        Assert.Null(await follows.ResolveAsync("@carol@sub.remote.example", Request()));
        Assert.Null(await follows.ResolveAsync(Carol, Request()));
    }

    [Theory]
    [InlineData("disabled", "disabled", false, null, null)]
    [InlineData("users", "users", false, null, null)]
    [InlineData("users", "users", true, 2, "Spam")]
    [InlineData("all", "disabled", false, 2, null)]
    [InlineData("all", "users", false, 2, null)]
    [InlineData("all", "all", false, 2, "Spam")]
    public async Task PublicList_FollowsTheSettings(string show, string rationale, bool signedIn, int? count, string? comment)
    {
        var db = TestInbox.NewDb();
        db.BlockedDomains.Add(new BlockedDomain { Domain = "spam.example", Severity = DomainBlockSeverity.Silence, PublicComment = "Spam", Reason = "private" });
        db.BlockedDomains.Add(new BlockedDomain { Domain = "example.com", Severity = DomainBlockSeverity.Suspend, Obfuscate = true });
        db.BlockedDomains.Add(new BlockedDomain { Domain = "media.example", Severity = DomainBlockSeverity.Noop, RejectMedia = true });
        await db.SaveChangesAsync();
        var blocks = TestDomainBlocks.For(db);
        Assert.Null(await blocks.SaveSettingsAsync(new DomainBlockSettings(show, rationale)));

        var viewer = signedIn ? AddUser(db, "alice") : null;
        var result = await new DomainBlocksController(blocks, new Viewers(viewer)) { ControllerContext = Context() }.List(default);

        if (count is null)
        {
            Assert.IsType<NotFoundResult>(result);
            return;
        }

        var list = Assert.IsAssignableFrom<IReadOnlyList<PublicDomainBlock>>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(count, list.Count);
        Assert.Equal(new PublicDomainBlock("spam.example", "silence", comment), list[0]);
        Assert.Equal(new PublicDomainBlock("exa****.*om", "suspend", null), list[1]);
    }

    [Fact]
    public async Task Settings_DefaultToDisabled_AsOnMastodon_AndRefuseUnknownValues()
    {
        var db = TestInbox.NewDb();
        var controller = Moderation(db, admin: true);

        var settings = Assert.IsType<DomainBlockSettings>(Assert.IsType<OkObjectResult>(await controller.GetDomainBlockSettings(default)).Value);
        Assert.Equal(new DomainBlockSettings("disabled", "disabled"), settings);
        Assert.IsType<BadRequestObjectResult>(await controller.SaveDomainBlockSettings(new DomainBlockSettings("everyone", "all"), default));
        var saved = Assert.IsType<OkObjectResult>(await controller.SaveDomainBlockSettings(new DomainBlockSettings("all", "users"), default));
        Assert.Equal(new DomainBlockSettings("all", "users"), saved.Value);
    }

    [Fact]
    public async Task Delivery_DropsActivitiesToASuspendedServer_ExceptTheRejectsAndUndosEndingFollows()
    {
        var db = TestInbox.NewDb();
        db.BlockedDomains.Add(new BlockedDomain { Domain = "remote.example", Severity = DomainBlockSeverity.Suspend });
        foreach (var type in new[] { "Create", "Reject", "Undo" })
        {
            db.FederatedActivities.Add(new FederatedActivity { ActivityId = type, Username = "nobody", Type = type, PayloadJson = "{}", Direction = ActivityDirection.Outbound, DestinationInbox = "https://sub.remote.example/inbox" });
        }

        await db.SaveChangesAsync();
        var options = InteractionKit.Options();
        var delivery = new FederationDeliveryService(
            new PostgresActivityRepository(db),
            new PostgresUserRepository(db),
            new PostgresFollowRequestRepository(db),
            new ActivityPubService(options),
            new ActivityPubSignatureService(),
            new PostgresDeliveryRepository(db),
            new NoHttp(),
            new PublicUrls(options),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FederationDeliveryService>.Instance,
            new InstanceActor(db),
            new PostgresBlockedDomainRepository(db));

        await delivery.DeliverPendingAsync();

        db.ChangeTracker.Clear();
        Assert.Equal("dead_letter:DomainSuspended", (await db.FederatedActivities.SingleAsync(x => x.Type == "Create")).DeliveryStatus);
        // The others went on to be sent (and failed here only for want of a key for "nobody").
        Assert.All(await db.FederatedActivities.Where(x => x.Type != "Create").ToListAsync(), x => Assert.Equal("dead_letter:MissingPrivateKey", x.DeliveryStatus));
    }

    [Fact]
    public async Task AboutPage_IsAnEditablePolicyPage()
    {
        var db = TestInbox.NewDb();
        var policies = new Policies(db, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<Policies>.Instance);

        var empty = await policies.GetPageAsync(PolicyPages.About, "studiofed.example");
        Assert.Equal("About", empty.Title);
        Assert.Equal(string.Empty, empty.Html);

        var (saved, error) = await policies.SavePageAsync(PolicyPages.About, new PolicyPageEdit("Run by **Andy**."), $"{Base}/about");
        Assert.Null(error);
        Assert.Contains("<strong>Andy</strong>", saved!.Html);
    }

    private static OpsModerationController Moderation(AppDbContext db, bool admin)
        => new(new FixedOpsAuth(admin), db, TestDomainBlocks.For(db), new PublicUrls(InteractionKit.Options())) { ControllerContext = Context() };

    private static ApiRemotePostsController RemotePosts(AppDbContext db, LocalUser? viewer)
        => new(db, new Viewers(viewer), TestLikes.For(db), TestBoosts.For(db), InteractionKit.Options()) { ControllerContext = Context() };

    private static ApiTimelinesController Timelines(AppDbContext db, LocalUser? viewer)
        => new(db, new PostgresImageRepository(db), new Viewers(viewer), TestLikes.For(db), TestBoosts.For(db), InteractionKit.Options()) { ControllerContext = Context() };

    private sealed class FixedOpsAuth(bool admin) : IOpsAuthService
    {
        public Task<bool> IsAuthorizedAsync(Microsoft.AspNetCore.Http.HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(admin);
        public Task<bool> IsStaffAsync(Microsoft.AspNetCore.Http.HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Refuse());

        private sealed class Refuse : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => throw new InvalidOperationException($"Unexpected request to {request.RequestUri}");
        }
    }
}
