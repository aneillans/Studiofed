using System.Security.Cryptography;
using System.Text;
using Studiofed.Web.Options;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Services;

public sealed class OpsAuthService(IOptions<OpsOptions> options, IAuthService authService) : IOpsAuthService
{
    private readonly string _token = options.Value.ApiToken;

    public async Task<bool> IsAuthorizedAsync(HttpRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Headers.TryGetValue("X-Ops-Token", out var provided))
        {
            return FixedTimeEquals(_token, provided.ToString());
        }

        var user = await authService.GetUserFromBearerTokenAsync(request.Headers.Authorization.ToString(), cancellationToken);
        return user?.IsAdmin == true;
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left ?? string.Empty);
        var rightBytes = Encoding.UTF8.GetBytes(right ?? string.Empty);
        return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }
}
