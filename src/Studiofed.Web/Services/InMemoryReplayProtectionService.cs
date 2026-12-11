using System.Collections.Concurrent;

namespace Studiofed.Web.Services;

public sealed class InMemoryReplayProtectionService : IReplayProtectionService
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);

    public bool TryRegister(string key, DateTimeOffset expiresAtUtc)
    {
        return _seen.TryAdd(key, expiresAtUtc);
    }

    public void Cleanup(DateTimeOffset nowUtc)
    {
        foreach (var kvp in _seen)
        {
            if (kvp.Value <= nowUtc)
            {
                _seen.TryRemove(kvp.Key, out _);
            }
        }
    }
}

