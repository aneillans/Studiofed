using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;

namespace Studiofed.Web.Tests;

public sealed class ActivityPubServiceTests
{
    [Fact]
    public void BuildActor_IncludesCoreCollectionsAndPublicKey()
    {
        var service = new ActivityPubService();
        var context = BuildHttpContext();

        var payload = service.BuildActor(context.Request, new LocalUser
        {
            Username = "alice",
            DisplayName = "Alice",
            PublicKeyPem = "-----BEGIN PUBLIC KEY-----\n...\n-----END PUBLIC KEY-----"
        });
        var json = System.Text.Json.JsonSerializer.Serialize(payload);

        Assert.Contains("/users/alice/followers", json);
        Assert.Contains("/users/alice/outbox", json);
        Assert.Contains("publicKey", json);
    }

    [Fact]
    public void BuildActor_IncludesSharedInboxAndProfileMedia()
    {
        var service = new ActivityPubService();
        var context = BuildHttpContext();

        var payload = service.BuildActor(context.Request, new LocalUser
        {
            Username = "alice",
            DisplayName = "Alice",
            Summary = "Photographer",
            PublicKeyPem = "-----BEGIN PUBLIC KEY-----\n...\n-----END PUBLIC KEY-----",
            IconUrl = "https://gallery.example/media/alice-avatar.jpg",
            ImageUrl = "https://gallery.example/media/alice-banner.jpg"
        });
        var json = System.Text.Json.JsonSerializer.Serialize(payload);

        Assert.Contains("sharedInbox", json);
        Assert.Contains("/users/inbox", json);
        Assert.Contains("icon", json);
        Assert.Contains("image", json);
    }

    [Fact]
    public void BuildActor_PointsTheImageAtTheServedHeader_NotTheStorageKey()
    {
        var context = BuildHttpContext();

        var payload = new ActivityPubService().BuildActor(context.Request, new LocalUser
        {
            Username = "alice",
            PublicKeyPem = "key",
            ImageUrl = "abc.header.webp"
        });
        var image = System.Text.Json.JsonSerializer.SerializeToElement(payload).GetProperty("image").GetProperty("url").GetString();

        Assert.StartsWith("https://", image);
        Assert.Contains("/api/users/alice/header?v=", image);
        Assert.DoesNotContain("abc.header.webp", image);
    }

    [Fact]
    public void BuildWebFinger_IncludesAliases()
    {
        var service = new ActivityPubService();
        var context = BuildHttpContext();

        var payload = service.BuildWebFinger(context.Request, "alice");
        var json = System.Text.Json.JsonSerializer.Serialize(payload);

        Assert.Contains("aliases", json);
        Assert.Contains("/users/alice", json);
    }

    [Fact]
    public void BuildWebFinger_UsesConfiguredHandleDomain()
    {
        var service = new ActivityPubService(Microsoft.Extensions.Options.Options.Create(new FederationOptions
        {
            HandleDomain = "instance.name"
        }));
        var context = BuildHttpContext();

        var payload = service.BuildWebFinger(context.Request, "alice");
        var json = System.Text.Json.JsonSerializer.Serialize(payload);

        Assert.Contains("acct:alice@instance.name", json);
    }

    [Fact]
    public void BuildCreateActivity_UsesApiMediaEndpoint()
    {
        var service = new ActivityPubService();
        var context = BuildHttpContext();

        var post = new ImagePost
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Owner = new LocalUser { Username = "alice", WatermarkLicense = false },
            Caption = "hello",
            Media = [new PostMedia { ObjectKey = "2026/07/07/file.jpg", ContentType = "image/jpeg" }]
        };

        var payload = service.BuildCreateActivity(context.Request, post);
        var json = System.Text.Json.JsonSerializer.Serialize(payload);

        Assert.Contains("/api/media/11111111-1111-1111-1111-111111111111", json);
    }

    [Fact]
    public void BuildUpdateActorActivity_UsesUpdateTypeAndActorObject()
    {
        var service = new ActivityPubService();
        var context = BuildHttpContext();

        var payload = service.BuildUpdateActorActivity(context.Request, new LocalUser
        {
            Username = "alice",
            DisplayName = "Alice",
            IconUrl = "/api/media/object/images/profile-avatar.png"
        });
        var json = System.Text.Json.JsonSerializer.Serialize(payload);

        Assert.Contains("\"type\":\"Update\"", json);
        Assert.Contains("/users/alice", json);
        Assert.Contains("/api/users/alice/avatar", json);
        Assert.DoesNotContain("profile-avatar.png", json);
    }

    [Fact]
    public void BuildImageObject_IncludesAttachmentAndCounts()
    {
        var service = new ActivityPubService();
        var context = BuildHttpContext();

        var post = new ImagePost
        {
            Id = Guid.NewGuid(),
            Owner = new LocalUser { Username = "alice", WatermarkLicense = false },
            Caption = "A snowy mountain",
            CreatedUtc = DateTimeOffset.UtcNow,
            Media = [new PostMedia { AltText = "Snowy mountain at sunrise", ContentType = "image/jpeg", Width = 1920, Height = 1080, BlurHash = "LKO2?U%2Tw=^]-;c,1J5@[or[Q6." }]
        };

        var payload = service.BuildImageObject(context.Request, post, 3, 2, 0);
        var json = System.Text.Json.JsonSerializer.Serialize(payload);

        Assert.Contains("attachment", json);
        Assert.Contains("likesCount", json);
        Assert.Contains("sharesCount", json);
        Assert.Contains("repliesCount", json);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void BuildActor_LinksTheProfilePage_AndSaysWhetherFollowersNeedApproval(bool autoApprove, bool manuallyApproves)
    {
        var payload = new ActivityPubService().BuildActor(BuildHttpContext().Request, new LocalUser
        {
            Username = "alice",
            Summary = "Shoots <film>.\n\nBased in Leeds.",
            AutoApproveFollows = autoApprove
        });
        var root = System.Text.Json.JsonSerializer.SerializeToElement(payload);

        Assert.Equal("https://gallery.example/@alice", root.GetProperty("url").GetString());
        Assert.Equal("https://gallery.example/users/alice", root.GetProperty("id").GetString());
        Assert.Equal(manuallyApproves, root.GetProperty("manuallyApprovesFollowers").GetBoolean());
        Assert.Equal("<p>Shoots &lt;film&gt;.</p><p>Based in Leeds.</p>", root.GetProperty("summary").GetString());
    }

    [Fact]
    public void BuildWebFinger_LinksTheProfilePage()
    {
        var root = System.Text.Json.JsonSerializer.SerializeToElement(new ActivityPubService().BuildWebFinger(BuildHttpContext().Request, "alice"));

        var page = root.GetProperty("links").EnumerateArray().Single(l => l.GetProperty("rel").GetString() == "http://webfinger.net/rel/profile-page");
        Assert.Equal("text/html", page.GetProperty("type").GetString());
        Assert.Equal("https://gallery.example/@alice", page.GetProperty("href").GetString());
    }

    // Regression: the Note had no to/cc, only the Create around it. Iceshrimp reads the Note's own audience, so it took
    // every post as a direct message to nobody and kept it out of every timeline.
    [Theory]
    [InlineData(PostVisibility.Public, "https://www.w3.org/ns/activitystreams#Public", "https://gallery.example/users/alice/followers")]
    [InlineData(PostVisibility.Unlisted, "https://gallery.example/users/alice/followers", "https://www.w3.org/ns/activitystreams#Public")]
    [InlineData(PostVisibility.FollowersOnly, "https://gallery.example/users/alice/followers", null)]
    public void BuildImageObject_AndTheCreateAroundIt_CarryTheSameAudience(PostVisibility visibility, string to, string? cc)
    {
        var post = new ImagePost
        {
            Owner = new LocalUser { Username = "alice", WatermarkLicense = false },
            Caption = "hello",
            Visibility = visibility,
            Media = [new PostMedia { ObjectKey = "a", ContentType = "image/jpeg" }]
        };
        var service = new ActivityPubService();
        var request = BuildHttpContext().Request;

        var note = System.Text.Json.JsonSerializer.SerializeToElement(service.BuildImageObject(request, post, 0, 0, 0));
        var create = System.Text.Json.JsonSerializer.SerializeToElement(service.BuildCreateActivity(request, post));

        static string?[] Of(System.Text.Json.JsonElement e, string field) => [.. e.GetProperty(field).EnumerateArray().Select(x => x.GetString())];
        Assert.Equal([to], Of(note, "to"));
        Assert.Equal(cc is null ? [] : [cc], Of(note, "cc"));
        Assert.Equal(Of(create, "to"), Of(create.GetProperty("object"), "to"));
        Assert.Equal(Of(create, "cc"), Of(create.GetProperty("object"), "cc"));
    }

    [Fact]
    public void BuildImageObject_IsANote_WithEveryImageInOrder()
    {
        var post = new ImagePost
        {
            Id = Guid.NewGuid(),
            Owner = new LocalUser { Username = "alice", WatermarkLicense = false },
            Caption = "three shots",
            Media =
            [
                new PostMedia { Position = 2, ObjectKey = "c", ContentType = "image/png", AltText = "third" },
                new PostMedia { Position = 0, ObjectKey = "a", ContentType = "image/jpeg", AltText = "first", Width = 6016, Height = 4016 },
                new PostMedia { Position = 1, ObjectKey = "b", ContentType = "image/webp" }
            ]
        };

        var root = System.Text.Json.JsonSerializer.SerializeToElement(new ActivityPubService().BuildImageObject(BuildHttpContext().Request, post, 0, 0, 0));

        Assert.Equal("Note", root.GetProperty("type").GetString());
        Assert.False(root.TryGetProperty("name", out _));
        var attachments = root.GetProperty("attachment").EnumerateArray().ToList();
        Assert.Equal(["image/jpeg", "image/webp", "image/png"], attachments.Select(a => a.GetProperty("mediaType").GetString()));
        Assert.Equal(["first", null, "third"], attachments.Select(a => a.GetProperty("name").GetString()));
        Assert.Equal(6016, attachments[0].GetProperty("width").GetInt32());
        Assert.Equal(post.Ordered.Select(m => $"https://gallery.example/api/media/{post.Id}/{m.Id}"), attachments.Select(a => a.GetProperty("url").GetString()));
    }

    [Fact]
    public void BuildImageObject_LinksThePhotoPage_AndSendsTheCaptionAsHtml()
    {
        var post = new ImagePost { Id = Guid.NewGuid(), Owner = new LocalUser { Username = "alice", WatermarkLicense = false }, Caption = "Fish & chips\nby the sea", Media = [new PostMedia { ContentType = "image/jpeg" }] };

        var root = System.Text.Json.JsonSerializer.SerializeToElement(new ActivityPubService().BuildImageObject(BuildHttpContext().Request, post, 0, 0, 0));

        Assert.Equal($"https://gallery.example/photo/{post.Id}", root.GetProperty("url").GetString());
        Assert.Equal($"https://gallery.example/posts/{post.Id}", root.GetProperty("id").GetString());
        Assert.Equal("<p>Fish &amp; chips<br>by the sea</p>", root.GetProperty("content").GetString());
        Assert.Equal($"https://gallery.example/api/media/{post.Id}/{post.Cover!.Id}", root.GetProperty("attachment")[0].GetProperty("url").GetString());
    }

    // Regression: tags given beside the caption were only in the Note's tag list, so Iceshrimp neither showed nor
    // searched them.
    [Fact]
    public void BuildImageObject_AddsTagsTheCaptionLacks_AsHashtagsAfterIt()
    {
        var post = new ImagePost
        {
            Owner = new LocalUser { Username = "alice", WatermarkLicense = false },
            Caption = "Snowy walk #Fursuit\n\nSent using PostyFox",
            Tags = ["fursuit", "furry", "ukfur"],
            Media = [new PostMedia { ContentType = "image/jpeg" }]
        };

        var root = System.Text.Json.JsonSerializer.SerializeToElement(new ActivityPubService().BuildImageObject(BuildHttpContext().Request, post, 0, 0, 0));

        static string Link(string shown, string tag) => $"<a href=\"https://gallery.example/explore?tag={tag}\" class=\"mention hashtag\" rel=\"tag\">#<span>{shown}</span></a>";
        Assert.Equal(
            $"<p>Snowy walk {Link("Fursuit", "fursuit")}</p><p>Sent using PostyFox</p><p>{Link("furry", "furry")} {Link("ukfur", "ukfur")}</p>",
            root.GetProperty("content").GetString());
        Assert.Equal(3, root.GetProperty("tag").GetArrayLength());
    }

    [Theory]
    [InlineData("#a and #b", new[] { "a", "b" }, "<p>#a and #b</p>")]
    [InlineData("#A", new[] { "a" }, "<p>#A</p>")]
    [InlineData("#a", new[] { "a", "b" }, "<p>#a</p><p>#b</p>")]
    [InlineData("", new[] { "solo" }, "<p>#solo</p>")]
    [InlineData("plain", new string[0], "<p>plain</p>")]
    public void PostHtml_OnlyAddsTagsNotAlreadyWritten(string caption, string[] tags, string expected)
    {
        var html = ActivityPubText.PostHtml(caption, tags, t => t);
        Assert.Equal(expected, System.Text.RegularExpressions.Regex.Replace(html, "<a[^>]*>|</a>|</?span>", ""));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("   ", "")]
    [InlineData("one", "<p>one</p>")]
    [InlineData("a\r\nb", "<p>a<br>b</p>")]
    [InlineData("a\n \n\nb", "<p>a</p><p>b</p>")]
    [InlineData("<script>x</script>", "<p>&lt;script&gt;x&lt;/script&gt;</p>")]
    public void ActivityPubText_EscapesAndKeepsLineBreaks(string? text, string html)
    {
        Assert.Equal(html, ActivityPubText.ToHtml(text));
    }

    [Fact]
    public void BuildRejectFollowActivity_HasRejectType()
    {
        var service = new ActivityPubService();
        var context = BuildHttpContext();

        var payload = service.BuildRejectFollowActivity(
            context.Request,
            new LocalUser { Username = "alice" },
            "https://remote.example/users/bob",
            "https://remote.example/activities/follow-1");

        var json = System.Text.Json.JsonSerializer.Serialize(payload);
        Assert.Contains("\"type\":\"Reject\"", json);
        Assert.Contains("follow-1", json);
    }

    [Fact]
    public void BuildUndoActivity_HasUndoType()
    {
        var service = new ActivityPubService();
        var context = BuildHttpContext();

        var payload = service.BuildUndoActivity(context.Request, "alice", new { type = "Accept", id = "accept:1" });

        var json = System.Text.Json.JsonSerializer.Serialize(payload);
        Assert.Contains("\"type\":\"Undo\"", json);
        Assert.Contains("accept:1", json);
    }

    private static DefaultHttpContext BuildHttpContext()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("gallery.example");
        return context;
    }
}

