using Microsoft.AspNetCore.Mvc;

namespace Studiofed.Web.Middleware;

/// <summary>An error's body: <c>error</c> is for people and may be reworded, <c>code</c> is for programs and stays the same.</summary>
public sealed record ApiError(string Error, string Code);

/// <summary>
/// The errors that clients tell apart. Actions return these bodies; an answer without a body of its own
/// (<c>NotFound()</c>, say, or an unhandled error) is a problem document, which <see cref="Describe"/> gives the same
/// two fields.
/// </summary>
public static class ApiErrors
{
    public static readonly ApiError Unauthenticated = new("Authentication required.", "unauthenticated");
    public static readonly ApiError AccountMoved = new("This account has moved. Cancel the move in Settings to use it here again.", "account_moved");
    public static readonly ApiError NotBoostable = new("Only public and unlisted posts can be boosted.", "not_boostable");
    public static readonly ApiError RateLimited = new("Too many requests. Wait a minute, then try again.", "rate_limited");

    public static readonly ApiError TooManyUploads = new("You've uploaded a lot of images in a short time. Wait a while, then try again.", "rate_limited");
    public static readonly ApiError ImagesBusy = new("The server is busy with other large images. Try again in a minute.", "server_busy");

    public static ApiError NotFound(string error) => new(error, "not_found");

    public static IServiceCollection AddApiErrors(this IServiceCollection services) =>
        services.AddProblemDetails(options => options.CustomizeProblemDetails = context => Describe(context.ProblemDetails));

    /// <summary>
    /// Adds <c>error</c> and <c>code</c> to a problem document. A problem that explains itself keeps its words; a status
    /// that clients have no code for gets none.
    /// </summary>
    private static void Describe(ProblemDetails problem)
    {
        var known = problem.Status switch
        {
            StatusCodes.Status401Unauthorized => Unauthenticated,
            StatusCodes.Status404NotFound => NotFound("That couldn't be found."),
            StatusCodes.Status429TooManyRequests => RateLimited,
            >= 500 => new ApiError("The server had a problem. Try again in a moment.", "server_error"),
            _ => null
        };
        // A value that can't be read is explained under its name.
        var invalid = (problem as ValidationProblemDetails)?.Errors.Values.SelectMany(x => x).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        if ((problem.Detail ?? invalid ?? known?.Error) is { } error)
        {
            problem.Extensions.TryAdd("error", error);
        }

        if (known is not null)
        {
            problem.Extensions.TryAdd("code", known.Code);
        }
    }
}
