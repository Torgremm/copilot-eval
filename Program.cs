using System.Text.Json;

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
if (args.Length == 0 || args[0] != "start" || args.Length > 2)
{
    Console.Error.WriteLine("Usage: eval start [workspace]; pass the worker prompt on stdin.");
    return 64;
}
if (Environment.GetEnvironmentVariable(CopilotProcess.WorkerFlag) == "1")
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
var workspace = Path.GetFullPath(args.Length == 2 ? args[1] : ".");
var telemetry = new CopilotTelemetry();
var capture = await CopilotProcess.RunAsync(workspace, prompt, telemetry.RecordLine);
var report = new RunReport(
    SchemaVersion: 2,
    Workspace: workspace,
    WorkerExitCode: capture.ExitCode,
    Error: capture.Error,
    ElapsedMs: capture.ElapsedMs,
    WorkerAnswer: telemetry.WorkerAnswer,
    TracePath: capture.TracePath,
    StderrPath: capture.StderrPath,
    Acceptance: "not_configured",
    Coverage: "Copilot CLI-emitted events only; no filesystem audit or per-agent attribution.",
    Telemetry: telemetry.Snapshot());
Console.WriteLine(JsonSerializer.Serialize(report, json));
return capture.Error == null && capture.ExitCode == 0 ? 0 : 1;

