namespace Studiofed.Web.Services;

public interface IReplayProtectionService
{
    /// <summary>
    /// Records <paramref name="key"/> until <paramref name="expiresAtUtc"/>. False when it's already recorded (a
    /// replay) or the expiry has passed.
    /// </summary>
    Task<bool> TryRegisterAsync(string key, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken = default);
}
