internal interface IWorkerTelemetry
{
    string Coverage { get; }
    bool TurnFailed { get; }
    string? WorkerAnswer { get; }
    // Only usage telemetry can report a model that actually made a call.
    // Codex exec JSONL does not currently name a model on usage events.
    string[] ObservedModels => [];
    bool MissingModelOnUsage => false;
    void RecordLine(string line);
    TelemetryReport Snapshot();
}
