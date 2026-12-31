using System.Text.Json;
using System.Security.Cryptography;
using System.Text;

internal sealed record ToolHookEvent(string Event, string? ToolName, string? ToolUseId,
    DateTimeOffset ObservedAtUtc, bool Malformed = false);

internal sealed record HookToolCall(string ToolUseId, string? ToolName,
    int PreToolUseEvents, int PostToolUseEvents, int PostToolUseFailureEvents);

internal sealed record ToolHookReport(string LifecycleStatus, string CoverageStatus,
    string Coverage, string? InstrumentationWarning, int SessionStarts, int SessionEnds,
    int PreToolUseEvents, int PostToolUseEvents, int PostToolUseFailureEvents,
    int UncorrelatedToolEvents, int IncompleteCalls, int MalformedEvents,
    IReadOnlyList<HookToolCall> CorrelatedCalls, IReadOnlyList<ToolHookEvent> Events);

/// <summary>
/// Passive hook receiver. It intentionally extracts only event/tool labels and the
/// documented Codex tool_use_id. Arguments, results, cwd, session IDs and prompts
/// are parsed only as part of JSON framing and are never persisted or returned.
/// Each callback gets a unique file, so concurrent calls cannot interleave records.
/// </summary>
internal static class ToolHookCapture
{
    private const int MaxPayloadChars = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static int Run(string[] args)
    {
        // telemetry-hook <codex|copilot> <configured-event> <capture-directory>
        if (args.Length != 4 || args[1] is not ("codex" or "copilot") || !IsKnownEvent(args[2])) return 0;
        try
        {
            var payload = ReadBounded(Console.In, MaxPayloadChars);
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            var tool = ReadString(root, "tool_name") ?? ReadString(root, "toolName");
            var id = args[1] == "codex" ? ReadString(root, "tool_use_id") : null;
            var record = new ToolHookEvent(args[2], SafeLabel(tool), HashId(id), DateTimeOffset.UtcNow);
            TryWrite(args[3], record);
        }
        catch (InvalidDataException)
        {
            TryWrite(args[3], new ToolHookEvent(args[2], null, null, DateTimeOffset.UtcNow, Malformed: true));
        }
        catch (JsonException)
        {
            TryWrite(args[3], new ToolHookEvent(args[2], null, null, DateTimeOffset.UtcNow, Malformed: true));
        }
        catch (Exception)
        {
            // Preserve a visible partial-coverage marker for malformed/oversized input
            // when the local sink itself remains writable. Never persist raw payload.
            TryWrite(args[3], new ToolHookEvent(args[2], null, null, DateTimeOffset.UtcNow, Malformed: true));
        }
        // Hooks are observers only. Always return success with empty stdout: never
        // deny, rewrite, or inject context into the pending tool call.
        return 0;
    }

    public static ToolHookReport Read(string? directory, string? instrumentationWarning = null)
    {
        var records = new List<ToolHookEvent>();
        var malformed = 0;
        try
        {
            if (directory is not null && Directory.Exists(directory))
            {
                foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
                {
                    try
                    {
                        var record = JsonSerializer.Deserialize<ToolHookEvent>(File.ReadAllText(path), Json);
                        if (record is null || !IsKnownEvent(record.Event)) { malformed++; continue; }
                        if (record.Malformed) malformed++;
                        records.Add(record);
                    }
                    catch (Exception)
                    {
                        malformed++;
                    }
                }
            }
        }
        catch (Exception)
        {
            malformed++;
        }

        var ordered = records.OrderBy(e => e.ObservedAtUtc).ToArray();
        var starts = ordered.Count(e => !e.Malformed && (e.Event is "SessionStart" or "sessionStart"));
        var ends = ordered.Count(e => !e.Malformed && (e.Event is "SessionEnd" or "sessionEnd"));
        var pre = ordered.Where(e => !e.Malformed && (e.Event is "PreToolUse" or "preToolUse")).ToArray();
        var success = ordered.Where(e => !e.Malformed && (e.Event is "PostToolUse" or "postToolUse")).ToArray();
        var failure = ordered.Where(e => !e.Malformed && (e.Event is "PostToolUseFailure" or "postToolUseFailure")).ToArray();
        var toolEvents = pre.Concat(success).Concat(failure).ToArray();
        var correlated = toolEvents.Where(e => !e.Malformed && e.ToolUseId is not null)
            .GroupBy(e => e.ToolUseId!, StringComparer.Ordinal)
            .Select(group => new HookToolCall(group.Key,
                group.Select(e => e.ToolName).FirstOrDefault(name => name is not null),
                group.Count(e => e.Event is "PreToolUse" or "preToolUse"),
                group.Count(e => e.Event is "PostToolUse" or "postToolUse"),
                group.Count(e => e.Event is "PostToolUseFailure" or "postToolUseFailure")))
            .OrderBy(call => call.ToolUseId, StringComparer.Ordinal).ToArray();
        var incomplete = correlated.Count(call => call.PreToolUseEvents !=
            call.PostToolUseEvents + call.PostToolUseFailureEvents);
        var uncorrelated = toolEvents.Count(e => !e.Malformed && e.ToolUseId is null);
        var lifecycle = starts == 0 && ends == 0 ? "unconfirmed" : starts == 1 && ends == 1 ? "observed" : "partial";
        var coverage = malformed > 0 || uncorrelated > 0 || incomplete > 0 || instrumentationWarning is not null
            ? "partial" : lifecycle == "observed" ? "observed" : "unconfirmed";
        return new ToolHookReport(lifecycle, coverage,
            "Observed harness callbacks only; never complete coverage. No arguments, results, paths, prompts, cwd, session IDs, or agent attribution are retained. " +
            "Codex events are correlated only when documented tool_use_id is present; Copilot hook payloads do not promise a call ID. " +
            "PostToolUse is a neutral completion observation here, not a success verdict. Callback timestamps include hook overhead; missing callbacks do not prove no tool call occurred.",
            instrumentationWarning, starts, ends, pre.Length, success.Length, failure.Length,
            uncorrelated, incomplete, malformed, correlated, ordered);
    }

    private static void TryWrite(string path, ToolHookEvent record)
    {
        try
        {
            var directory = Path.GetFullPath(path);
            var target = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json");
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(output);
            writer.Write(JsonSerializer.Serialize(record, Json));
        }
        catch (Exception)
        {
            // Unavailable sinks are surfaced as missing coverage by the coordinator.
        }
    }

    private static bool IsKnownEvent(string name) => name is "SessionStart" or "SessionEnd" or
        "PreToolUse" or "PostToolUse" or "PostToolUseFailure" or "sessionStart" or "sessionEnd" or
        "preToolUse" or "postToolUse" or "postToolUseFailure";

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // Hook payload values are untrusted. Keep only categorical labels and a
    // one-way correlation digest; never echo arbitrary user/tool-provided text.
    private static string? SafeLabel(string? value) => value?.ToLowerInvariant() switch
    {
        "bash" or "shell" or "execute" or "command" => "command",
        "view" or "read" or "read_file" => "read",
        "edit" or "write" or "create" or "apply_patch" => "write",
        "search" or "grep" or "glob" => "search",
        "web_fetch" or "web_search" => "web",
        _ => string.IsNullOrWhiteSpace(value) ? null : "other"
    };

    private static string? HashId(string? value) => string.IsNullOrWhiteSpace(value)
        ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string ReadBounded(TextReader reader, int maxChars)
    {
        var buffer = new char[4096];
        var builder = new System.Text.StringBuilder();
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (builder.Length + read > maxChars) throw new InvalidDataException("Hook payload exceeds limit.");
            builder.Append(buffer, 0, read);
        }
        return builder.ToString();
    }
}
