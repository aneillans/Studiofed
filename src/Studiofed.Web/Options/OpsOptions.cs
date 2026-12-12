namespace Studiofed.Web.Options;

public sealed class OpsOptions
{
    public const string SectionName = "Ops";

    /// <summary>The shortest X-Ops-Token accepted unless <see cref="AllowWeakToken"/> is on.</summary>
    public const int MinTokenLength = 32;

    /// <summary>
    /// The shared secret for X-Ops-Token. Empty turns the token off: admins then use their own sign-in. A token
    /// shorter than <see cref="MinTokenLength"/>, or the old <c>change-me</c> placeholder, is refused.
    /// </summary>
    public string ApiToken { get; set; } = string.Empty;

    /// <summary>Accepts a short or placeholder token. For local development only.</summary>
    public bool AllowWeakToken { get; set; }

    /// <summary>Whether X-Ops-Token can be used at all with the configured token.</summary>
    public bool TokenUsable => !string.IsNullOrWhiteSpace(ApiToken) && (AllowWeakToken || !IsWeak(ApiToken));

    /// <summary>Whether <paramref name="token"/> is too short or a known placeholder to protect production.</summary>
    public static bool IsWeak(string token)
        => token.Length < MinTokenLength || string.Equals(token.Trim(), "change-me", StringComparison.OrdinalIgnoreCase);
}
