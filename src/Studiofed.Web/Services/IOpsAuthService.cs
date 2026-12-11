namespace Studiofed.Web.Services;

public interface IOpsAuthService
{
    /// <summary>
    /// True when the request carries the ops token (X-Ops-Token) or a Bearer token belonging to an admin user.
    /// </summary>
    Task<bool> IsAuthorizedAsync(HttpRequest request, CancellationToken cancellationToken = default);
}
