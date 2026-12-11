using System.Reflection;

namespace Studiofed.Web.Tests;

/// <summary>
/// Minimal interface stub for large third-party interfaces (IAmazonS3, IConnectionMultiplexer).
/// Handlers are keyed by method name; unhandled calls throw so tests fail loudly.
/// </summary>
public class StubProxy : DispatchProxy
{
    private readonly Dictionary<string, Func<object?[], object?>> _handlers = new();

    public static T Create<T>(Action<Dictionary<string, Func<object?[], object?>>> configure) where T : class
    {
        var proxy = Create<T, StubProxy>();
        configure(((StubProxy)(object)proxy)._handlers);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is not null && _handlers.TryGetValue(targetMethod.Name, out var handler))
        {
            return handler(args ?? []);
        }

        throw new NotSupportedException($"Unexpected call to {targetMethod?.Name}.");
    }
}
