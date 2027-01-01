using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Studiofed.Web.Services;

namespace Studiofed.Web.Middleware;

/// <summary>Answers 503 with Retry-After when a large upload didn't get its turn in time (see <see cref="LargeImages"/>).</summary>
public sealed class ImagesBusyFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not ImagesBusyException)
        {
            return;
        }

        context.HttpContext.Response.Headers.RetryAfter = ((int)LargeImages.RequestPatience.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        context.Result = new ObjectResult(ApiErrors.ImagesBusy) { StatusCode = StatusCodes.Status503ServiceUnavailable };
        context.ExceptionHandled = true;
    }
}
