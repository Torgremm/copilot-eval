using System.Text.Json;

if (args.Length > 0 && args[0] == "replay")
{
    if (Environment.GetEnvironmentVariable(WorkerProcess.WorkerFlag) == "1")
    {
        Console.Error.WriteLine("Nested eval runs are disabled.");
        return 64;
    }

    try
    {
        return await ReplayCommand.RunAsync(args);
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
}

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
if (!TryParse(args, out var backend, out var directory))
{
    Console.Error.WriteLine("Usage: eval start [workspace] [--backend copilot|codex]; pass the worker prompt on stdin.");
    return 64;
}
if (Environment.GetEnvironmentVariable(WorkerProcess.WorkerFlag) == "1")
{
    Console.Error.WriteLine("Nested eval runs are disabled.");
    return 64;
}
var prompt = (await Console.In.ReadToEndAsync()).Trim();
if (prompt.Length == 0)
{
    Console.Error.WriteLine("No prompt received on stdin.");
    return 64;
}
var workspace = Path.GetFullPath(directory ?? ".");
IWorkerTelemetry telemetry = backend == "codex" ? new CodexTelemetry() : new CopilotTelemetry();
var capture = await WorkerProcess.RunAsync(backend, workspace, prompt, telemetry.RecordLine);
var report = new RunReport(
    SchemaVersion: 2,
    Workspace: workspace,
    WorkerExitCode: capture.ExitCode,
    Error: capture.Error ?? (telemetry.TurnFailed ? "The worker reported a failed turn; see the local trace." : null),
    ElapsedMs: capture.ElapsedMs,
    WorkerAnswer: telemetry.WorkerAnswer,
    TracePath: capture.TracePath,
    StderrPath: capture.StderrPath,
    Acceptance: "not_configured",
    Coverage: telemetry.Coverage,
    Telemetry: telemetry.Snapshot(),
    Backend: backend);
Console.WriteLine(JsonSerializer.Serialize(report, json));
return report.Error == null && capture.ExitCode == 0 ? 0 : 1;

static bool TryParse(string[] args, out string backend, out string? directory)
{
    backend = "copilot";
    directory = null;
    if (args.Length == 0 || args[0] != "start") return false;
    var selected = false;
    for (var i = 1; i < args.Length; i++)
    {
        if (args[i] == "--backend")
        {
            if (selected || ++i == args.Length || args[i] is not ("copilot" or "codex")) return false;
            backend = args[i];
            selected = true;
        }
        else if (directory is null && !args[i].StartsWith('-'))
            directory = args[i];
        else
            return false;
    }
    return true;
}
