using System.Text.Json;

internal sealed class CodexTelemetry : IWorkerTelemetry
{
    private readonly SortedDictionary<string, int> _events = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ToolCall> _calls = new(StringComparer.Ordinal);
    private int _total, _malformed, _uncorrelated, _duplicates;
    public string? WorkerAnswer { get; private set; }
    public bool TurnFailed { get; private set; }
    public string Coverage => "Codex CLI-emitted command, file-change, MCP and web-search items only; no filesystem audit or per-agent attribution.";

    public void RecordLine(string line)
    {
        try
        {
            using var record = JsonDocument.Parse(line);
            var root = record.RootElement;
            if (ReadString(root, "type") is not { Length: > 0 } type) { _malformed++; return; }
            _total++;
            _events[type] = _events.GetValueOrDefault(type) + 1;
            if (type == "turn.failed") TurnFailed = true;
            if (type is not ("item.started" or "item.completed")) return;

            var item = Read(root, "item");
            var itemType = ReadString(item, "type");
            if (itemType == "agent_message" && type == "item.completed")
            {
                if (ReadString(item, "text") is { Length: > 0 } answer) WorkerAnswer = answer;
                return;
            }
            if (itemType is not ("command_execution" or "file_change" or "mcp_tool_call" or "web_search")) return;
            if (ReadString(item, "id") is not { Length: > 0 } id) { _uncorrelated++; return; }

            var complete = type == "item.completed";
            var prior = _calls.GetValueOrDefault(id) ??
                new ToolCall(id, itemType, [], null, null, false, false, null);
            if (complete ? prior.SawCompletion : prior.SawStart) { _duplicates++; return; }
            var paths = prior.Paths;
            if (itemType == "file_change" && Read(item, "changes") is { ValueKind: JsonValueKind.Array } changes)
                paths = paths.Concat(changes.EnumerateArray().Select(c => ReadString(c, "path"))
                    .OfType<string>()).Distinct(StringComparer.Ordinal).ToArray();
            var toolName = itemType == "mcp_tool_call" && ReadString(item, "tool") is { Length: > 0 } tool
                ? tool : prior.ToolName;
            _calls[id] = prior with
            {
                ToolName = toolName,
                Paths = paths,
                SawStart = prior.SawStart || !complete,
                SawCompletion = prior.SawCompletion || complete,
                Success = complete ? Outcome(item, itemType) : prior.Success,
            };
        }
        catch (JsonException) { _malformed++; }
    }

    private static bool? Outcome(JsonElement item, string type)
    {
        var status = ReadString(item, "status");
        if (status is "failed" or "declined") return false;
        if (type == "command_execution")
        {
            var exit = Read(item, "exit_code");
            return exit.ValueKind == JsonValueKind.Number && exit.TryGetInt32(out var value)
                ? value == 0 : null;
        }
        return status == "completed" ? true : null;
    }

    private static JsonElement Read(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value : default;

    private static string? ReadString(JsonElement element, string name) =>
        Read(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    public TelemetryReport Snapshot() =>
        new(_total, _malformed, _uncorrelated, _duplicates,
            new SortedDictionary<string, int>(_events, StringComparer.Ordinal), _calls.Values.ToArray());
}
