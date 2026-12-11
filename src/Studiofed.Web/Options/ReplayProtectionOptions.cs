namespace Studiofed.Web.Options;

public sealed class ReplayProtectionOptions
{
    public const string SectionName = "ReplayProtection";

    public string RedisConnectionString { get; set; } = "valkey:6379";
    public string KeyPrefix { get; set; } = "studiofed:replay:";
}

