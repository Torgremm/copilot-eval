using System.Text.Json;

internal sealed class CopilotTelemetry : IWorkerTelemetry
{
    private const string ToolStarted = "tool.execution_start";
    private const string ToolCompleted = "tool.execution_complete";
    private const string AssistantMessage = "assistant.message";

    private readonly SortedDictionary<string, int> _eventCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ToolCall> _calls = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _models = new(StringComparer.Ordinal);
    public string[] ObservedModels => _models.ToArray();
    public bool MissingModelOnUsage { get; private set; }
    private int _totalRecords;
    private int _malformedLines;
    private int _uncorrelatedToolEvents;
    private int _duplicateToolEvents;
    public string Coverage => "Copilot CLI-emitted events only; no filesystem audit or per-agent attribution.";
    public bool TurnFailed => false;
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
                case ToolStarted:
                case ToolCompleted:
                    RecordToolEvent(type, ReadString(root, "timestamp"), data);
                    break;
                case "assistant.usage":
                    if (ReadString(data, "model") is { } model && ModelEvidence.IsLiteralId(model))
                        _models.Add(model);
                    else
                        MissingModelOnUsage = true;
                    break;
                case AssistantMessage:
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
        if (type == ToolStarted)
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
