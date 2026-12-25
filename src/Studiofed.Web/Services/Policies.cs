using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public sealed record RuleView(Guid Id, string Text, string? Hint);

/// <summary>A policy page as shown: <c>Published</c> is false while it's the built-in default or not written yet.</summary>
public sealed record PolicyPageView(
    string Slug,
    string Title,
    string Markdown,
    string Html,
    bool Published,
    DateTimeOffset? UpdatedUtc,
    DateOnly? EffectiveDate,
    string? Changelog,
    DateTimeOffset? NotifiedUtc);

public sealed record RuleEdit(string? Text, string? Hint);
public sealed record PolicyPageEdit(string? Markdown, DateOnly? EffectiveDate = null, string? Changelog = null, bool NotifyUsers = false);

/// <summary>
/// Server rules, privacy policy and terms of service, following Mastodon: admins write them, everyone can read them,
/// and people agree to them when they sign up. Changes to the terms can be emailed to every account.
/// </summary>
public sealed class Policies(AppDbContext db, IEmailNotificationService email, ILogger<Policies> logger)
{
    public async Task<IReadOnlyList<RuleView>> ListRulesAsync(CancellationToken cancellationToken = default)
        => await db.ServerRules
            .AsNoTracking()
            .OrderBy(x => x.Position).ThenBy(x => x.CreatedUtc)
            .Select(x => new RuleView(x.Id, x.Text, x.Hint))
            .ToListAsync(cancellationToken);

    public static string? Validate(RuleEdit edit)
    {
        var text = edit.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return "A rule needs some text.";
        }

        if (text.Length > PolicyLimits.MaxRuleTextLength)
        {
            return $"A rule can be at most {PolicyLimits.MaxRuleTextLength} characters.";
        }

        return edit.Hint?.Trim().Length > PolicyLimits.MaxRuleHintLength
            ? $"A rule's explanation can be at most {PolicyLimits.MaxRuleHintLength} characters."
            : null;
    }

    /// <summary>Adds a rule at the end. Returns an error, or the new rule.</summary>
    public async Task<(RuleView? Rule, string? Error)> AddRuleAsync(RuleEdit edit, CancellationToken cancellationToken = default)
    {
        if (Validate(edit) is { } error)
        {
            return (null, error);
        }

        if (await db.ServerRules.CountAsync(cancellationToken) >= PolicyLimits.MaxRules)
        {
            return (null, $"There can be at most {PolicyLimits.MaxRules} rules.");
        }

        var position = await db.ServerRules.Select(x => (int?)x.Position).MaxAsync(cancellationToken) ?? -1;
        var rule = new ServerRule { Text = edit.Text!.Trim(), Hint = Blank(edit.Hint), Position = position + 1 };
        db.ServerRules.Add(rule);
        await db.SaveChangesAsync(cancellationToken);
        return (new RuleView(rule.Id, rule.Text, rule.Hint), null);
    }

    /// <summary>Null when there's no such rule.</summary>
    public async Task<(RuleView? Rule, string? Error)> UpdateRuleAsync(Guid id, RuleEdit edit, CancellationToken cancellationToken = default)
    {
        if (Validate(edit) is { } error)
        {
            return (null, error);
        }

        var rule = await db.ServerRules.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (rule is null)
        {
            return (null, null);
        }

        rule.Text = edit.Text!.Trim();
        rule.Hint = Blank(edit.Hint);
        rule.UpdatedUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return (new RuleView(rule.Id, rule.Text, rule.Hint), null);
    }

    public async Task<bool> DeleteRuleAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var rule = await db.ServerRules.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (rule is null)
        {
            return false;
        }

        db.ServerRules.Remove(rule);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>Puts the rules in the given order. The ids must be exactly the current rules.</summary>
    public async Task<string?> ReorderRulesAsync(IReadOnlyList<Guid> ids, CancellationToken cancellationToken = default)
    {
        var rules = await db.ServerRules.ToListAsync(cancellationToken);
        if (ids.Count != rules.Count || ids.Distinct().Count() != ids.Count || rules.Any(r => !ids.Contains(r.Id)))
        {
            return "Give every rule exactly once.";
        }

        var order = ids.Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index);
        foreach (var rule in rules)
        {
            rule.Position = order[rule.Id];
        }

        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>The page, or the built-in default privacy policy (unpublished) when none has been saved.</summary>
    public async Task<PolicyPageView> GetPageAsync(string slug, string domain, CancellationToken cancellationToken = default)
    {
        var page = await db.PolicyPages.AsNoTracking().FirstOrDefaultAsync(x => x.Slug == slug, cancellationToken);
        if (page is not null)
        {
            return View(page);
        }

        var markdown = slug == PolicyPages.PrivacyPolicy ? DefaultPrivacyPolicy.For(domain) : string.Empty;
        return new PolicyPageView(slug, Title(slug), markdown, markdown.Length == 0 ? string.Empty : PolicyMarkdown.ToHtml(markdown), false, null, null, null, null);
    }

    public static string? Validate(string slug, PolicyPageEdit edit)
    {
        if (!PolicyPages.IsKnown(slug))
        {
            return "Unknown page.";
        }

        if (edit.Markdown is null || edit.Markdown.Length > PolicyLimits.MaxPageLength)
        {
            return $"The page needs text of at most {PolicyLimits.MaxPageLength} characters.";
        }

        if (edit.Changelog?.Length > PolicyLimits.MaxChangelogLength)
        {
            return $"The summary of changes can be at most {PolicyLimits.MaxChangelogLength} characters.";
        }

        return slug != PolicyPages.TermsOfService && (edit.EffectiveDate is not null || !string.IsNullOrWhiteSpace(edit.Changelog) || edit.NotifyUsers)
            ? "Only the terms of service have an effective date, a summary of changes and a notice to users."
            : null;
    }

    /// <summary>Saves the page; for the terms, with <c>NotifyUsers</c>, emails every account with an address.</summary>
    public async Task<(PolicyPageView? Page, string? Error)> SavePageAsync(string slug, PolicyPageEdit edit, string pageUrl, CancellationToken cancellationToken = default)
    {
        if (Validate(slug, edit) is { } error)
        {
            return (null, error);
        }

        var page = await db.PolicyPages.FirstOrDefaultAsync(x => x.Slug == slug, cancellationToken);
        if (page is null)
        {
            page = new PolicyPage { Slug = slug };
            db.PolicyPages.Add(page);
        }

        page.Markdown = edit.Markdown!.Trim();
        page.EffectiveDate = edit.EffectiveDate;
        page.Changelog = Blank(edit.Changelog);
        page.UpdatedUtc = DateTimeOffset.UtcNow;
        if (edit.NotifyUsers)
        {
            page.NotifiedUtc = page.UpdatedUtc;
            await NotifyAsync(Title(slug), page, pageUrl, cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
        return (View(page), null);
    }

    // Queued with the page, so everyone with an address hears of it or, if the page isn't saved, nobody does.
    private async Task NotifyAsync(string title, PolicyPage page, string pageUrl, CancellationToken cancellationToken)
    {
        var recipients = await db.LocalUsers
            .AsNoTracking()
            .Where(x => x.Email != null && x.Email != "" && x.MovedToUri == null)
            .Select(x => new { x.Email, x.Username })
            .ToListAsync(cancellationToken);
        foreach (var recipient in recipients)
        {
            await email.QueuePolicyChangeAsync(recipient.Email!, recipient.Username, title, page.EffectiveDate, page.Changelog, pageUrl, cancellationToken);
        }

        logger.LogInformation("Queued the {Title} notice to {Total} accounts.", title, recipients.Count);
    }

    public static string Title(string slug) => slug switch
    {
        PolicyPages.TermsOfService => "Terms of Service",
        PolicyPages.About => "About",
        _ => "Privacy Policy"
    };

    private static PolicyPageView View(PolicyPage page) => new(
        page.Slug,
        Title(page.Slug),
        page.Markdown,
        PolicyMarkdown.ToHtml(page.Markdown),
        page.Markdown.Length > 0,
        page.UpdatedUtc,
        page.EffectiveDate,
        page.Changelog,
        page.NotifiedUtc);

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
