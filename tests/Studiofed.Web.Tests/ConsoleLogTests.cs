using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using Studiofed.Web.Telemetry;
using Xunit;

namespace Studiofed.Web.Tests;

/// <summary>Text from other servers can't add lines to the console log that look like entries.</summary>
public sealed class ConsoleLogTests
{
    private const string Forged = "https://evil.example/\r\ninfo: Studiofed[0]\n      Admin signed in\u001b[2J\u2028x";

    [Fact]
    public void AnEntry_KeepsItsTextOnOneLine()
    {
        var lines = Write($"Fetching {Forged} failed", null);

        Assert.Equal(
            ["warn: Studiofed.Web[7]", "      Fetching https://evil.example/\\r\\ninfo: Studiofed[0]\\n      Admin signed in\\u001b[2J\\u2028x failed", ""],
            lines);
    }

    [Fact]
    public void AnException_KeepsItsStackTrace_ButNotTheLinesInItsMessages()
    {
        Exception thrown;
        try
        {
            throw new InvalidOperationException("outer", new HttpRequestException(Forged));
        }
        catch (InvalidOperationException ex)
        {
            thrown = ex;
        }

        var lines = Write("Failed", thrown);

        Assert.Contains(lines, x => x.StartsWith("         at Studiofed.Web.Tests.ConsoleLogTests", StringComparison.Ordinal));
        Assert.Contains(lines, x => x.Contains("\\ninfo: Studiofed[0]", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, x => x.TrimStart().StartsWith("info:", StringComparison.Ordinal));
    }

    [Fact]
    public void Scopes_AreShownWhenAskedFor_AndEscaped()
    {
        var scopes = new LoggerExternalScopeProvider();
        using var outer = scopes.Push("one");
        using var inner = scopes.Push("two\nthree");

        Assert.Equal("      => one => two\\nthree", Write("Hello", null, scopes, includeScopes: true)[1]);
        Assert.Equal("      Hello", Write("Hello", null, scopes)[1]);
    }

    private static string[] Write(string message, Exception? exception, IExternalScopeProvider? scopes = null, bool includeScopes = false)
    {
        var formatter = new EscapingConsoleFormatter(new Fixed(new ConsoleFormatterOptions { IncludeScopes = includeScopes }));
        var writer = new StringWriter { NewLine = "\n" };
        formatter.Write(new LogEntry<string>(LogLevel.Warning, "Studiofed.Web", new EventId(7), message, exception, (state, _) => state), scopes, writer);
        return writer.ToString().Split('\n');
    }

    private sealed class Fixed(ConsoleFormatterOptions value) : IOptionsMonitor<ConsoleFormatterOptions>
    {
        public ConsoleFormatterOptions CurrentValue => value;
        public ConsoleFormatterOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<ConsoleFormatterOptions, string?> listener) => null;
    }
}
