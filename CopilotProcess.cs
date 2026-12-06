using System.Diagnostics;

internal static class CopilotProcess
{
    public const string WorkerFlag = "COPILOT_EVAL_WORKER";
    private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(5);
    private const string VerificationInstruction =
        "\n\nBefore finishing, verify the result. State what you checked and what remains uncertain.";

    public static async Task<ProcessCapture> RunAsync(
        string workspace, string prompt, Action<string> onStdoutLine)
    {
        var output = Directory.CreateTempSubdirectory("copilot-eval-");
        var tracePath = Path.Combine(output.FullName, "events.jsonl");
        var stderrPath = Path.Combine(output.FullName, "worker.stderr");
        using var process = new Process { StartInfo = BuildStartInfo(workspace, prompt) };

        var timer = Stopwatch.StartNew();
        using var timeout = new CancellationTokenSource(RunTimeout);
        int? exitCode = null;
        string? error = null;
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Could not start Copilot CLI.");

            // Stdout is our only structured telemetry source; stderr is diagnostics only.
            var stdout = CaptureStdoutAsync(process.StandardOutput, tracePath, onStdoutLine);
            var stderr = SaveStderrAsync(process.StandardError.BaseStream, stderrPath);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                error = "Copilot exceeded the five-minute run timeout.";
                await StopAsync(process);
            }

            exitCode = process.ExitCode;
            await Task.WhenAll(stdout, stderr);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            error = ex.Message;
        }

        return new ProcessCapture(exitCode, error, timer.ElapsedMilliseconds,
            File.Exists(tracePath) ? tracePath : null,
            File.Exists(stderrPath) ? stderrPath : null);
    }

    private static ProcessStartInfo BuildStartInfo(string workspace, string prompt)
    {
        var info = new ProcessStartInfo(OperatingSystem.IsWindows() ? "copilot.exe" : "copilot")
        {
            WorkingDirectory = workspace,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.Environment[WorkerFlag] = "1";
        info.ArgumentList.Add("-p");
        info.ArgumentList.Add(prompt + VerificationInstruction);
        info.ArgumentList.Add("--output-format");
        info.ArgumentList.Add("json");
        return info;
    }

    private static async Task CaptureStdoutAsync(
        StreamReader stdout, string tracePath, Action<string> onStdoutLine)
    {
        await using var trace = File.CreateText(tracePath);
        while (await stdout.ReadLineAsync() is { } line)
        {
            await trace.WriteLineAsync(line);
            onStdoutLine(line);
        }
    }

    private static async Task SaveStderrAsync(Stream stderr, string path)
    {
        await using var log = File.Create(path);
        await stderr.CopyToAsync(log);
    }

    private static async Task StopAsync(Process process)
    {
        if (!process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
        }
        await process.WaitForExitAsync();
    }
}

internal sealed record ProcessCapture(
    int? ExitCode, string? Error, long ElapsedMs, string? TracePath, string? StderrPath);
