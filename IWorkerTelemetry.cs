internal interface IWorkerTelemetry
{
    string Coverage { get; }
    bool TurnFailed { get; }
    string? WorkerAnswer { get; }
    void RecordLine(string line);
    TelemetryReport Snapshot();
}
