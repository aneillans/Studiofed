namespace Studiofed.Web.Models;

/// <summary>
/// A setting an admin changes at runtime, kept in the database so every replica of the API sees the same value and
/// it survives restarts. Keys are listed in <see cref="InstanceSettingKeys"/>.
/// </summary>
public sealed class InstanceSetting
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public static class InstanceSettingKeys
{
    /// <summary>"true" or "false": whether public posts go to relays and relays' requests are handled.</summary>
    public const string RelayParticipation = "relay.participation";

    /// <summary>The server's name, shown in place of "Studiofed" (see <see cref="Services.Branding"/>).</summary>
    public const string BrandingName = "branding.name";

    /// <summary>The object key of the uploaded logo.</summary>
    public const string BrandingLogo = "branding.logo";

    /// <summary>The home page's intro: one of <see cref="Services.LandingModes"/>.</summary>
    public const string BrandingLanding = "branding.landing";

    public const string BrandingIntroHeadline = "branding.intro-headline";
    public const string BrandingIntroText = "branding.intro-text";

    /// <summary>The local account the about page names as the server's admin, as Mastodon's contact username.</summary>
    public const string BrandingContactUsername = "branding.contact-username";

    /// <summary>The address the about page gives for contacting the server, as Mastodon's contact email.</summary>
    public const string BrandingContactEmail = "branding.contact-email";

    /// <summary>Who sees the list of blocked servers on the about page: one of <see cref="Services.DomainBlockVisibility"/>.</summary>
    public const string DomainBlocksShow = "domain-blocks.show";

    /// <summary>Who sees the public comments with that list: one of <see cref="Services.DomainBlockVisibility"/>.</summary>
    public const string DomainBlocksShowRationale = "domain-blocks.show-rationale";
}
