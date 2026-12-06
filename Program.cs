using System.Diagnostics;
using System.Text.Json;

const string WorkerFlag = "COPILOT_EVAL_WORKER";
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
if (args.Length == 0 || args[0] != "start" || args.Length > 2)
{
    Console.Error.WriteLine("Usage: eval start [workspace]; pass the worker prompt on stdin.");
    return 64;
}
if (Environment.GetEnvironmentVariable(WorkerFlag) == "1")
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
var output = Directory.CreateTempSubdirectory("copilot-eval-");
var tracePath = Path.Combine(output.FullName, "events.jsonl");
var stderrPath = Path.Combine(output.FullName, "worker.stderr");
var processInfo = new ProcessStartInfo(OperatingSystem.IsWindows() ? "copilot.exe" : "copilot")
{
    WorkingDirectory = workspace,
    UseShellExecute = false,
    RedirectStandardOutput = true,
    RedirectStandardError = true,
};
processInfo.Environment[WorkerFlag] = "1";
processInfo.ArgumentList.Add("-p");
processInfo.ArgumentList.Add(prompt + "\n\nBefore finishing, verify the result. State what you checked and what remains uncertain.");
processInfo.ArgumentList.Add("--output-format");
processInfo.ArgumentList.Add("json");

const int TimeoutSeconds = 300;
var timer = Stopwatch.StartNew();
int? workerExitCode = null;
string? error = null;
var telemetry = new CopilotTelemetry();
using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(TimeoutSeconds));
using var process = new Process { StartInfo = processInfo };
async Task CaptureTrace()
{
    await using var trace = File.CreateText(tracePath);
    while (await process.StandardOutput.ReadLineAsync() is { } line)
    {
        await trace.WriteLineAsync(line);
        telemetry.RecordLine(line);
    }
}
async Task CaptureErrors()
{
    await using var log = File.Create(stderrPath);
    await process.StandardError.BaseStream.CopyToAsync(log);
}
try
{
    if (!process.Start())
        throw new InvalidOperationException("Could not start Copilot CLI.");
    var capture = Task.WhenAll(CaptureTrace(), CaptureErrors());
    try { await process.WaitForExitAsync(cancellation.Token); }
    catch (OperationCanceledException)
    {
        error = "Copilot exceeded the five-minute run timeout.";
        if (!process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
        }
        await process.WaitForExitAsync();
    }
    workerExitCode = process.ExitCode;
    await capture;
}
catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
{
    error = ex.Message;
}
var report = new RunReport(
    SchemaVersion: 2,
    Workspace: workspace,
    WorkerExitCode: workerExitCode,
    Error: error,
    ElapsedMs: timer.ElapsedMilliseconds,
    WorkerAnswer: telemetry.WorkerAnswer,
    TracePath: File.Exists(tracePath) ? tracePath : null,
    StderrPath: File.Exists(stderrPath) ? stderrPath : null,
    Acceptance: "not_configured",
    Coverage: "Copilot CLI-emitted events only; no filesystem audit or per-agent attribution.",
    Telemetry: telemetry.Snapshot());
Console.WriteLine(JsonSerializer.Serialize(report, json));
return error == null && workerExitCode == 0 ? 0 : 1;

