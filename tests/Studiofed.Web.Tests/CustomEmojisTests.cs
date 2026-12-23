using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Studiofed.Web.Commands;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

public sealed class CustomEmojisTests
{
    private const string Remote = "remote.example";
    private const string FoxUrl = "https://media.remote.example/fox.png";

    // ---- shortcodes in text ----

    [Theory]
    [InlineData("a :fox: b", "fox")]
    [InlineData(":fox:", "fox")]
    [InlineData("(:fox:) :Cat_2:!", "fox,Cat_2")]
    [InlineData("line\n:fox:\nline", "fox")]
    [InlineData(":fox: :fox:", "fox,fox")]
    [InlineData("a:fox:", "")]
    [InlineData(":fox:b", "")]
    [InlineData("é:fox:", "")]
    [InlineData(":fox::cat:", "")]
    [InlineData(":x:", "")]
    [InlineData("10:30:45", "")]
    [InlineData("https://example.com:8080/", "")]
    [InlineData(null, "")]
    public void Shortcodes_FollowMastodonsRule(string? text, string expected)
        => Assert.Equal(expected, string.Join(',', CustomEmojis.Shortcodes(text)));

    [Fact]
    public async Task Attach_UsesTheAuthorsOwnServersEmoji_ThatAreEnabledAndStored()
    {
        var kit = new Kit();
        var local = kit.Add("fox");
        var remote = kit.Add("fox", Remote);
        kit.Add("off", disabled: true);
        kit.Add("waiting", Remote, stored: false);
        var alice = AddUser(kit.Db, "alice");
        alice.DisplayName = "Alice :fox:";
        var post = AddPost(kit.Db, alice);
        post.Caption = "Hi :fox: :off: :FOX: :nope:";
        var elsewhere = AddRemotePost(kit.Db);
        elsewhere.Content = ":fox: :waiting:";

        await CustomEmojis.AttachAsync(kit.Db, [post, elsewhere, null]);

        Assert.Equal(local.Id, Assert.Single(post.Emojis).Id);
        Assert.Equal(local.Id, Assert.Single(post.Owner!.Emojis).Id);
        Assert.Equal(remote.Id, Assert.Single(elsewhere.Emojis).Id);
        Assert.Empty(elsewhere.RemoteActor!.Emojis);
    }

    // ---- federating out ----

    [Fact]
    public async Task APostsNote_AndItsAuthorsActor_CarryEmojiTags()
    {
        var kit = new Kit();
        var fox = kit.Add("fox");
        var alice = AddUser(kit.Db, "alice");
        alice.Summary = "I like :fox:";
        var post = AddPost(kit.Db, alice);
        post.Caption = "A :fox:";
        post.Tags = ["wild"];
        await kit.Db.SaveChangesAsync();
        kit.Db.ChangeTracker.Clear();

        var note = Json(await Federation(kit.Db).Post(post.Id, default));
        var actor = Json(await Federation(kit.Db).Actor("alice", default));

        Assert.Equal(["Hashtag", "Emoji"], note.GetProperty("tag").EnumerateArray().Select(x => x.GetProperty("type").GetString()));
        foreach (var tag in new[] { note.GetProperty("tag")[1], Assert.Single(actor.GetProperty("tag").EnumerateArray()) })
        {
            Assert.Equal($"{Base}/emojis/{fox.Id}", tag.GetProperty("id").GetString());
            Assert.Equal(":fox:", tag.GetProperty("name").GetString());
            Assert.Equal("2026-12-01T10:00:00Z", tag.GetProperty("updated").GetString());
            Assert.Equal("image/png", tag.GetProperty("icon").GetProperty("mediaType").GetString());
            Assert.Equal($"{Base}/api/media/emoji/{fox.Id}/{fox.ImageKey}", tag.GetProperty("icon").GetProperty("url").GetString());
        }

        Assert.Contains("toot:Emoji", note.GetProperty("@context").GetRawText());
    }

    [Fact]
    public async Task ACommentSentElsewhere_CarriesItsEmoji()
    {
        var kit = new Kit();
        kit.Add("fox");
        var alice = AddUser(kit.Db, "alice");
        var post = AddRemotePost(kit.Db);

        var view = await CommentsFor(kit.Db).AddToRemoteAsync(Request(), Viewer(alice), post, "Lovely :fox:");

        Assert.Equal("fox", Assert.Single(view.Emojis!).Shortcode);
        var sent = await kit.Db.FederatedActivities.FirstAsync(x => x.Type == "Create");
        var tags = JsonDocument.Parse(sent.PayloadJson).RootElement.GetProperty("object").GetProperty("tag").EnumerateArray();
        Assert.Contains(tags, x => x.GetProperty("type").GetString() == "Emoji" && x.GetProperty("name").GetString() == ":fox:");
    }

    // ---- other servers' emoji ----

    [Fact]
    public void TagsOf_ReadsEmojiTags_AndSkipsUnusableOnes()
    {
        var obj = JsonSerializer.SerializeToElement(new JsonObject
        {
            ["tag"] = new JsonArray(
                Tag("fox", FoxUrl, "2026-12-01T10:00:00Z"),
                Tag("fox", "https://media.remote.example/second.png"),
                Tag("bad-code", FoxUrl),
                Tag("nourl", null),
                Tag("relative", "/fox.png"),
                new JsonObject { ["type"] = "Hashtag", ["name"] = "#fox" },
                "text")
        });

        var tag = Assert.Single(CustomEmojis.TagsOf(obj));

        Assert.Equal(new EmojiTag("fox", FoxUrl, new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero)), tag);
        Assert.Empty(CustomEmojis.TagsOf(JsonSerializer.SerializeToElement(new { })));
        Assert.Single(CustomEmojis.TagsOf(JsonSerializer.SerializeToElement(new JsonObject { ["tag"] = Tag("one", FoxUrl) })));
    }

    [Fact]
    public async Task ARemotePostsEmoji_AreQueued_ThenFetched_ThenShown()
    {
        var kit = new Kit();
        kit.Images[FoxUrl] = [1, 2, 3];
        AddCarol(kit.Db);
        var remote = new StubRemoteActors();
        var note = Note(":fox: at dawn");
        remote.Objects["https://remote.example/notes/1"] = note.ToJsonString();

        var dry = await RemotePostsFor(kit.Db, remote).FetchAsync("https://remote.example/notes/1", dryRun: true);
        Assert.NotNull(dry.Post);
        Assert.Empty(kit.Db.CustomEmojis);

        var stored = await RemotePostsFor(kit.Db, remote).FetchAsync("https://remote.example/notes/1", dryRun: false);
        Assert.Equal(FetchPostOutcome.Stored, stored.Outcome);
        var emoji = await kit.Db.CustomEmojis.SingleAsync();
        Assert.Equal(("fox", Remote, FoxUrl), (emoji.Shortcode, emoji.Domain, emoji.RemoteImageUrl));
        Assert.NotNull(emoji.FetchDueUtc);
        Assert.Null(emoji.Url);

        Assert.Equal(1, await kit.Emojis.FetchDueAsync());
        Assert.Equal(0, await kit.Emojis.FetchDueAsync());

        Assert.Null(emoji.FetchDueUtc);
        Assert.Equal([1, 2, 3], kit.Storage.Objects[emoji.ImageKey!].Content);
        await CustomEmojis.AttachAsync(kit.Db, [stored.Post]);
        Assert.Equal("fox", Assert.Single(stored.Post!.Emojis).Shortcode);
    }

    [Fact]
    public async Task ARemoteComment_BringsItsEmoji()
    {
        var kit = new Kit();
        var post = AddPost(kit.Db, AddUser(kit.Db, "alice"));
        AddCarol(kit.Db);
        var reply = Note("Nice :fox:");
        reply["inReplyTo"] = PostUri(post);
        reply.Remove("attachment");

        await CommentsFor(kit.Db).HandleAsync(Request(), Activity("Create", Carol, reply));

        Assert.Single(kit.Db.Comments);
        Assert.Equal(Remote, (await kit.Db.CustomEmojis.SingleAsync()).Domain);
    }

    [Theory]
    [InlineData(DomainBlockSeverity.Suspend, false, 0)]
    [InlineData(DomainBlockSeverity.Noop, true, 0)]
    [InlineData(DomainBlockSeverity.Silence, false, 1)]
    public async Task Keep_TakesNothing_FromSuspendedOrRejectMediaServers(DomainBlockSeverity severity, bool rejectMedia, int kept)
    {
        var kit = new Kit();
        kit.Db.BlockedDomains.Add(new BlockedDomain { Domain = "example", Severity = severity, RejectMedia = rejectMedia });
        await kit.Db.SaveChangesAsync();

        await CustomEmojis.KeepAsync(kit.Db, Remote, [new EmojiTag("fox", FoxUrl, null)]);

        Assert.Equal(kept, await kit.Db.CustomEmojis.CountAsync());
    }

    [Theory]
    [InlineData(FoxUrl, null, false)]
    [InlineData(FoxUrl, "2026-11-01T00:00:00Z", false)]
    [InlineData(FoxUrl, "2026-12-02T00:00:00Z", true)]
    [InlineData("https://media.remote.example/new.png", null, true)]
    public async Task Keep_FetchesAKnownEmojiAgain_OnlyWhenItChanged(string url, string? updated, bool queued)
    {
        var kit = new Kit();
        var emoji = kit.Add("fox", Remote);

        await CustomEmojis.KeepAsync(kit.Db, Remote, [new EmojiTag("fox", url, updated is null ? null : DateTimeOffset.Parse(updated, System.Globalization.CultureInfo.InvariantCulture))]);

        Assert.Equal(queued, emoji.FetchDueUtc is not null);
        Assert.Equal(url, emoji.RemoteImageUrl);
        Assert.Single(kit.Db.CustomEmojis);
    }

    [Fact]
    public async Task Fetch_ReplacesAChangedImage_AndRemovesTheOldOne()
    {
        var kit = new Kit();
        kit.Images[FoxUrl] = [9];
        var emoji = kit.Add("fox", Remote);
        var old = emoji.ImageKey!;
        emoji.FetchDueUtc = DateTimeOffset.UtcNow;
        await kit.Db.SaveChangesAsync();

        await kit.Emojis.FetchDueAsync();

        Assert.NotEqual(old, emoji.ImageKey);
        Assert.Equal(emoji.ImageKey, Assert.Single(kit.Storage.Objects).Key);
    }

    [Fact]
    public async Task Fetch_TriesAgainLater_ThenGivesUp_KeepingAnyImageItHad()
    {
        var kit = new Kit();
        var emoji = kit.Add("fox", Remote);
        var key = emoji.ImageKey;

        for (var attempt = 1; attempt <= CustomEmojis.MaxFetchAttempts; attempt++)
        {
            emoji.FetchDueUtc = DateTimeOffset.UtcNow.AddSeconds(-1);
            await kit.Db.SaveChangesAsync();
            Assert.Equal(1, await kit.Emojis.FetchDueAsync());
            Assert.Equal(attempt, emoji.FetchAttempts);
            Assert.Equal(attempt < CustomEmojis.MaxFetchAttempts, emoji.FetchDueUtc > DateTimeOffset.UtcNow);
        }

        Assert.Null(emoji.FetchDueUtc);
        Assert.Equal(key, emoji.ImageKey);
    }

    [Theory]
    [InlineData("image/svg+xml", 10)]
    [InlineData("image/jpeg", 10)]
    [InlineData("image/png", CustomEmojis.MaxImageBytes)]
    [InlineData("image/png", CustomEmojis.MaxImageBytes + 5000)]
    public async Task Fetch_KeepsNothing_ButASmallPngGifOrWebp(string type, int length)
    {
        var kit = new Kit(new FakeImageProcessor { ContentType = type });
        kit.Images[FoxUrl] = new byte[length];
        await CustomEmojis.KeepAsync(kit.Db, Remote, [new EmojiTag("fox", FoxUrl, null)]);

        await kit.Emojis.FetchDueAsync();

        var emoji = await kit.Db.CustomEmojis.SingleAsync();
        Assert.Null(emoji.ImageKey);
        Assert.Null(emoji.FetchDueUtc);
        Assert.Empty(kit.Storage.Objects);
    }

    [Fact]
    public async Task Fetch_NeverAsksOverPlainHttp()
    {
        var kit = new Kit();
        await CustomEmojis.KeepAsync(kit.Db, Remote, [new EmojiTag("fox", "http://media.remote.example/fox.png", null)]);

        await kit.Emojis.FetchDueAsync();

        Assert.Empty(kit.Requested);
    }

    [Theory]
    [InlineData(DomainBlockSeverity.Suspend, false)]
    [InlineData(DomainBlockSeverity.Noop, true)]
    public async Task BlockingAServer_RemovesItsEmoji_AndItsSubdomains(DomainBlockSeverity severity, bool rejectMedia)
    {
        var kit = new Kit();
        kit.Add("fox", Remote);
        kit.Add("fox", "sub." + Remote);
        var other = kit.Add("fox", "notremote.example");
        var own = kit.Add("fox");
        var blocks = TestDomainBlocks.For(kit.Db, kit.Emojis);
        var (block, error) = await blocks.AddAsync(new DomainBlockEdit(Remote, severity, RejectMedia: rejectMedia), Base);
        Assert.Null(error);

        Assert.Equal(1, await blocks.RunDueAsync());

        Assert.Equal(new[] { other.Id, own.Id }.Order(), await kit.Db.CustomEmojis.Select(x => x.Id).OrderBy(x => x).ToListAsync());
        Assert.Equal(2, kit.Storage.Objects.Count);
        Assert.NotNull((await kit.Db.BlockedDomains.SingleAsync()).PurgedUtc);
        Assert.NotNull(block);
    }

    // ---- reading ----

    [Fact]
    public async Task CustomEmojis_ListsThisServersEnabledListedEmoji_AsMastodonDoes()
    {
        var kit = new Kit();
        var fox = kit.Add("fox");
        fox.Category = "Animals";
        fox.StaticKey = "still.webp";
        kit.Add("plain");
        kit.Add("off", disabled: true);
        kit.Add("hidden").VisibleInPicker = false;
        kit.Add("theirs", Remote);
        await kit.Db.SaveChangesAsync();

        var list = Json(await kit.Public.List(default)).EnumerateArray().ToDictionary(x => x.GetProperty("shortcode").GetString()!);

        Assert.Equal(["fox", "plain"], list.Keys.Order());
        Assert.Equal($"{Base}/api/media/emoji/{fox.Id}/{fox.ImageKey}", list["fox"].GetProperty("url").GetString());
        Assert.Equal($"{Base}/api/media/emoji/{fox.Id}/still.webp", list["fox"].GetProperty("static_url").GetString());
        Assert.Equal("Animals", list["fox"].GetProperty("category").GetString());
        Assert.True(list["fox"].GetProperty("visible_in_picker").GetBoolean());
        Assert.False(list["plain"].TryGetProperty("category", out _));
        Assert.Equal(list["plain"].GetProperty("url").GetString(), list["plain"].GetProperty("static_url").GetString());
    }

    [Fact]
    public async Task Image_ServesOnlyTheEmojisOwnImage()
    {
        var kit = new Kit();
        var fox = kit.Add("fox");
        kit.Storage.Objects["private.jpg"] = ([1], "image/jpeg");

        var image = Assert.IsType<FileStreamResult>(await kit.Public.Image(fox.Id, fox.ImageKey!, default));

        Assert.Equal("image/png", image.ContentType);
        Assert.Equal("nosniff", kit.Public.Response.Headers["X-Content-Type-Options"]);
        Assert.Contains("immutable", kit.Public.Response.Headers.CacheControl.ToString());
        Assert.IsType<NotFoundResult>(await kit.Public.Image(fox.Id, "private.jpg", default));
        Assert.IsType<NotFoundResult>(await kit.Public.Image(Guid.NewGuid(), fox.ImageKey!, default));
    }

    [Fact]
    public async Task Object_IsThisServersEmojiOnly()
    {
        var kit = new Kit();

        var json = Json(await kit.Public.Object(kit.Add("fox").Id, default));

        Assert.Equal(("Emoji", ":fox:"), (json.GetProperty("type").GetString(), json.GetProperty("name").GetString()));
        Assert.True(json.TryGetProperty("@context", out _));
        Assert.IsType<NotFoundResult>(await kit.Public.Object(kit.Add("fox", Remote).Id, default));
    }

    [Fact]
    public async Task PostAndCommentResponses_CarryTheirEmoji()
    {
        var kit = new Kit();
        kit.Add("fox", Remote);
        kit.Add("name", Remote);
        var cat = kit.Add("cat");
        var alice = AddUser(kit.Db, "alice");
        var post = AddRemotePost(kit.Db);
        post.Content = "A :fox: and a :cat:";
        post.RemoteActor!.DisplayName = "Carol :name:";
        await kit.Db.SaveChangesAsync();
        kit.Db.ChangeTracker.Clear();
        var controller = new ApiRemotePostsController(kit.Db, new Viewers(alice), TestLikes.For(kit.Db), TestBoosts.For(kit.Db), InteractionKit.Options()) { ControllerContext = Context() };

        var response = Json(await controller.Get(post.Id, default));
        await CommentsFor(kit.Db).AddToRemoteAsync(Request(), Viewer(alice), post, "A :cat:");
        var comment = Assert.Single(await CommentsFor(kit.Db).ListForRemoteAsync(Request(), post.Id));

        // Carol's server has no :cat:, so hers stays as text even though this server has one.
        Assert.Equal(["fox", "name"], response.GetProperty("emojis").EnumerateArray().Select(x => x.GetProperty("shortcode").GetString()));
        Assert.Equal(new EmojiView("cat", cat.Url!, cat.StaticUrl!), Assert.Single(comment.Emojis!));
    }

    // ---- administration ----

    [Fact]
    public async Task Ops_NeedAnAdmin()
    {
        var kit = new Kit(authorized: false);
        var id = kit.Add("fox").Id;

        Assert.IsType<UnauthorizedResult>(await kit.Ops.List());
        Assert.IsType<UnauthorizedResult>(await kit.Ops.Create(File([1]), "cat", null));
        Assert.IsType<UnauthorizedResult>(await kit.Ops.Update(id, new EmojiEdit(Disabled: true), default));
        Assert.IsType<UnauthorizedResult>(await kit.Ops.Copy(id, default));
        Assert.IsType<UnauthorizedResult>(await kit.Ops.Delete(id, default));
        Assert.False((await kit.Db.CustomEmojis.SingleAsync()).Disabled);
    }

    [Fact]
    public async Task Create_StoresTheImage_AndAStillCopyOfAMovingOne()
    {
        var kit = new Kit(new FakeImageProcessor { ContentType = "image/gif", Animated = true });

        var json = Json(await kit.Ops.Create(File([1, 2]), " :party: ", " Fun ", visibleInPicker: false));

        var emoji = await kit.Db.CustomEmojis.SingleAsync();
        Assert.Equal(("party", "", "Fun", false), (emoji.Shortcode, emoji.Domain, emoji.Category, emoji.VisibleInPicker));
        Assert.Equal("image/gif", kit.Storage.Objects[emoji.ImageKey!].ContentType);
        Assert.Equal("image/webp", kit.Storage.Objects[emoji.StaticKey!].ContentType);
        Assert.NotEqual(json.GetProperty("url").GetString(), json.GetProperty("staticUrl").GetString());
    }

    [Theory]
    [InlineData("x", 5, "at least 2")]
    [InlineData("no spaces", 5, "at least 2")]
    [InlineData("naïve", 5, "at least 2")]
    [InlineData("taken", 5, "already")]
    [InlineData("big", CustomEmojis.MaxImageBytes, "smaller than 256 KB")]
    public async Task Create_RefusesABadShortcodeOrImage(string shortcode, int length, string expected)
    {
        var kit = new Kit();
        kit.Add("taken");

        var result = Assert.IsType<BadRequestObjectResult>(await kit.Ops.Create(File(new byte[length]), shortcode, null));

        Assert.Contains(expected, Json(result).GetProperty("message").GetString());
        Assert.Single(kit.Db.CustomEmojis);
        Assert.Single(kit.Storage.Objects);
    }

    [Fact]
    public async Task Create_RefusesAMissingOrUnreadableFile_AndALongShortcode()
    {
        var kit = new Kit(new FakeImageProcessor { Undecodable = true });

        Assert.IsType<BadRequestObjectResult>(await kit.Ops.Create(null, "fox", null));
        Assert.IsType<BadRequestObjectResult>(await kit.Ops.Create(File([1]), "fox", null));
        Assert.IsType<BadRequestObjectResult>(await new Kit().Ops.Create(File([1]), new string('a', CustomEmojis.MaxShortcodeLength + 1), null));
        Assert.Empty(kit.Db.CustomEmojis);
    }

    [Fact]
    public async Task Update_ChangesOnlyWhatIsGiven()
    {
        var kit = new Kit();
        var fox = kit.Add("fox");

        await kit.Ops.Update(fox.Id, new EmojiEdit(Disabled: true, Category: " Animals "), default);
        Assert.Equal((true, true, "Animals"), (fox.Disabled, fox.VisibleInPicker, fox.Category));

        await kit.Ops.Update(fox.Id, new EmojiEdit(VisibleInPicker: false), default);
        Assert.Equal((true, false, "Animals"), (fox.Disabled, fox.VisibleInPicker, fox.Category));

        await kit.Ops.Update(fox.Id, new EmojiEdit(Category: ""), default);
        Assert.Null(fox.Category);
        Assert.IsType<BadRequestObjectResult>(await kit.Ops.Update(fox.Id, new EmojiEdit(Category: new string('a', 101)), default));
        Assert.IsType<NotFoundResult>(await kit.Ops.Update(Guid.NewGuid(), new EmojiEdit(), default));
    }

    [Fact]
    public async Task Copy_MakesALocalEmoji_ThatOutlivesTheRemoteOne()
    {
        var kit = new Kit();
        var remote = kit.Add("fox", Remote);

        Assert.IsType<OkObjectResult>(await kit.Ops.Copy(remote.Id, default));

        var local = await kit.Db.CustomEmojis.SingleAsync(x => x.Domain == "");
        Assert.NotEqual(remote.ImageKey, local.ImageKey);
        Assert.True(Assert.Single(Json(await kit.Ops.List(remote: true)).GetProperty("items").EnumerateArray()).GetProperty("hasLocal").GetBoolean());

        Assert.IsType<NoContentResult>(await kit.Ops.Delete(remote.Id, default));
        Assert.Equal(local.ImageKey, Assert.Single(kit.Storage.Objects).Key);

        Assert.IsType<BadRequestObjectResult>(await kit.Ops.Copy(local.Id, default));
        Assert.IsType<BadRequestObjectResult>(await kit.Ops.Copy(kit.Add("cat", Remote, stored: false).Id, default));
    }

    [Fact]
    public async Task List_FiltersByShortcodeAndDomain_AndPages()
    {
        var kit = new Kit();
        kit.Add("own");
        for (var i = 0; i < CustomEmojis.PageSize + 1; i++)
        {
            kit.Add($"fox{i:D2}", Remote);
        }

        kit.Add("Fox_other", "other.example");

        var first = Json(await kit.Ops.List(remote: true, domain: Remote));
        var second = Json(await kit.Ops.List(remote: true, domain: Remote, page: 2));

        Assert.Equal((CustomEmojis.PageSize, true), (first.GetProperty("items").GetArrayLength(), first.GetProperty("hasMore").GetBoolean()));
        Assert.Equal((1, false), (second.GetProperty("items").GetArrayLength(), second.GetProperty("hasMore").GetBoolean()));
        Assert.Equal("Fox_other", Assert.Single(Json(await kit.Ops.List(remote: true, shortcode: ":fox_O")).GetProperty("items").EnumerateArray()).GetProperty("shortcode").GetString());
        Assert.Equal("own", Assert.Single(Json(await kit.Ops.List()).GetProperty("items").EnumerateArray()).GetProperty("shortcode").GetString());
    }

    // ---- importing ----

    [Fact]
    public async Task Import_ReadsAnArchive_AsMastodonDoes()
    {
        var kit = new Kit();
        var taken = kit.Add("My_Fox");
        var key = taken.ImageKey;
        var archive = Archive(("pack/fox.png", 5), ("pack/cat.GIF", 5), ("pack/._cat.gif", 5), ("pack/readme.txt", 5), ("bad-name.png", 5), ("big.webp", CustomEmojis.MaxImageBytes));

        var result = await kit.Emojis.ImportAsync(archive, new EmojiImportOptions(Prefix: "my_", Category: "Pack", Unlisted: true));

        Assert.Equal((1, 1), (result.Imported, result.Skipped));
        Assert.Equal(["bad-name.png", "big.webp"], result.Failed.Select(x => x.Split(':')[0]));
        var cat = await kit.Db.CustomEmojis.SingleAsync(x => x.Shortcode == "my_cat");
        Assert.Equal(("Pack", false), (cat.Category, cat.VisibleInPicker));
        Assert.Equal(key, taken.ImageKey);

        var again = await kit.Emojis.ImportAsync(Archive(("fox.png", 5)), new EmojiImportOptions(Prefix: "my_", Overwrite: true));

        Assert.Equal((1, 0), (again.Imported, again.Skipped));
        Assert.NotEqual(key, taken.ImageKey);
        Assert.DoesNotContain(key!, kit.Storage.Objects.Keys);
    }

    [Fact]
    public async Task ImportCommand_ReportsHowItWent_InItsExitCode()
    {
        var kit = new Kit();
        await using var services = new ServiceCollection().AddSingleton(kit.Emojis).BuildServiceProvider();
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.tar.gz");
        try
        {
            await System.IO.File.WriteAllBytesAsync(path, Archive(("fox.png", 5)).ToArray());
            Assert.Equal(0, await ImportEmojiCommand.RunAsync(services, [path, "--category", "Foxes", "--suffix", "_x"]));
            Assert.Equal("Foxes", (await kit.Db.CustomEmojis.SingleAsync(x => x.Shortcode == "fox_x")).Category);

            await System.IO.File.WriteAllBytesAsync(path, Archive(("bad-name.png", 5)).ToArray());
            Assert.Equal(1, await ImportEmojiCommand.RunAsync(services, [path]));

            await System.IO.File.WriteAllTextAsync(path, "not an archive");
            Assert.Equal(1, await ImportEmojiCommand.RunAsync(services, [path]));
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        Assert.Equal(2, await ImportEmojiCommand.RunAsync(services, [path]));
        Assert.Equal(2, await ImportEmojiCommand.RunAsync(services, []));
        Assert.Equal(2, await ImportEmojiCommand.RunAsync(services, ["pack.tar.gz", "--category"]));
    }

    // ---- helpers ----

    private static JsonObject Tag(string code, string? url, string? updated = null) => new()
    {
        ["type"] = "Emoji",
        ["name"] = $":{code}:",
        ["updated"] = updated,
        ["icon"] = new JsonObject { ["type"] = "Image", ["url"] = url }
    };

    // Carol's public note 1 with a photo and the fox emoji.
    private static JsonObject Note(string content) => new()
    {
        ["id"] = "https://remote.example/notes/1",
        ["type"] = "Note",
        ["attributedTo"] = Carol,
        ["content"] = $"<p>{content}</p>",
        ["published"] = "2026-12-01T10:00:00Z",
        ["to"] = new JsonArray("https://www.w3.org/ns/activitystreams#Public"),
        ["tag"] = new JsonArray(Tag("fox", FoxUrl)),
        ["attachment"] = new JsonArray(new JsonObject { ["type"] = "Document", ["mediaType"] = "image/jpeg", ["url"] = "https://media.remote.example/0.jpg" })
    };

    private static FormFile File(byte[] content) => new(new MemoryStream(content), 0, content.Length, "file", "emoji.png");

    private static MemoryStream Archive(params (string Name, int Length)[] files)
    {
        var stream = new MemoryStream();
        using (var zip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(zip))
        {
            foreach (var (name, length) in files)
            {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(new byte[length]) });
            }
        }

        stream.Position = 0;
        return stream;
    }

    private sealed class Kit : IHttpClientFactory
    {
        public Kit(FakeImageProcessor? processor = null, bool authorized = true)
        {
            Emojis = new CustomEmojis(Db, Storage, processor ?? new FakeImageProcessor(), this, InteractionKit.Options(), NullLogger<CustomEmojis>.Instance);
            Public = new EmojisController(Emojis, Storage, new PublicUrls(InteractionKit.Options())) { ControllerContext = Context() };
            Ops = new OpsEmojisController(new FixedOps(authorized), Emojis) { ControllerContext = Context() };
        }

        public AppDbContext Db { get; } = TestInbox.NewDb();
        public InMemoryMediaStorage Storage { get; } = new();
        public CustomEmojis Emojis { get; }
        public EmojisController Public { get; }
        public OpsEmojisController Ops { get; }

        /// <summary>The images other servers have, by address; anything else is a 404.</summary>
        public Dictionary<string, byte[]> Images { get; } = [];
        public List<string> Requested { get; } = [];

        public CustomEmoji Add(string shortcode, string domain = "", bool disabled = false, bool stored = true)
        {
            var emoji = new CustomEmoji
            {
                Shortcode = shortcode,
                Domain = domain,
                Disabled = disabled,
                ImageKey = stored ? $"{Guid.NewGuid():N}.emoji.png" : null,
                ContentType = stored ? "image/png" : null,
                RemoteImageUrl = domain.Length > 0 ? FoxUrl : null,
                UpdatedUtc = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero)
            };
            if (stored)
            {
                Storage.Objects[emoji.ImageKey!] = ([1], "image/png");
            }

            Db.CustomEmojis.Add(emoji);
            Db.SaveChanges();
            return emoji;
        }

        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler(Kit owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var url = request.RequestUri!.ToString();
                owner.Requested.Add(url);
                return Task.FromResult(owner.Images.TryGetValue(url, out var image)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(image) }
                    : new HttpResponseMessage(HttpStatusCode.NotFound));
            }
        }
    }

    private sealed class FixedOps(bool authorized) : IOpsAuthService
    {
        public Task<bool> IsAuthorizedAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(authorized);
        public Task<bool> IsStaffAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(authorized);
    }
}
