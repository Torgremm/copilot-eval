using System.Text.Json;

internal sealed record ToolHookEvent(string Event, string? ToolName, string? ToolUseId,
    DateTimeOffset ObservedAtUtc);

internal sealed record HookToolCall(string ToolUseId, string? ToolName,
    int PreToolUseEvents, int SuccessfulPostToolUseEvents, int FailedPostToolUseEvents);

internal sealed record ToolHookReport(string Status, string Coverage, int SessionStarts,
    int SessionEnds, int PreToolUseEvents, int SuccessfulPostToolUseEvents,
    int FailedPostToolUseEvents, int UncorrelatedToolEvents, int MalformedEvents,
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
        if (args.Length != 4 || args[1] is not ("codex" or "copilot")) return 0;
        try
        {
            var payload = ReadBounded(Console.In, MaxPayloadChars);
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            var tool = ReadString(root, "tool_name") ?? ReadString(root, "toolName");
            var id = args[1] == "codex" ? ReadString(root, "tool_use_id") : null;
            var record = new ToolHookEvent(args[2], SafeLabel(tool), SafeId(id), DateTimeOffset.UtcNow);
            var directory = Path.GetFullPath(args[3]);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(path, JsonSerializer.Serialize(record, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // Hooks must be observers only. Returning success with empty stdout means
            // we neither deny, rewrite, nor inject context into the pending tool call.
        }
        return 0;
    }

    public static ToolHookReport Read(string? directory)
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
                        records.Add(record);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                    {
                        malformed++;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            malformed++;
        }

        var ordered = records.OrderBy(e => e.ObservedAtUtc).ToArray();
        var starts = ordered.Count(e => e.Event is "SessionStart" or "sessionStart");
        var ends = ordered.Count(e => e.Event is "SessionEnd" or "sessionEnd");
        var pre = ordered.Where(e => e.Event is "PreToolUse" or "preToolUse").ToArray();
        var success = ordered.Where(e => e.Event is "PostToolUse" or "postToolUse").ToArray();
        var failure = ordered.Where(e => e.Event is "PostToolUseFailure" or "postToolUseFailure").ToArray();
        var toolEvents = pre.Concat(success).Concat(failure).ToArray();
        var correlated = toolEvents.Where(e => e.ToolUseId is not null)
            .GroupBy(e => e.ToolUseId!, StringComparer.Ordinal)
            .Select(group => new HookToolCall(group.Key,
                group.Select(e => e.ToolName).FirstOrDefault(name => name is not null),
                group.Count(e => e.Event is "PreToolUse" or "preToolUse"),
                group.Count(e => e.Event is "PostToolUse" or "postToolUse"),
                group.Count(e => e.Event is "PostToolUseFailure" or "postToolUseFailure")))
            .OrderBy(call => call.ToolUseId, StringComparer.Ordinal).ToArray();
        var status = starts == 0 ? "unconfirmed" : ends == 0 ? "partial" : "confirmed";
        return new ToolHookReport(status,
            "Observed harness hooks only; no arguments, results, paths, prompts, session IDs, or agent attribution. " +
            "Codex events are correlated only when tool_use_id is present; Copilot hook payloads do not promise a call ID. " +
            "Hook timestamps include callback overhead. Missing callbacks are not evidence that no tool call occurred.",
            starts, ends, pre.Length, success.Length, failure.Length,
            toolEvents.Count(e => e.ToolUseId is null), malformed, correlated, ordered);
    }

    private static bool IsKnownEvent(string name) => name is "SessionStart" or "SessionEnd" or
        "PreToolUse" or "PostToolUse" or "PostToolUseFailure" or "sessionStart" or "sessionEnd" or
        "preToolUse" or "postToolUse" or "postToolUseFailure";

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? SafeLabel(string? value) => string.IsNullOrWhiteSpace(value)
        ? null : new string(value.Where(c => !char.IsControl(c)).Take(80).ToArray());

    private static string? SafeId(string? value) => string.IsNullOrWhiteSpace(value)
        ? null : new string(value.Where(c => !char.IsControl(c)).Take(128).ToArray());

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
