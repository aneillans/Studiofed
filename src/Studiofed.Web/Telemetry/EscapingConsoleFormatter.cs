using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Telemetry;

/// <summary>
/// Console logs laid out as .NET's default ones, with line breaks and other control characters in an entry's text
/// written as escapes (<c>\n</c>). Entries often hold text from other servers, which could otherwise add lines that
/// look like entries of their own. Only a stack trace takes more than one line.
/// </summary>
public sealed class EscapingConsoleFormatter(IOptionsMonitor<ConsoleFormatterOptions> options) : ConsoleFormatter(FormatterName)
{
    public const string FormatterName = "escaping";
    private const string Indent = "      ";

    public override void Write<TState>(in LogEntry<TState> logEntry, IExternalScopeProvider? scopeProvider, TextWriter textWriter)
    {
        var message = logEntry.Formatter?.Invoke(logEntry.State, logEntry.Exception);
        if (message is null && logEntry.Exception is null)
        {
            return;
        }

        var settings = options.CurrentValue;
        if (settings.TimestampFormat is { } format)
        {
            textWriter.Write((settings.UseUtcTimestamp ? DateTimeOffset.UtcNow : DateTimeOffset.Now).ToString(format, CultureInfo.InvariantCulture));
        }

        textWriter.WriteLine($"{Level(logEntry.LogLevel)}: {logEntry.Category}[{logEntry.EventId.Id}]");
        if (settings.IncludeScopes && scopeProvider is not null)
        {
            var scopes = new StringBuilder();
            scopeProvider.ForEachScope((scope, text) => text.Append(text.Length == 0 ? "=> " : " => ").Append(Escape(scope?.ToString())), scopes);
            if (scopes.Length > 0)
            {
                textWriter.WriteLine(Indent + scopes);
            }
        }

        if (!string.IsNullOrEmpty(message))
        {
            textWriter.WriteLine(Indent + Escape(message));
        }

        if (logEntry.Exception is { } exception)
        {
            foreach (var line in Describe(exception).Split('\n'))
            {
                textWriter.WriteLine(Indent + Escape(line.TrimEnd('\r')));
            }
        }
    }

    // The exception as text, with the line breaks in its messages escaped: they can hold text from elsewhere too.
    private static string Describe(Exception exception)
    {
        var text = exception.ToString();
        foreach (var message in Messages(exception).Where(x => x.AsSpan().ContainsAny('\r', '\n')).Distinct().OrderByDescending(x => x.Length))
        {
            text = text.Replace(message, Escape(message), StringComparison.Ordinal);
        }

        return text;
    }

    private static IEnumerable<string> Messages(Exception exception)
        => (exception is AggregateException several ? several.InnerExceptions : exception.InnerException is { } inner ? [inner] : Enumerable.Empty<Exception>())
            .SelectMany(Messages).Prepend(exception.Message);

    /// <summary>The text on one line, with control characters (but tabs) as escapes.</summary>
    public static string Escape(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.Any(Unsafe))
        {
            return text ?? string.Empty;
        }

        var escaped = new StringBuilder(text.Length + 16);
        foreach (var c in text)
        {
            _ = c switch
            {
                '\n' => escaped.Append("\\n"),
                '\r' => escaped.Append("\\r"),
                _ when Unsafe(c) => escaped.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}"),
                _ => escaped.Append(c)
            };
        }

        return escaped.ToString();
    }

    // Unicode's own line and paragraph separators break lines in some viewers.
    private static bool Unsafe(char c) => (char.IsControl(c) && c != '\t') || c is '\u2028' or '\u2029';

    private static string Level(LogLevel level) => level switch
    {
        LogLevel.Trace => "trce",
        LogLevel.Debug => "dbug",
        LogLevel.Information => "info",
        LogLevel.Warning => "warn",
        LogLevel.Error => "fail",
        LogLevel.Critical => "crit",
        _ => "none"
    };
}
