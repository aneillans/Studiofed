using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using Studiofed.Web.Options;
using Studiofed.Web.Services;

namespace Studiofed.Web.Middleware;

/// <summary>Counts the images an account has uploaded lately, in this process, against Posts:UploadsPerHalfHour.</summary>
public sealed class UploadLimits(IOptions<PostOptions> options) : IDisposable
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(30);

    private readonly int _limit = options.Value.UploadsPerHalfHour;
    private readonly PartitionedRateLimiter<Guid> _limiter = PartitionedRateLimiter.Create<Guid, Guid>(
        userId => RateLimitPartition.GetFixedWindowLimiter(userId, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = options.Value.UploadsPerHalfHour,
            Window = Window
        }));

    /// <summary>
    /// Counts <paramref name="images"/> more. Null when they fit, otherwise how long to wait. Without a limit (0),
    /// everything fits. A post of more images than the limit counts as the whole of it, or it could never be made.
    /// </summary>
    public TimeSpan? Add(Guid userId, int images)
    {
        if (_limit <= 0 || images <= 0)
        {
            return null;
        }

        using var lease = _limiter.AttemptAcquire(userId, Math.Min(images, _limit));
        return lease.IsAcquired ? null : lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? wait : Window;
    }

    public void Dispose() => _limiter.Dispose();
}

/// <summary>
/// For actions that take image uploads: past the account's limit (see <see cref="UploadLimits"/>) they answer 429 with
/// Retry-After. Every file sent counts, whether or not it's then accepted, as reading it is the work.
/// </summary>
public sealed class UploadLimitFilter(IAuthService authService, UploadLimits limits) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        var files = http.Request.HasFormContentType ? (await http.Request.ReadFormAsync(http.RequestAborted)).Files.Count : 0;
        if (files > 0
            && await authService.GetUserFromBearerTokenAsync(http.Request.Headers.Authorization.ToString(), http.RequestAborted) is { } user
            && limits.Add(user.Id, files) is { } wait)
        {
            http.Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            context.Result = new ObjectResult(ApiErrors.TooManyUploads) { StatusCode = StatusCodes.Status429TooManyRequests };
            return;
        }

        await next();
    }
}
