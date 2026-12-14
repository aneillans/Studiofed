namespace Studiofed.Web.Models;

/// <summary>
/// One of the server's rules, as on Mastodon: a short statement and an optional longer explanation, listed in
/// <see cref="Position"/> order on the rules page and at sign-up.
/// </summary>
public sealed class ServerRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Text { get; set; } = string.Empty;
    public string? Hint { get; set; }
    public int Position { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>An admin-written page in Markdown: the about page, the privacy policy or the terms of service.</summary>
public sealed class PolicyPage
{
    /// <summary><see cref="PolicyPages.About"/>, <see cref="PolicyPages.PrivacyPolicy"/> or <see cref="PolicyPages.TermsOfService"/>.</summary>
    public string Slug { get; set; } = string.Empty;
    public string Markdown { get; set; } = string.Empty;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When this version applies from (terms only). Mastodon shows it and tells users ahead of time.</summary>
    public DateOnly? EffectiveDate { get; set; }

    /// <summary>What changed in this version (terms only), shown on the page and sent in the notice email.</summary>
    public string? Changelog { get; set; }

    /// <summary>When users were last emailed about this page.</summary>
    public DateTimeOffset? NotifiedUtc { get; set; }
}

public static class PolicyPages
{
    public const string PrivacyPolicy = "privacy-policy";
    public const string TermsOfService = "terms-of-service";

    /// <summary>The about page's text: what the server is and who runs it, as Mastodon's extended description.</summary>
    public const string About = "about";

    public static bool IsKnown(string? slug) => slug is PrivacyPolicy or TermsOfService or About;
}

public static class PolicyLimits
{
    /// <summary>Mastodon's limits for a rule's text and its explanation.</summary>
    public const int MaxRuleTextLength = 300;
    public const int MaxRuleHintLength = 1000;
    public const int MaxRules = 50;
    public const int MaxPageLength = 100_000;
    public const int MaxChangelogLength = 5_000;
}
