using Studiofed.Web.Options;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Studiofed.Web.Services;

public sealed class RedisReplayProtectionService : IReplayProtectionService
{
    private readonly IConnectionMultiplexer _redis;
    private readonly ReplayProtectionOptions _options;

    public RedisReplayProtectionService(IConnectionMultiplexer redis, IOptions<ReplayProtectionOptions> options)
    {
        _redis = redis;
        _options = options.Value;
    }

    public bool TryRegister(string key, DateTimeOffset expiresAtUtc)
    {
        var ttl = expiresAtUtc - DateTimeOffset.UtcNow;
        if (ttl <= TimeSpan.Zero)
        {
            return false;
        }

        var db = _redis.GetDatabase();
        return db.StringSet(BuildKey(key), "1", ttl, when: When.NotExists);
    }

    public void Cleanup(DateTimeOffset nowUtc)
    {
        // Valkey handles expiry automatically.
    }

    private string BuildKey(string key) => _options.KeyPrefix + key;
}

