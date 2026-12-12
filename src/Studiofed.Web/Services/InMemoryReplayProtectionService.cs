using System.Collections.Concurrent;

namespace Studiofed.Web.Services;

public sealed class InMemoryReplayProtectionService : IReplayProtectionService
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);

    public Task<bool> TryRegisterAsync(string key, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kvp in _seen)
        {
            if (kvp.Value <= now)
            {
                _seen.TryRemove(kvp.Key, out _);
            }
        }

        return Task.FromResult(expiresAtUtc > now && _seen.TryAdd(key, expiresAtUtc));
    }
}
