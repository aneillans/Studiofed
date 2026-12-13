using System.Text.Json;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Tests;

public sealed class LinkPreviewsTests
{
    private const string Base = "https://gallery.example";

    [Fact]
    public async Task Post_ShowsItsAuthorCaptionAndAWatermarkedRendition()
    {
        var db = NewDb();
        var post = AddPost(db, AddUser(db, "alice", "Alice Smith"), caption: "Golden hour <at> the pier", width: 4000, height: 3000, alt: "A pier");

        var preview = await Previews(db).ForPathAsync(Request(), $"/photo/{post.Id}");

        Assert.Equal("Alice Smith (@alice@gallery.example)", preview.Title);
        Assert.Equal("Golden hour <at> the pier", preview.Description);
        Assert.Equal($"{Base}/photo/{post.Id}", preview.Url);
        Assert.Equal("article", preview.Type);
        Assert.Equal(new PreviewImage($"{Base}/api/media/{post.Id}/{post.Cover!.Id}?w=1600", "A pier", 1600, 1200), preview.Image);
        Assert.False(preview.NoIndex);
    }

    [Fact]
    public async Task Post_Rendered_IsEscaped_AndLinksItsOEmbed()
    {
        var db = NewDb();
        var post = AddPost(db, AddUser(db, "alice", "Alice \"Al\" <Smith>"), caption: "Fish & chips");
        var previews = Previews(db);

        var html = previews.Render(await previews.ForPathAsync(Request(), $"/photo/{post.Id}"), Request());

        Assert.Contains("<title>Alice &quot;Al&quot; &lt;Smith&gt; (@alice@gallery.example) &#183; Studiofed</title>", html);
        Assert.Contains("<meta property=\"og:description\" content=\"Fish &amp; chips\" />", html);
        Assert.Contains("<meta name=\"twitter:card\" content=\"summary_large_image\" />", html);
        Assert.Contains($"<link rel=\"alternate\" type=\"application/json+oembed\" href=\"{Base}/api/oembed?format=json&amp;url=https%3A%2F%2Fgallery.example%2Fphoto%2F{post.Id}\"", html);
        Assert.DoesNotContain("<script", html);
    }

    [Fact]
    public async Task SensitivePost_ShowsItsWarning_AndNoPicture()
    {
        var db = NewDb();
        var post = AddPost(db, AddUser(db, "alice"), caption: "Behind the warning");
        post.SetSensitivity(true, "Spiders");
        db.SaveChanges();

        var preview = await Previews(db).ForPathAsync(Request(), $"/photo/{post.Id}");

        Assert.Equal("Content warning: Spiders", preview.Description);
        Assert.Null(preview.Image);
    }

    [Fact]
    public async Task UnlistedPost_IsPreviewed_ButNotIndexed()
    {
        var db = NewDb();
        var post = AddPost(db, AddUser(db, "alice"), visibility: PostVisibility.Unlisted);

        var preview = await Previews(db).ForPathAsync(Request(), $"/photo/{post.Id}");

        Assert.Equal("article", preview.Type);
        Assert.True(preview.NoIndex);
        Assert.Contains("<meta name=\"robots\" content=\"noindex\" />", Previews(db).Render(preview, Request()));
    }

    [Theory]
    [InlineData(PostVisibility.FollowersOnly, false)]
    [InlineData(PostVisibility.Private, false)]
    [InlineData(PostVisibility.Public, true)]
    public async Task HiddenPosts_AndSuspendedAuthors_GetTheSitePreview(PostVisibility visibility, bool suspend)
    {
        var db = NewDb();
        var alice = AddUser(db, "alice");
        var post = AddPost(db, alice, caption: "Secret", visibility: visibility);
        if (suspend)
        {
            alice.SuspendedUtc = DateTimeOffset.UtcNow;
            db.SaveChanges();
        }

        var preview = await Previews(db).ForPathAsync(Request(), $"/photo/{post.Id}");

        Assert.Equal(("Studiofed", "website", null), (preview.Title, preview.Type, preview.Image));
        Assert.DoesNotContain("Secret", Previews(db).Render(preview, Request()));
    }

    [Theory]
    [InlineData("/@alice")]
    [InlineData("/@Alice@gallery.example")]
    [InlineData("@alice/")]
    public async Task Profile_ShowsNameBioAndAvatar(string path)
    {
        var db = NewDb();
        var alice = AddUser(db, "alice", "Alice Smith");
        alice.Summary = "Landscapes\n\nand   piers";
        alice.IconUrl = "avatars/alice.webp";
        db.SaveChanges();

        var preview = await Previews(db).ForPathAsync(Request(), path);

        Assert.Equal(("Alice Smith (@alice@gallery.example)", "Landscapes and piers", $"{Base}/@alice", "profile"), (preview.Title, preview.Description, preview.Url, preview.Type));
        Assert.StartsWith($"{Base}/api/users/alice/avatar?v=", preview.Image!.Url);
    }

    [Theory]
    [InlineData("/@alice@elsewhere.example")]
    [InlineData("/@nobody")]
    [InlineData("/explore")]
    [InlineData("/photo/not-a-guid")]
    [InlineData("")]
    public async Task OtherPages_GetTheSitePreview(string path)
    {
        var db = NewDb();
        AddUser(db, "alice");

        var preview = await Previews(db).ForPathAsync(Request(), path);

        Assert.Equal(("Studiofed", "website", false), (preview.Title, preview.Type, preview.HasOEmbed));
    }

    [Fact]
    public async Task OEmbed_DescribesAPostAsAPhoto_ScaledToMaxWidth()
    {
        var db = NewDb();
        var post = AddPost(db, AddUser(db, "alice", "Alice"), width: 4000, height: 3000);
        var controller = Controller(db);

        var full = Json(await controller.OEmbed($"{Base}/photo/{post.Id}", "json", null, CancellationToken.None));
        var small = Json(await controller.OEmbed($"{Base}/photo/{post.Id}", null, 500, CancellationToken.None));

        Assert.Equal(("photo", 1600, 1200), (full.GetProperty("type").GetString(), full.GetProperty("width").GetInt32(), full.GetProperty("height").GetInt32()));
        Assert.Equal($"{Base}/api/media/{post.Id}/{post.Cover!.Id}?w=1600", full.GetProperty("url").GetString());
        Assert.Equal("Alice (@alice@gallery.example)", full.GetProperty("author_name").GetString());
        Assert.Equal($"{Base}/@alice", full.GetProperty("author_url").GetString());
        Assert.Equal((500, 375), (small.GetProperty("width").GetInt32(), small.GetProperty("height").GetInt32()));
        Assert.Equal($"{Base}/api/media/{post.Id}/{post.Cover.Id}?w=960", small.GetProperty("url").GetString());
    }

    [Fact]
    public async Task OEmbed_RefusesOtherServers_UnknownPages_AndXml()
    {
        var db = NewDb();
        var post = AddPost(db, AddUser(db, "alice"));
        var controller = Controller(db);

        Assert.IsType<NotFoundResult>(await controller.OEmbed($"https://elsewhere.example/photo/{post.Id}", null, null, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await controller.OEmbed($"{Base}/explore", null, null, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await controller.OEmbed("not a url", null, null, CancellationToken.None));
        Assert.Equal(501, Assert.IsType<StatusCodeResult>(await controller.OEmbed($"{Base}/photo/{post.Id}", "xml", null, CancellationToken.None)).StatusCode);
    }

    [Fact]
    public async Task Album_ShowsItsTitleDescriptionAndFirstVisiblePost()
    {
        var db = NewDb();
        var alice = AddUser(db, "alice", "Alice");
        var hidden = AddPost(db, alice, visibility: PostVisibility.FollowersOnly);
        var shown = AddPost(db, alice, width: 2000, height: 1000);
        var album = AddAlbum(db, alice, "Piers", "Every pier\non the coast", hidden, shown);

        var preview = await Previews(db).ForPathAsync(Request(), $"/@alice/albums/{album.Id}");

        Assert.Equal(("Piers · Alice (@alice@gallery.example)", "Every pier on the coast", $"{Base}/@alice/albums/{album.Id}"), (preview.Title, preview.Description, preview.Url));
        Assert.Equal(new PreviewImage($"{Base}/api/media/{shown.Id}/{shown.Cover!.Id}?w=1600", null, 1600, 800), preview.Image);
        Assert.Contains("<meta name=\"twitter:card\" content=\"summary_large_image\" />", Previews(db).Render(preview, Request()));
    }

    [Fact]
    public async Task Album_WithoutADescription_CountsItsVisiblePosts_AndHidesASensitiveCover()
    {
        var db = NewDb();
        var alice = AddUser(db, "alice", "Alice");
        var first = AddPost(db, alice);
        first.SetSensitivity(true, null);
        db.SaveChanges();
        var album = AddAlbum(db, alice, "Night", "", first, AddPost(db, alice), AddPost(db, alice, visibility: PostVisibility.Private));

        var preview = await Previews(db).ForPathAsync(Request(), $"/@alice@gallery.example/albums/{album.Id}");

        Assert.Equal("An album of 2 posts by Alice", preview.Description);
        Assert.Null(preview.Image);
    }

    [Fact]
    public async Task Album_GetsTheSitePreview_WhenNothingInItIsVisible_OrTheLinkNamesSomeoneElse()
    {
        var db = NewDb();
        var alice = AddUser(db, "alice");
        AddUser(db, "bob");
        var empty = AddAlbum(db, alice, "Secret", "", AddPost(db, alice, visibility: PostVisibility.FollowersOnly));
        var full = AddAlbum(db, alice, "Open", "", AddPost(db, alice));

        foreach (var path in new[] { $"/@alice/albums/{empty.Id}", $"/@bob/albums/{full.Id}", $"/@alice@elsewhere.example/albums/{full.Id}", $"/@alice/albums/{Guid.NewGuid()}" })
        {
            var preview = await Previews(db).ForPathAsync(Request(), path);
            Assert.Equal(("Studiofed", "website", false), (preview.Title, preview.Type, preview.HasOEmbed));
        }
    }

    [Fact]
    public async Task OEmbed_DescribesAnAlbumAsALink_WithItsCoverAsTheThumbnail()
    {
        var db = NewDb();
        var alice = AddUser(db, "alice", "Alice");
        var post = AddPost(db, alice, width: 800, height: 600);
        var album = AddAlbum(db, alice, "Piers", "", post);

        var json = Json(await Controller(db).OEmbed($"{Base}/@alice/albums/{album.Id}", "json", null, CancellationToken.None));

        Assert.Equal("link", json.GetProperty("type").GetString());
        Assert.Equal($"{Base}/api/media/{post.Id}/{post.Cover!.Id}?w=1600", json.GetProperty("thumbnail_url").GetString());
        Assert.Equal((800, 600), (json.GetProperty("thumbnail_width").GetInt32(), json.GetProperty("thumbnail_height").GetInt32()));
        Assert.False(json.TryGetProperty("url", out _));
    }

    [Fact]
    public async Task OEmbed_DescribesASensitivePostAsALink()
    {
        var db = NewDb();
        var post = AddPost(db, AddUser(db, "alice"));
        post.SetSensitivity(true, "Spiders");
        db.SaveChanges();

        var json = Json(await Controller(db).OEmbed($"{Base}/photo/{post.Id}", null, null, CancellationToken.None));

        Assert.Equal("link", json.GetProperty("type").GetString());
        Assert.False(json.TryGetProperty("url", out _));
        Assert.False(json.TryGetProperty("thumbnail_url", out _));
    }

    [Fact]
    public async Task Head_ReturnsTheTagsAsHtml()
    {
        var db = NewDb();
        AddUser(db, "alice", "Alice");

        var result = Assert.IsType<ContentResult>(await Controller(db).Head("@alice", CancellationToken.None));

        Assert.Equal("text/html; charset=utf-8", result.ContentType);
        Assert.Contains("<meta property=\"og:type\" content=\"profile\" />", result.Content);
    }

    [Fact]
    public async Task Previews_CarryTheServersBrandedName()
    {
        var db = NewDb();
        var post = AddPost(db, AddUser(db, "alice", "Alice"), caption: "Pier");
        await new Branding(db).SaveAsync(new BrandingEdit("Fox Photos", LandingModes.Default, null, null));
        var previews = Previews(db);

        var site = previews.Render(await previews.ForPathAsync(Request(), "/"), Request());
        Assert.Contains("<title>Fox Photos — gallery-first photography</title>", site);
        Assert.Contains("<meta name=\"application-name\" content=\"Fox Photos\" />", site);
        Assert.Contains("<meta property=\"og:site_name\" content=\"Fox Photos\" />", site);
        Assert.Contains("<meta property=\"og:title\" content=\"Fox Photos\" />", site);

        var photo = previews.Render(await previews.ForPathAsync(Request(), $"/photo/{post.Id}"), Request());
        Assert.Contains("<title>Alice (@alice@gallery.example) &#183; Fox Photos</title>", photo);
        Assert.DoesNotContain("Studiofed", photo);

        var oembed = await previews.OEmbedAsync(Request(), $"{Base}/photo/{post.Id}", null);
        Assert.Equal("Fox Photos", oembed!["provider_name"]);
    }

    [Fact]
    public async Task Previews_WithoutBranding_AreStudiofeds()
    {
        var db = NewDb();

        var html = Previews(db).Render(await Previews(db).ForPathAsync(Request(), "/"), Request());

        Assert.Contains("<title>Studiofed — gallery-first photography</title>", html);
        Assert.Contains("<meta name=\"application-name\" content=\"Studiofed\" />", html);
    }

    private static LinkPreviews Previews(AppDbContext db)
        => new(new PostgresImageRepository(db), new PostgresUserRepository(db), new Albums(db, Microsoft.Extensions.Options.Options.Create(new AlbumOptions())), new PublicUrls(Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = Base })), new Branding(db));

    private static LinkPreviewsController Controller(AppDbContext db)
    {
        var controller = new LinkPreviewsController(Previews(db)) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("gallery.example");
        return controller;
    }

    private static HttpRequest Request()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("gallery.example");
        return context.Request;
    }

    private static JsonElement Json(IActionResult result) => JsonSerializer.SerializeToElement(Assert.IsType<JsonResult>(result).Value);

    private static AppDbContext NewDb()
        => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static LocalUser AddUser(AppDbContext db, string username, string displayName = "")
    {
        var user = new LocalUser { Username = username, DisplayName = displayName };
        db.LocalUsers.Add(user);
        db.SaveChanges();
        return user;
    }

    private static Album AddAlbum(AppDbContext db, LocalUser owner, string title, string description, params ImagePost[] posts)
    {
        var album = new Album { OwnerId = owner.Id, Title = title, Description = description, Kind = AlbumKind.Manual };
        for (var i = 0; i < posts.Length; i++)
        {
            album.Items.Add(new AlbumItem { AlbumId = album.Id, PostId = posts[i].Id, Position = i });
        }

        db.Albums.Add(album);
        db.SaveChanges();
        return album;
    }

    private static ImagePost AddPost(
        AppDbContext db,
        LocalUser owner,
        string caption = "A caption",
        PostVisibility visibility = PostVisibility.Public,
        int? width = 1200,
        int? height = 800,
        string? alt = null)
    {
        var post = new ImagePost { OwnerId = owner.Id, Caption = caption, Visibility = visibility };
        post.Media.Add(new PostMedia { PostId = post.Id, Position = 0, ObjectKey = "k", ContentType = "image/jpeg", Width = width, Height = height, AltText = alt });
        db.ImagePosts.Add(post);
        db.SaveChanges();
        return post;
    }
}
