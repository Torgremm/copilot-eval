internal sealed record TelemetryReport(
    int TotalRecords, int MalformedLines, int UncorrelatedToolEvents, int DuplicateToolEvents,
    IReadOnlyDictionary<string, int> EventCounts, IReadOnlyList<ToolCall> ToolCalls);

internal sealed record ToolCall(
    string ToolCallId, string? ToolName, string[] Paths, string? StartedAt, string? CompletedAt,
    bool SawStart, bool SawCompletion, bool? Success);

internal sealed record RunReport(
    int SchemaVersion, string Workspace, int? WorkerExitCode, string? Error, long ElapsedMs,
    string? WorkerAnswer, string? TracePath, string? StderrPath, string Acceptance,
    string Coverage, TelemetryReport Telemetry, ToolHookReport ToolHooks,
    string Backend, ModelEvidence ModelEvidence);
