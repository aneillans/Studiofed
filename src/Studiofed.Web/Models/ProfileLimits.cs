namespace Studiofed.Web.Models;

/// <summary>Profile text limits, in characters. Mastodon allows 30 and 500.</summary>
public static class ProfileLimits
{
    public const int MaxDisplayNameLength = 60;
    public const int MaxSummaryLength = 500;
}
