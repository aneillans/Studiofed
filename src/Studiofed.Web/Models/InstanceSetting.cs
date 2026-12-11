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
}
