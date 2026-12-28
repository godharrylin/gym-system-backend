using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using gym_system.Application.ClassAttendanceProcessing;
using Serilog.Core;
using Serilog.Events;

namespace gym_system.Api.Logging;

internal sealed class BackendLogSink : ILogEventSink, IDisposable
{
    private static readonly TimeSpan Taiwan = TimeSpan.FromHours(8);
    private static readonly string Version = typeof(BackendLogSink).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
    private static readonly Regex Sensitive = new(
        @"(?i)(?:password|pwd|authorization|bearer|token|cookie|secret|connectionstring|server|data source|user id|phone|手機|密碼)\b[\s""':=]+[^\r\n]*|(?:\+?886[- ]?9|09)(?:[- ]?\d){8}|eyJ[\w-]+\.[\w-]+\.[\w-]+",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private readonly string environment;
    private readonly TextWriter console;
    private readonly AsyncLogWriter writer;

    public BackendLogSink(string directory, string environment, TextWriter console)
        : this(environment, console, new AsyncLogWriter(new DailyLogFile(directory).AppendAsync, Console.Error))
    {
    }

    internal BackendLogSink(string environment, TextWriter console, AsyncLogWriter writer)
    {
        this.environment = environment;
        this.console = console;
        this.writer = writer;
    }

    private static string Clean(string value)
    {
        try { return Sensitive.Replace(value, "[REDACTED]"); }
        catch (RegexMatchTimeoutException) { return "[REDACTED]"; }
    }

    public void Emit(LogEvent entry)
    {
        var time = entry.Timestamp.ToOffset(Taiwan);
        var fields = new Dictionary<string, object?>();
        // Never dump request scopes, arbitrary objects or exception.Data to disk.
        foreach (var (key, property) in entry.Properties)
        {
            if (key is not ("SourceContext" or "EventType" or "SessionSn" or "Phase" or "JobSn" or "ItemSn"
                or "UserId" or "Attempt" or "PreviousState" or "CurrentState" or "ResultCode"
                or "BlockedByItemSn" or "PreviousBlockedByItemSn" or "AttemptId" or "TraceId"
                or "RequestId" or "Code")) continue;
            if (property is ScalarValue scalar)
                fields[key] = scalar.Value is string text ? Clean(text) : scalar.Value;
        }
        var persist = entry.Level >= LogEventLevel.Error || IsClassProcessingDiagnostic(entry);
        fields["Timestamp"] = time.ToString("O", CultureInfo.InvariantCulture);
        fields["Level"] = entry.Level.ToString();
        fields["Environment"] = environment;
        fields["AppVersion"] = Version;
        fields.TryAdd("TraceId", Activity.Current?.TraceId.ToString() ?? entry.TraceId?.ToString());
        fields.TryGetValue("SourceContext", out var source);

        // Do not render untrusted arguments for sensitive fields, even with positional templates.
        var message = entry.Properties.Keys.Any(key => SensitiveKey(key))
            ? entry.MessageTemplate.Text : entry.RenderMessage(CultureInfo.InvariantCulture);
        message = Clean(message).ReplaceLineEndings(" ");
        fields["Message"] = message;
        var detail = "";
        if (entry.Exception is { } error)
        {
            fields["ExceptionType"] = error.GetType().FullName;
            fields["ExceptionMessage"] = Clean(error.Message);
            fields["StackTrace"] = Clean(error.StackTrace ?? "");
            detail = $"{Environment.NewLine}{fields["ExceptionType"]}: {fields["ExceptionMessage"]}{Environment.NewLine}{fields["StackTrace"]}";
        }
        if (persist)
            writer.Enqueue(time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), JsonSerializer.Serialize(fields));
        console.WriteLine($"[{time:yyyy-MM-dd HH:mm:ss.fff zzz} {entry.Level}] {source} {message}{detail}");
    }

    private static bool IsClassProcessingDiagnostic(LogEvent entry)
        => entry.Properties.TryGetValue("SourceContext", out var source)
            && source is ScalarValue { Value: string category }
            && category == typeof(ClassProcessingCoordinator).FullName
            && entry.Properties.TryGetValue("EventId", out var eventId)
            && eventId is StructureValue structure
            && structure.Properties.Any(property => property.Name == "Id"
                && property.Value is ScalarValue { Value: ClassProcessingCoordinator.DiagnosticEventId });

    private static bool SensitiveKey(string key) =>
        key.Equals("Pwd", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("ApiKey", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("Password", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("Token", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("Phone", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("Secret", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("Authorization", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("ConnectionString", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("Cookie", StringComparison.OrdinalIgnoreCase);

    public void Dispose() => writer.Dispose();
}
