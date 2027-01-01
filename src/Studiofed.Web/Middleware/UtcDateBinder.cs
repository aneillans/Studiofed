using System.Globalization;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Studiofed.Web.Middleware;

/// <summary>
/// Reads dates in addresses (<c>?before=</c>) as UTC, whatever offset they're written with: the database takes no other.
/// One without an offset is taken as UTC. One that can't be read gets a 400 saying how to write it.
/// </summary>
public sealed class UtcDateBinder : IModelBinder
{
    public Task BindModelAsync(ModelBindingContext bindingContext)
    {
        var value = bindingContext.ValueProvider.GetValue(bindingContext.ModelName);
        var text = value.FirstValue?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return Task.CompletedTask;
        }

        bindingContext.ModelState.SetModelValue(bindingContext.ModelName, value);
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date))
        {
            bindingContext.Result = ModelBindingResult.Success(date);
        }
        else
        {
            // An unencoded + arrives as a space, so an offset is the likeliest thing to go wrong.
            bindingContext.ModelState.TryAddModelError(
                bindingContext.ModelName,
                $"{bindingContext.ModelName} must be a date such as 2026-01-31T12:00:00Z. Write the + of an offset as %2B.");
        }

        return Task.CompletedTask;
    }
}

public sealed class UtcDateBinderProvider : IModelBinderProvider
{
    public IModelBinder? GetBinder(ModelBinderProviderContext context)
        => context.Metadata.UnderlyingOrModelType == typeof(DateTimeOffset) && context.BindingInfo.BindingSource != BindingSource.Body ? new UtcDateBinder() : null;
}
