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

    public async Task<bool> TryRegisterAsync(string key, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken = default)
    {
        var ttl = expiresAtUtc - DateTimeOffset.UtcNow;
        if (ttl <= TimeSpan.Zero)
        {
            return false;
        }

        // Valkey expires the key itself.
        return await _redis.GetDatabase().StringSetAsync(BuildKey(key), "1", ttl, when: When.NotExists);
    }

    private string BuildKey(string key) => _options.KeyPrefix + key;
}

