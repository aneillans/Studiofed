namespace Studiofed.Web.Services;

public interface IOpsAuthService
{
    /// <summary>
    /// True when the request carries the ops token (X-Ops-Token) or a Bearer token belonging to an admin user.
    /// </summary>
    Task<bool> IsAuthorizedAsync(HttpRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// True when the request carries the ops token or a Bearer token belonging to a moderator or admin: for the
    /// moderation work moderators share with admins (reports, remote user blocks, sign-ups, suspensions).
    /// </summary>
    Task<bool> IsStaffAsync(HttpRequest request, CancellationToken cancellationToken = default);
}
