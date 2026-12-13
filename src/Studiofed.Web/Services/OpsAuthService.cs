using System.Security.Cryptography;
using System.Text;
using Studiofed.Web.Options;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Services;

public sealed class OpsAuthService(IOptions<OpsOptions> options, IAuthService authService) : IOpsAuthService
{
    // Null when the token is empty, or weak without Ops:AllowWeakToken: then X-Ops-Token never matches.
    private readonly string? _token = options.Value.TokenUsable ? options.Value.ApiToken : null;

    public Task<bool> IsAuthorizedAsync(HttpRequest request, CancellationToken cancellationToken = default)
        => CheckAsync(request, user => user.IsAdmin, cancellationToken);

    public Task<bool> IsStaffAsync(HttpRequest request, CancellationToken cancellationToken = default)
        => CheckAsync(request, user => user.IsStaff, cancellationToken);

    private async Task<bool> CheckAsync(HttpRequest request, Func<AuthUser, bool> allowed, CancellationToken cancellationToken)
    {
        if (request.Headers.TryGetValue("X-Ops-Token", out var provided))
        {
            return _token is not null && FixedTimeEquals(_token, provided.ToString());
        }

        var user = await authService.GetUserFromBearerTokenAsync(request.Headers.Authorization.ToString(), cancellationToken);
        return user is not null && allowed(user);
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }
}
