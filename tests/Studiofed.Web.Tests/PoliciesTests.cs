using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace Studiofed.Web.Tests;

public sealed class PoliciesTests
{
    // ---- rules ----

    [Fact]
    public async Task Rules_AreListedInOrder_AndCanBeEditedReorderedAndRemoved()
    {
        var kit = new Kit();
        var (first, _) = await kit.Policies.AddRuleAsync(new RuleEdit(" Be kind ", " No harassment. "));
        var (second, _) = await kit.Policies.AddRuleAsync(new RuleEdit("Post your own photos", null));

        Assert.Equal(["Be kind", "Post your own photos"], (await kit.Policies.ListRulesAsync()).Select(x => x.Text));
        Assert.Equal("No harassment.", (await kit.Policies.ListRulesAsync())[0].Hint);

        await kit.Policies.UpdateRuleAsync(second!.Id, new RuleEdit("Only post your own photos", "  "));
        Assert.Null(await kit.Policies.ReorderRulesAsync([second.Id, first!.Id]));
        var reordered = await kit.Policies.ListRulesAsync();
        Assert.Equal(["Only post your own photos", "Be kind"], reordered.Select(x => x.Text));
        Assert.Null(reordered[0].Hint);

        Assert.True(await kit.Policies.DeleteRuleAsync(first.Id));
        Assert.False(await kit.Policies.DeleteRuleAsync(first.Id));
        Assert.Single(await kit.Policies.ListRulesAsync());
    }

    [Theory]
    [InlineData("", null, "A rule needs some text.")]
    [InlineData("   ", null, "A rule needs some text.")]
    [InlineData("x", "long", null)]
    public void Rules_AreValidated(string text, string? hint, string? error)
        => Assert.Equal(error, Policies.Validate(new RuleEdit(text, hint)));

    [Fact]
    public async Task Rules_HaveMastodonsLengthLimits_AndAreCapped()
    {
        var kit = new Kit();

        Assert.NotNull(Policies.Validate(new RuleEdit(new string('x', PolicyLimits.MaxRuleTextLength + 1), null)));
        Assert.NotNull(Policies.Validate(new RuleEdit("x", new string('x', PolicyLimits.MaxRuleHintLength + 1))));
        for (var i = 0; i < PolicyLimits.MaxRules; i++)
        {
            await kit.Policies.AddRuleAsync(new RuleEdit($"Rule {i}", null));
        }

        var (rule, error) = await kit.Policies.AddRuleAsync(new RuleEdit("One too many", null));
        Assert.Null(rule);
        Assert.Equal($"There can be at most {PolicyLimits.MaxRules} rules.", error);
    }

    [Fact]
    public async Task Reorder_RefusesAListThatIsntEveryRuleOnce()
    {
        var kit = new Kit();
        var (a, _) = await kit.Policies.AddRuleAsync(new RuleEdit("A", null));
        var (b, _) = await kit.Policies.AddRuleAsync(new RuleEdit("B", null));

        Assert.NotNull(await kit.Policies.ReorderRulesAsync([a!.Id]));
        Assert.NotNull(await kit.Policies.ReorderRulesAsync([a.Id, a.Id]));
        Assert.NotNull(await kit.Policies.ReorderRulesAsync([a.Id, Guid.NewGuid()]));
        Assert.Equal(["A", "B"], (await kit.Policies.ListRulesAsync()).Select(x => x.Text));
        Assert.NotNull(b);
    }

    // ---- pages ----

    [Fact]
    public async Task PrivacyPolicy_DefaultsToTheBuiltInOne_UntilAnAdminSavesOne()
    {
        var kit = new Kit();

        var builtIn = await kit.Policies.GetPageAsync(PolicyPages.PrivacyPolicy, "photos.example");
        var (saved, error) = await kit.Policies.SavePageAsync(PolicyPages.PrivacyPolicy, new PolicyPageEdit("## Ours\n\nShort."), "https://photos.example/privacy-policy");

        Assert.False(builtIn.Published);
        Assert.Contains("photos.example is part of the fediverse", builtIn.Markdown);
        Assert.DoesNotContain("{domain}", builtIn.Markdown);
        Assert.Contains("<h2", builtIn.Html);
        Assert.Null(error);
        Assert.True(saved!.Published);
        Assert.Equal("<h2 id=\"ours\">Ours</h2>\n<p>Short.</p>\n", (await kit.Policies.GetPageAsync(PolicyPages.PrivacyPolicy, "photos.example")).Html);
    }

    [Fact]
    public async Task Terms_AreEmptyUntilWritten()
    {
        var page = await new Kit().Policies.GetPageAsync(PolicyPages.TermsOfService, "photos.example");

        Assert.False(page.Published);
        Assert.Equal(("", "", "Terms of Service"), (page.Markdown, page.Html, page.Title));
    }

    [Fact]
    public async Task ANotice_WaitsForRoomInTheQueue_AndLeavesNobodyOut()
    {
        var kit = new Kit();
        kit.Db.LocalUsers.AddRange(
            new LocalUser { Username = "alice", Email = "alice@example.com" },
            new LocalUser { Username = "bob", Email = "bob@example.com" });
        await kit.Db.SaveChangesAsync();
        kit.Email.PolicyRefusals = 500;

        await kit.Policies.SavePageAsync(PolicyPages.TermsOfService, new PolicyPageEdit("Be nice.", NotifyUsers: true), "https://photos.example/terms-of-service");
        for (var i = 0; i < 200 && kit.Email.PolicyNotices.Count < 2; i++)
        {
            await Task.Delay(20);
        }

        Assert.Equal(["alice@example.com", "bob@example.com"], kit.Email.PolicyNotices.Select(x => x.Email).Order());
    }

    [Fact]
    public async Task Terms_KeepTheirEffectiveDateAndChangelog_AndCanEmailEveryAccount()
    {
        var kit = new Kit();
        kit.Db.LocalUsers.AddRange(
            new LocalUser { Username = "alice", Email = "alice@example.com" },
            new LocalUser { Username = "bob", Email = null },
            new LocalUser { Username = "moved", Email = "moved@example.com", MovedToUri = "https://elsewhere.example/users/moved" });
        await kit.Db.SaveChangesAsync();

        var (page, error) = await kit.Policies.SavePageAsync(
            PolicyPages.TermsOfService,
            new PolicyPageEdit("Be nice.", new DateOnly(2027, 1, 1), "Added a rule about being nice.", NotifyUsers: true),
            "https://photos.example/terms-of-service");

        Assert.Null(error);
        Assert.Equal((new DateOnly(2027, 1, 1), "Added a rule about being nice."), (page!.EffectiveDate, page.Changelog));
        Assert.NotNull(page.NotifiedUtc);
        for (var i = 0; i < 100 && kit.Email.PolicyNotices.Count == 0; i++)
        {
            await Task.Delay(20);
        }

        Assert.Equal([("alice@example.com", "Terms of Service")], kit.Email.PolicyNotices);
    }

    [Fact]
    public void OnlyTheTerms_HaveAnEffectiveDateChangelogOrNotice()
    {
        Assert.NotNull(Policies.Validate(PolicyPages.PrivacyPolicy, new PolicyPageEdit("x", NotifyUsers: true)));
        Assert.NotNull(Policies.Validate(PolicyPages.PrivacyPolicy, new PolicyPageEdit("x", new DateOnly(2027, 1, 1))));
        Assert.Null(Policies.Validate(PolicyPages.TermsOfService, new PolicyPageEdit("x", new DateOnly(2027, 1, 1), "y", true)));
        Assert.NotNull(Policies.Validate("unknown", new PolicyPageEdit("x")));
        Assert.Null(Policies.Validate(PolicyPages.About, new PolicyPageEdit("x")));
        Assert.NotNull(Policies.Validate(PolicyPages.About, new PolicyPageEdit("x", NotifyUsers: true)));
        Assert.NotNull(Policies.Validate(PolicyPages.TermsOfService, new PolicyPageEdit(null)));
        Assert.NotNull(Policies.Validate(PolicyPages.TermsOfService, new PolicyPageEdit(new string('x', PolicyLimits.MaxPageLength + 1))));
    }

    // ---- rendering ----

    [Fact]
    public void Markdown_ShowsHtmlAsText_AndDropsScriptLinks()
    {
        var html = PolicyMarkdown.ToHtml("<script>alert(1)</script>\n\n[ok](https://example.com) [mail](mailto:a@example.com) [bad](javascript:alert(1)) [rel](/rules) [away](//evil.example)");

        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("href=\"https://example.com\"", html);
        Assert.Contains("href=\"mailto:a@example.com\"", html);
        Assert.Contains("href=\"/rules\"", html);
        Assert.DoesNotContain("javascript:", html);
        Assert.DoesNotContain("//evil.example", html);
    }

    // ---- controllers ----

    [Fact]
    public async Task PublicEndpoints_NeedNoSignIn_AndOpsEndpointsDo()
    {
        var kit = new Kit();
        await kit.Policies.AddRuleAsync(new RuleEdit("Be kind", null));
        var urls = new PublicUrls(MsOptions.Create(new FederationOptions { PublicBaseUrl = "https://photos.example" }));
        var open = new PoliciesController(kit.Policies, urls) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
        var ops = new OpsPoliciesController(new DenyOps(), kit.Policies, urls) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };

        var rules = Assert.IsType<OkObjectResult>(await open.Rules(CancellationToken.None));
        var page = Assert.IsType<OkObjectResult>(await open.Page(PolicyPages.PrivacyPolicy, CancellationToken.None));

        Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<RuleView>>(rules.Value));
        Assert.Contains("photos.example", Assert.IsType<PolicyPageView>(page.Value).Markdown);
        Assert.IsType<UnauthorizedResult>(await ops.AddRule(new RuleEdit("x", null), CancellationToken.None));
        Assert.IsType<UnauthorizedResult>(await ops.SavePage(PolicyPages.TermsOfService, new PolicyPageEdit("x"), CancellationToken.None));
    }

    private sealed class DenyOps : IOpsAuthService
    {
        public Task<bool> IsAuthorizedAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> IsStaffAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class Kit
    {
        public Kit()
        {
            var name = Guid.NewGuid().ToString();
            var services = new ServiceCollection();
            services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(name));
            services.AddSingleton<IEmailNotificationService>(Email);
            var provider = services.BuildServiceProvider();
            Db = provider.CreateScope().ServiceProvider.GetRequiredService<AppDbContext>();
            Policies = new Policies(Db, provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<Policies>.Instance) { QueueWait = TimeSpan.Zero };
        }

        public AppDbContext Db { get; }
        public SignUpEmail Email { get; } = new();
        public Policies Policies { get; }
    }
}
