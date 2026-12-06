using System.Text.Json;

internal sealed class CopilotTelemetry
{
    private readonly SortedDictionary<string, int> _eventCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ToolCall> _calls = new(StringComparer.Ordinal);
    private int _totalRecords;
    private int _malformedLines;
    private int _uncorrelatedToolEvents;
    private int _duplicateToolEvents;
    public string? WorkerAnswer { get; private set; }

    // Called once for every line of Copilot CLI stdout, after the raw line is saved.
    public void RecordLine(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (ReadString(root, "type") is not { } type)
            {
                _malformedLines++;
                return;
            }
            _totalRecords++;
            _eventCounts[type] = _eventCounts.GetValueOrDefault(type) + 1;
            var data = Read(root, "data");

            switch (type)
            {
                case "tool.execution_start":
                case "tool.execution_complete":
                    RecordToolEvent(type, ReadString(root, "timestamp"), data);
                    break;
                case "assistant.message":
                    if (ReadString(data, "content") is { Length: > 0 } answer)
                        WorkerAnswer = answer;
                    break;
            }
        }
        catch (JsonException)
        {
            _malformedLines++;
        }
    }

    private void RecordToolEvent(string type, string? timestamp, JsonElement data)
    {
        if (ReadString(data, "toolCallId") is not { Length: > 0 } id)
        {
            _uncorrelatedToolEvents++;
            return;
        }
        _calls.TryGetValue(id, out var observed);
        var call = observed ?? new ToolCall(id, null, [], null, null, false, false, null);
        if (type == "tool.execution_start")
        {
            if (call.SawStart) { _duplicateToolEvents++; return; }
            var arguments = Read(data, "arguments");
            _calls[id] = call with
            {
                ToolName = ReadString(data, "toolName") ?? call.ToolName,
                Paths = ReadPaths(arguments),
                StartedAt = timestamp,
                SawStart = true,
            };
        }
        else
        {
            if (call.SawCompletion) { _duplicateToolEvents++; return; }
            _calls[id] = call with
            {
                ToolName = call.ToolName ?? ReadString(data, "toolName"),
                CompletedAt = timestamp,
                SawCompletion = true,
                Success = Read(data, "success").ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null,
                }
            };
        }
    }

    // Report only known path fields. Full arguments and tool results stay in the local trace.
    private static string[] ReadPaths(JsonElement arguments)
    {
        var paths = new List<string>();
        foreach (var field in new[] { "path", "filePath", "file_path", "paths" })
        {
            var value = Read(arguments, field);
            if (value.ValueKind == JsonValueKind.String)
                paths.Add(value.GetString()!);
            else if (value.ValueKind == JsonValueKind.Array)
                foreach (var item in value.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String)
                        paths.Add(item.GetString()!);
        }
        return paths.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static JsonElement Read(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
            ? value : default;

    private static string? ReadString(JsonElement element, string property)
    {
        var value = Read(element, property);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    public TelemetryReport Snapshot() =>
        new(_totalRecords, _malformedLines, _uncorrelatedToolEvents, _duplicateToolEvents,
            new SortedDictionary<string, int>(_eventCounts, StringComparer.Ordinal), _calls.Values.ToArray());
}

internal sealed record TelemetryReport(
    int TotalRecords, int MalformedLines, int UncorrelatedToolEvents, int DuplicateToolEvents,
    IReadOnlyDictionary<string, int> EventCounts, IReadOnlyList<ToolCall> ToolCalls);

internal sealed record ToolCall(
    string ToolCallId, string? ToolName, string[] Paths, string? StartedAt, string? CompletedAt,
    bool SawStart, bool SawCompletion, bool? Success);

internal sealed record RunReport(
    int SchemaVersion, string Workspace, int? WorkerExitCode, string? Error, long ElapsedMs,
    string? WorkerAnswer, string? TracePath, string? StderrPath, string Acceptance,
    string Coverage, TelemetryReport Telemetry);
