using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

public sealed class MastodonInstanceTests
{
    // ---- v2 ----

    [Fact]
    public async Task V2_DescribesTheServer_AsMastodonDoes()
    {
        var kit = new Kit();
        await kit.Branding.SaveAsync(new BrandingEdit("Fox Photos", LandingModes.Custom, "Hi", "Photos of foxes."));
        await kit.Policies.AddRuleAsync(new RuleEdit("Be kind", null));

        var json = await kit.V2();

        Assert.Equal("photos.example", json.GetProperty("domain").GetString());
        Assert.Equal("Fox Photos", json.GetProperty("title").GetString());
        Assert.Equal("3.5.3 (compatible; Studiofed 1.5.0)", json.GetProperty("version").GetString());
        Assert.Equal(InstanceController.SourceUrl, json.GetProperty("source_url").GetString());
        Assert.Equal("Photos of foxes.", json.GetProperty("description").GetString());
        Assert.Equal(1, json.GetProperty("usage").GetProperty("users").GetProperty("active_month").GetInt32());
        Assert.Equal("https://photos.example/apple-touch-icon.png", json.GetProperty("thumbnail").GetProperty("url").GetString());
        var icon = Assert.Single(json.GetProperty("icon").EnumerateArray());
        Assert.Equal(("https://photos.example/apple-touch-icon.png", "180x180"), (icon.GetProperty("src").GetString(), icon.GetProperty("size").GetString()));
        Assert.Equal(["en"], json.GetProperty("languages").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, json.GetProperty("api_versions").GetProperty("mastodon").GetInt32());

        var rule = Assert.Single(json.GetProperty("rules").EnumerateArray());
        Assert.Equal(("Be kind", ""), (rule.GetProperty("text").GetString(), rule.GetProperty("hint").GetString()));
        Assert.True(Guid.TryParse(rule.GetProperty("id").GetString(), out _));
    }

    [Fact]
    public async Task V2_Configuration_GivesStudiofedsLimits_AndOffForWhatItDoesntHave()
    {
        var kit = new Kit(posts: new PostOptions { MaxImagesPerPost = 6, MaxFileBytes = 12_000_000 });

        var config = (await kit.V2()).GetProperty("configuration");

        var urls = config.GetProperty("urls");
        Assert.Equal("wss://photos.example", urls.GetProperty("streaming").GetString());
        Assert.Equal(JsonValueKind.Null, urls.GetProperty("status").ValueKind);
        Assert.Equal("https://photos.example/about", urls.GetProperty("about").GetString());
        Assert.Equal("https://photos.example/privacy-policy", urls.GetProperty("privacy_policy").GetString());
        // No terms until an admin publishes some.
        Assert.Equal(JsonValueKind.Null, urls.GetProperty("terms_of_service").ValueKind);

        var statuses = config.GetProperty("statuses");
        Assert.Equal(PostLimits.MaxCaptionLength, statuses.GetProperty("max_characters").GetInt32());
        Assert.Equal(6, statuses.GetProperty("max_media_attachments").GetInt32());
        var media = config.GetProperty("media_attachments");
        Assert.Equal(["image/avif", "image/gif", "image/jpeg", "image/png", "image/webp"], media.GetProperty("supported_mime_types").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(12_000_000, media.GetProperty("image_size_limit").GetInt64());
        Assert.Equal(120_000_000, media.GetProperty("image_matrix_limit").GetInt64());
        Assert.Equal(PostLimits.MaxAltTextLength, media.GetProperty("description_limit").GetInt32());
        Assert.Equal(0, media.GetProperty("video_size_limit").GetInt32());
        Assert.Equal(0, config.GetProperty("polls").GetProperty("max_options").GetInt32());
        Assert.False(config.GetProperty("translation").GetProperty("enabled").GetBoolean());
        Assert.False(config.GetProperty("limited_federation").GetBoolean());
        Assert.Equal("", config.GetProperty("vapid").GetProperty("public_key").GetString());
    }

    [Fact]
    public async Task V2_LinksTheTerms_OncePublished_AndShowsTheLogo()
    {
        var kit = new Kit();
        await kit.Policies.SavePageAsync("terms-of-service", new PolicyPageEdit("# Terms"), "https://photos.example/terms-of-service");
        await kit.Branding.SetLogoKeyAsync("abc.logo.webp");

        var json = await kit.V2();

        Assert.Equal("https://photos.example/terms-of-service", json.GetProperty("configuration").GetProperty("urls").GetProperty("terms_of_service").GetString());
        Assert.Equal("https://photos.example/api/instance/logo/abc.logo.webp", json.GetProperty("thumbnail").GetProperty("url").GetString());
    }

    [Fact]
    public async Task V2_Contact_IsTheAdminsAccount_AsAMastodonAccount()
    {
        var kit = new Kit();
        var andy = await kit.AddUserAsync("Andy", u =>
        {
            u.DisplayName = "Andy N";
            u.Summary = "Runs this place.\nSay hi.";
            u.AutoApproveFollows = false;
            u.CreatedUtc = new DateTimeOffset(2026, 3, 4, 15, 16, 17, TimeSpan.Zero);
        });
        kit.Db.ImagePosts.AddRange(
            new ImagePost { OwnerId = andy.Id, CreatedUtc = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero) },
            new ImagePost { OwnerId = andy.Id, CreatedUtc = new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero) },
            // Private posts aren't counted, and don't date the last post.
            new ImagePost { OwnerId = andy.Id, Visibility = PostVisibility.Private, CreatedUtc = new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero) });
        await kit.Db.SaveChangesAsync();
        await kit.Branding.SaveAsync(new BrandingEdit("Fox Photos", LandingModes.Default, null, null, "andy", "admin@photos.example"));

        var contact = (await kit.V2()).GetProperty("contact");

        Assert.Equal("admin@photos.example", contact.GetProperty("email").GetString());
        var account = contact.GetProperty("account");
        Assert.Equal(andy.Id.ToString(), account.GetProperty("id").GetString());
        Assert.Equal("Andy", account.GetProperty("username").GetString());
        Assert.Equal("Andy", account.GetProperty("acct").GetString());
        Assert.Equal("https://photos.example/@Andy", account.GetProperty("url").GetString());
        Assert.Equal("https://photos.example/users/Andy", account.GetProperty("uri").GetString());
        Assert.Equal("Andy N", account.GetProperty("display_name").GetString());
        Assert.Equal("<p>Runs this place.<br>Say hi.</p>", account.GetProperty("note").GetString());
        Assert.True(account.GetProperty("locked").GetBoolean());
        Assert.Equal("2026-03-04T00:00:00.000Z", account.GetProperty("created_at").GetString());
        Assert.Equal("2026-12-02", account.GetProperty("last_status_at").GetString());
        Assert.Equal(2, account.GetProperty("statuses_count").GetInt32());
        Assert.Equal(0, account.GetProperty("followers_count").GetInt32());
        Assert.Equal(0, account.GetProperty("following_count").GetInt32());
        // Without an avatar or header, the server's icon stands in.
        Assert.Equal("https://photos.example/apple-touch-icon.png", account.GetProperty("avatar").GetString());
        Assert.Equal("https://photos.example/apple-touch-icon.png", account.GetProperty("header_static").GetString());
        Assert.Empty(account.GetProperty("fields").EnumerateArray());
        Assert.False(account.GetProperty("bot").GetBoolean());
    }

    [Fact]
    public async Task V2_Contact_UsesTheAccountsOwnPictures()
    {
        var kit = new Kit();
        await kit.AddUserAsync("andy", u => { u.IconUrl = "avatars/andy.webp"; u.ImageUrl = "https://cdn.example/banner.jpg"; });
        await kit.Branding.SaveAsync(new BrandingEdit("Fox Photos", LandingModes.Default, null, null, "andy", null));

        var account = (await kit.V2()).GetProperty("contact").GetProperty("account");

        Assert.StartsWith("https://photos.example/api/users/andy/avatar?v=", account.GetProperty("avatar").GetString());
        Assert.Equal("https://cdn.example/banner.jpg", account.GetProperty("header").GetString());
        Assert.Equal(JsonValueKind.Null, account.GetProperty("last_status_at").ValueKind);
    }

    [Fact]
    public async Task V2_WithoutAContact_HasAnEmptyEmail_AndANullAccount()
    {
        var contact = (await new Kit().V2()).GetProperty("contact");

        Assert.Equal("", contact.GetProperty("email").GetString());
        Assert.Equal(JsonValueKind.Null, contact.GetProperty("account").ValueKind);
    }

    [Fact]
    public async Task V2_Contact_WhoIsSuspendedLater_IsNull_ButTheEmailStays()
    {
        var kit = new Kit();
        var andy = await kit.AddUserAsync("andy");
        await kit.Branding.SaveAsync(new BrandingEdit("Fox Photos", LandingModes.Default, null, null, "andy", "admin@photos.example"));
        andy.SuspendedUtc = DateTimeOffset.UtcNow;
        await kit.Db.SaveChangesAsync();

        var contact = (await kit.V2()).GetProperty("contact");

        Assert.Equal("admin@photos.example", contact.GetProperty("email").GetString());
        Assert.Equal(JsonValueKind.Null, contact.GetProperty("account").ValueKind);
    }

    [Theory]
    [InlineData(RegistrationMode.Open, false, true, false, false)]
    [InlineData(RegistrationMode.Approval, false, true, true, false)]
    [InlineData(RegistrationMode.Approval, true, true, true, true)]
    [InlineData(RegistrationMode.Closed, true, false, false, false)]
    public async Task V2_Registrations_FollowTheSettings(RegistrationMode mode, bool requireReason, bool enabled, bool approval, bool reason)
    {
        var kit = new Kit(new RegistrationOptions { Mode = mode, RequireReason = requireReason });

        var registrations = (await kit.V2()).GetProperty("registrations");

        Assert.Equal(enabled, registrations.GetProperty("enabled").GetBoolean());
        Assert.Equal(approval, registrations.GetProperty("approval_required").GetBoolean());
        Assert.Equal(reason, registrations.GetProperty("reason_required").GetBoolean());
        Assert.Equal(JsonValueKind.Null, registrations.GetProperty("message").ValueKind);
        Assert.Equal(JsonValueKind.Null, registrations.GetProperty("url").ValueKind);
    }

    [Fact]
    public async Task V2_ClosedRegistrations_CarryTheClosedMessage_AsHtml()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Closed, ClosedMessage = "Invites only <3" });

        Assert.Equal("<p>Invites only &lt;3</p>", (await kit.V2()).GetProperty("registrations").GetProperty("message").GetString());
    }

    // ---- v1 ----

    [Fact]
    public async Task V1_DescribesTheServer_InTheOlderShape()
    {
        var kit = new Kit(new RegistrationOptions { Mode = RegistrationMode.Approval, Invites = InvitePolicy.Off });
        await kit.AddUserAsync("andy");
        kit.Db.RemoteActors.AddRange(
            new RemoteActor { Uri = "https://a.example/users/1", Username = "1", Domain = "a.example" },
            new RemoteActor { Uri = "https://a.example/users/2", Username = "2", Domain = "a.example" },
            new RemoteActor { Uri = "https://b.example/users/1", Username = "1", Domain = "b.example" });
        await kit.Db.SaveChangesAsync();
        await kit.Branding.SaveAsync(new BrandingEdit("Fox Photos", LandingModes.Custom, null, "Foxes & friends", "@andy", "admin@photos.example"));
        await kit.Policies.AddRuleAsync(new RuleEdit("Be kind", "Really."));

        var json = await kit.V1();

        Assert.Equal("photos.example", json.GetProperty("uri").GetString());
        Assert.Equal("Fox Photos", json.GetProperty("title").GetString());
        Assert.Equal("Foxes & friends", json.GetProperty("short_description").GetString());
        Assert.Equal("<p>Foxes &amp; friends</p>", json.GetProperty("description").GetString());
        Assert.Equal("admin@photos.example", json.GetProperty("email").GetString());
        Assert.Equal("3.5.3 (compatible; Studiofed 1.5.0)", json.GetProperty("version").GetString());
        Assert.Equal("wss://photos.example", json.GetProperty("urls").GetProperty("streaming_api").GetString());
        var stats = json.GetProperty("stats");
        Assert.Equal((1, 2, 2), (stats.GetProperty("user_count").GetInt32(), stats.GetProperty("status_count").GetInt32(), stats.GetProperty("domain_count").GetInt32()));
        Assert.Equal("https://photos.example/apple-touch-icon.png", json.GetProperty("thumbnail").GetString());
        Assert.True(json.GetProperty("registrations").GetBoolean());
        Assert.True(json.GetProperty("approval_required").GetBoolean());
        Assert.False(json.GetProperty("invites_enabled").GetBoolean());
        Assert.Equal(PostLimits.MaxCaptionLength, json.GetProperty("configuration").GetProperty("statuses").GetProperty("max_characters").GetInt32());
        Assert.Equal("andy", json.GetProperty("contact_account").GetProperty("acct").GetString());
        Assert.Equal("Really.", Assert.Single(json.GetProperty("rules").EnumerateArray()).GetProperty("hint").GetString());
    }

    [Fact]
    public async Task V1_WithoutAContact_HasAnEmptyEmail_AndANullAccount()
    {
        var json = await new Kit().V1();

        Assert.Equal("", json.GetProperty("email").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("contact_account").ValueKind);
        Assert.Equal("", json.GetProperty("description").GetString());
    }

    // ---- helpers ----

    private sealed class Kit
    {
        private readonly MastodonInstance _instance;
        private readonly InstanceController _controller;

        public Kit(RegistrationOptions? registration = null, PostOptions? posts = null)
        {
            Db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            Branding = new Branding(Db);
            Policies = new Policies(Db, null!, NullLogger<Policies>.Instance);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["APP_VERSION"] = "1.5.0" }).Build();
            var urls = new PublicUrls(Microsoft.Extensions.Options.Options.Create(new FederationOptions()));
            _instance = new MastodonInstance(
                Db, Branding, Policies, new StubStats(), new PostgresPublicProfiles(Db), new NoFollows(), urls, configuration,
                Microsoft.Extensions.Options.Options.Create(registration ?? new RegistrationOptions { Mode = RegistrationMode.Open }),
                Microsoft.Extensions.Options.Options.Create(posts ?? new PostOptions()));
            var http = new DefaultHttpContext();
            http.Request.Scheme = "https";
            http.Request.Host = new HostString("photos.example");
            _controller = new InstanceController(new StubStats(), configuration, urls) { ControllerContext = new ControllerContext { HttpContext = http } };
        }

        public AppDbContext Db { get; }
        public Branding Branding { get; }
        public Policies Policies { get; }

        public async Task<LocalUser> AddUserAsync(string username, Action<LocalUser>? configure = null)
        {
            var user = new LocalUser { Username = username };
            configure?.Invoke(user);
            Db.LocalUsers.Add(user);
            await Db.SaveChangesAsync();
            return user;
        }

        public async Task<JsonElement> V2() => Json(await _controller.MastodonV2(_instance, default));

        public async Task<JsonElement> V1() => Json(await _controller.MastodonV1(_instance, default));

        // As the API writes it: the property names are already Mastodon's.
        private static JsonElement Json(IActionResult result)
            => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    private sealed class StubStats : IInstanceStatsRepository
    {
        public Task<(int userCount, int postCount, int localCommentCount)> GetStatsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult((1, 2, 3));
    }
}
