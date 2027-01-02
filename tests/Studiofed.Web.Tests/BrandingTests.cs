using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

public sealed class BrandingTests
{
    // ---- settings ----

    [Fact]
    public async Task NothingSet_ShowsStudiofedsOwnBranding()
    {
        var branding = new Branding(NewDb());

        Assert.Equal(new BrandingView("Studiofed", null, LandingModes.Default, null, null), await branding.GetAsync());
        Assert.Equal("Studiofed", await branding.NameAsync());
    }

    [Fact]
    public async Task Save_StoresTrimmedValues_AndBlanksPutBackTheDefaults()
    {
        var db = NewDb();
        var branding = new Branding(db);

        var (saved, error) = await branding.SaveAsync(new BrandingEdit("  Fox Photos ", LandingModes.Custom, " Hello ", " Our photos.\nAll of them. "));
        Assert.Null(error);
        Assert.Equal(new BrandingView("Fox Photos", null, LandingModes.Custom, "Hello", "Our photos.\nAll of them."), saved);
        Assert.Equal(saved, await new Branding(db).GetAsync());

        (saved, error) = await branding.SaveAsync(new BrandingEdit(" ", LandingModes.Wall, "", null));
        Assert.Null(error);
        Assert.Equal(new BrandingView("Studiofed", null, LandingModes.Wall, null, null), saved);
        Assert.Equal(["branding.landing"], await db.InstanceSettings.Select(x => x.Key).ToListAsync());
    }

    [Fact]
    public async Task Save_RefusesAnInvalidEdit_AndChangesNothing()
    {
        var db = NewDb();
        var branding = new Branding(db);

        var (saved, error) = await branding.SaveAsync(new BrandingEdit("Fox Photos", "carousel", null, null));

        Assert.Null(saved);
        Assert.Equal("The home page must be default, custom or wall.", error);
        Assert.Empty(await db.InstanceSettings.ToListAsync());
    }

    [Theory]
    [InlineData(51, "default", 0, 0, "The name can be at most 50 characters.")]
    [InlineData(50, "default", 0, 0, null)]
    [InlineData(1, null, 0, 0, "The home page must be default, custom or wall.")]
    [InlineData(1, "Custom", 0, 0, "The home page must be default, custom or wall.")]
    [InlineData(1, "custom", 0, 0, "A custom intro needs a headline or some text.")]
    [InlineData(1, "custom", 1, 0, null)]
    [InlineData(1, "custom", 0, 1, null)]
    [InlineData(1, "custom", 201, 1, "The headline can be at most 200 characters.")]
    [InlineData(1, "custom", 1, 2001, "The intro text can be at most 2000 characters.")]
    [InlineData(1, "custom", 200, 2000, null)]
    [InlineData(0, "wall", 0, 0, null)]
    public void Edits_AreValidated(int name, string? landing, int headline, int text, string? error)
        => Assert.Equal(error, Branding.Validate(new BrandingEdit(new string('n', name), landing, new string('h', headline), new string('t', text))));

    [Fact]
    public async Task Save_StoresTheContact_AsTheAccountSpellsIt_AndBlanksClearIt()
    {
        var db = NewDb();
        db.LocalUsers.Add(new LocalUser { Username = "Andy" });
        await db.SaveChangesAsync();
        var branding = new Branding(db);

        var (saved, error) = await branding.SaveAsync(new BrandingEdit("Fox Photos", LandingModes.Default, null, null, " @andy ", " admin@example.com "));

        Assert.Null(error);
        Assert.Equal(("Andy", "admin@example.com"), (saved!.ContactUsername, saved.ContactEmail));
        Assert.Equal(saved, await new Branding(db).GetAsync());

        (saved, error) = await branding.SaveAsync(new BrandingEdit("Fox Photos", LandingModes.Default, null, null, " ", ""));

        Assert.Null(error);
        Assert.Equal((null, null), (saved!.ContactUsername, saved.ContactEmail));
        Assert.DoesNotContain(await db.InstanceSettings.Select(x => x.Key).ToListAsync(), k => k.StartsWith("branding.contact", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("nobody")]
    [InlineData("suspended")]
    [InlineData("deleted")]
    public async Task Save_RefusesAContactWhoIsntAnActiveAccountHere_AndChangesNothing(string username)
    {
        var db = NewDb();
        db.LocalUsers.AddRange(
            new LocalUser { Username = "suspended", SuspendedUtc = DateTimeOffset.UtcNow },
            new LocalUser { Username = "deleted", DeletedUtc = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        var (saved, error) = await new Branding(db).SaveAsync(new BrandingEdit("Fox Photos", LandingModes.Default, null, null, username, "admin@example.com"));

        Assert.Null(saved);
        Assert.Equal($"There's no account here called @{username}.", error);
        Assert.Empty(await db.InstanceSettings.ToListAsync());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData("admin@example.com", null)]
    [InlineData(" admin@example.com ", null)]
    [InlineData("admin", "The contact email isn't a valid address.")]
    [InlineData("Admin <admin@example.com>", "The contact email isn't a valid address.")]
    [InlineData("a@b.c, d@e.f", "The contact email isn't a valid address.")]
    public void ContactEmail_IsValidated(string? email, string? error)
        => Assert.Equal(error, Branding.Validate(new BrandingEdit("Fox Photos", LandingModes.Default, null, null, null, email)));

    [Fact]
    public void ContactEmail_CanBeAtMost254Characters()
    {
        string Email(int length) => new string('a', length - "@example.com".Length) + "@example.com";

        Assert.Null(Branding.Validate(new BrandingEdit("Fox Photos", LandingModes.Default, null, null, null, Email(254))));
        Assert.Equal("The contact email isn't a valid address.", Branding.Validate(new BrandingEdit("Fox Photos", LandingModes.Default, null, null, null, Email(255))));
    }

    [Fact]
    public async Task AnUnknownStoredLanding_ShowsTheDefault()
    {
        var db = NewDb();
        db.InstanceSettings.Add(new InstanceSetting { Key = InstanceSettingKeys.BrandingLanding, Value = "carousel" });
        await db.SaveChangesAsync();

        Assert.Equal(LandingModes.Default, (await new Branding(db).GetAsync()).Landing);
    }

    // ---- admin endpoints ----

    [Fact]
    public async Task OpsEndpoints_NeedAnAdmin()
    {
        var kit = new Kit(authorized: false);

        Assert.IsType<UnauthorizedResult>(await kit.Ops.Save(new BrandingEdit("Fox Photos", LandingModes.Default, null, null), default));
        Assert.IsType<UnauthorizedResult>(await kit.Ops.UploadLogo(Upload("image/png"), default));
        Assert.IsType<UnauthorizedResult>(await kit.Ops.RemoveLogo(default));
        Assert.Equal("Studiofed", await kit.Branding.NameAsync());
        Assert.Empty(kit.Storage.Objects);
    }

    [Fact]
    public async Task Save_ReturnsTheBranding_OrTheProblem()
    {
        var kit = new Kit();

        var ok = Assert.IsType<OkObjectResult>(await kit.Ops.Save(new BrandingEdit("Fox Photos", LandingModes.Default, null, null), default));
        Assert.Equal("Fox Photos", Assert.IsType<BrandingView>(ok.Value).Name);
        Assert.IsType<BadRequestObjectResult>(await kit.Ops.Save(new BrandingEdit("Fox Photos", "carousel", null, null), default));
        Assert.IsType<BadRequestObjectResult>(await kit.Ops.Save(new BrandingEdit("Fox Photos", LandingModes.Default, null, null, "nobody"), default));
    }

    [Fact]
    public async Task UploadLogo_StoresAWebPRendition_AndReplacesTheLastOne()
    {
        var kit = new Kit();

        var first = Assert.IsType<BrandingView>(Assert.IsType<OkObjectResult>(await kit.Ops.UploadLogo(Upload("image/png"), default)).Value);
        var firstKey = Assert.Single(kit.Storage.Objects.Keys);
        Assert.EndsWith(".logo.webp", firstKey);
        Assert.Equal($"/api/instance/logo/{firstKey}", first.LogoUrl);
        Assert.Equal(("rendition:512", "image/webp"), (System.Text.Encoding.UTF8.GetString(kit.Storage.Objects[firstKey].Content), kit.Storage.Objects[firstKey].ContentType));

        var second = Assert.IsType<BrandingView>(Assert.IsType<OkObjectResult>(await kit.Ops.UploadLogo(Upload("image/jpeg"), default)).Value);
        var secondKey = Assert.Single(kit.Storage.Objects.Keys);
        Assert.NotEqual(firstKey, secondKey);
        Assert.Equal($"/api/instance/logo/{secondKey}", second.LogoUrl);
    }

    [Theory]
    [InlineData("image/svg+xml", true)]
    [InlineData("text/html", false)]
    public async Task UploadLogo_RefusesWhatIsntAnImageItCanRead(string contentType, bool looksLikeAnImage)
    {
        var kit = new Kit(new FakeImageProcessor { Undecodable = looksLikeAnImage });

        var result = Assert.IsType<BadRequestObjectResult>(await kit.Ops.UploadLogo(Upload(contentType), default));

        Assert.Contains("must be an image", System.Text.Json.JsonSerializer.Serialize(result.Value));
        Assert.Empty(kit.Storage.Objects);
        Assert.Null((await kit.Branding.GetAsync()).LogoUrl);
    }

    [Fact]
    public async Task RemoveLogo_DeletesIt_AndGoesBackToTheBuiltInMark()
    {
        var kit = new Kit();
        await kit.Ops.UploadLogo(Upload("image/png"), default);

        var removed = Assert.IsType<BrandingView>(Assert.IsType<OkObjectResult>(await kit.Ops.RemoveLogo(default)).Value);

        Assert.Null(removed.LogoUrl);
        Assert.Empty(kit.Storage.Objects);
        Assert.IsType<OkObjectResult>(await kit.Ops.RemoveLogo(default));
    }

    // ---- public endpoints ----

    [Fact]
    public async Task Get_IsTheCurrentBranding()
    {
        var kit = new Kit();
        await kit.Branding.SaveAsync(new BrandingEdit("Fox Photos", LandingModes.Wall, null, null));

        var ok = Assert.IsType<OkObjectResult>(await kit.Public.Get(default));

        Assert.Equal(new BrandingView("Fox Photos", null, LandingModes.Wall, null, null), ok.Value);
    }

    [Fact]
    public async Task Get_IncludesTheContact()
    {
        var kit = new Kit();
        kit.Db.LocalUsers.Add(new LocalUser { Username = "andy" });
        await kit.Db.SaveChangesAsync();
        await kit.Branding.SaveAsync(new BrandingEdit("Fox Photos", LandingModes.Default, null, null, "andy", "admin@example.com"));

        var ok = Assert.IsType<OkObjectResult>(await kit.Public.Get(default));

        Assert.Equal(new BrandingView("Fox Photos", null, LandingModes.Default, null, null, "andy", "admin@example.com"), ok.Value);
    }

    [Fact]
    public async Task Logo_ServesOnlyTheCurrentLogo_ForAYear()
    {
        var kit = new Kit();
        Assert.IsType<NotFoundResult>(await kit.Public.Logo("none.logo.webp", default));

        await kit.Ops.UploadLogo(Upload("image/png"), default);
        var key = Assert.Single(kit.Storage.Objects.Keys);
        // Any other stored object (a private photo, say) isn't served from here.
        await kit.Storage.SaveObjectAsync("private.jpg", [1, 2, 3], "image/jpeg");

        var file = Assert.IsType<FileStreamResult>(await kit.Public.Logo(key, default));
        Assert.Equal("image/webp", file.ContentType);
        Assert.Equal("public, max-age=31536000, immutable", kit.Public.Response.Headers.CacheControl.ToString());
        Assert.IsType<NotFoundResult>(await kit.Public.Logo("private.jpg", default));
    }

    // ---- helpers ----

    private static AppDbContext NewDb()
        => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static IFormFile Upload(string contentType)
    {
        var bytes = new byte[] { 1, 2, 3, 4 };
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", "logo") { Headers = new HeaderDictionary(), ContentType = contentType };
    }

    private sealed class Kit
    {
        public Kit(FakeImageProcessor? processor = null, bool authorized = true)
        {
            Branding = new Branding(Db);
            Ops = new OpsBrandingController(new FixedOps(authorized), Branding, Storage, NullLogger<OpsBrandingController>.Instance, processor ?? new FakeImageProcessor())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            Public = new BrandingController(Branding, Storage) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        }

        public AppDbContext Db { get; } = NewDb();
        public Branding Branding { get; }
        public InMemoryMediaStorage Storage { get; } = new();
        public OpsBrandingController Ops { get; }
        public BrandingController Public { get; }
    }

    private sealed class FixedOps(bool authorized) : IOpsAuthService
    {
        public Task<bool> IsAuthorizedAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(authorized);
        public Task<bool> IsStaffAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(authorized);
    }
}
