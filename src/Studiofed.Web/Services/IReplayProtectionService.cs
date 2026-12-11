namespace Studiofed.Web.Services;

public interface IReplayProtectionService
{
    bool TryRegister(string key, DateTimeOffset expiresAtUtc);
    void Cleanup(DateTimeOffset nowUtc);
}

