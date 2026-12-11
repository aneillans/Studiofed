namespace Studiofed.Web.Options;

/// <summary>Apps acting for people here (OAuth 2) and personal tokens. Section "Apps".</summary>
public sealed class AppsOptions
{
    public const string SectionName = "Apps";

    /// <summary>How long an app's access token lasts before it's renewed with its refresh token.</summary>
    public int AccessTokenMinutes { get; set; } = 60;

    /// <summary>How long an app's refresh token lasts unused. Each renewal starts it again.</summary>
    public int RefreshTokenDays { get; set; } = 90;

    /// <summary>How long an authorization code can wait to be swapped for tokens.</summary>
    public int AuthorizationCodeMinutes { get; set; } = 10;

    /// <summary>App registrations and token requests allowed from one address per minute.</summary>
    public int RequestsPerMinute { get; set; } = 30;
}
