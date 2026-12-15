using System.Diagnostics;

internal static class WorkerProcess
{
    public const string WorkerFlag = "COPILOT_EVAL_WORKER";
    private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(5);
    private const string VerificationInstruction =
        "\n\nBefore finishing, verify the result. State what you checked and what remains uncertain.";

    public static async Task<ProcessCapture> RunAsync(
        string backend, string workspace, string prompt, Action<string> onStdoutLine,
        bool isolateGitContext = false, string? model = null, CopilotControls? copilot = null)
    {
        var output = Directory.CreateTempSubdirectory("copilot-eval-");
        var tracePath = Path.Combine(output.FullName, "events.jsonl");
        var stderrPath = Path.Combine(output.FullName, "worker.stderr");
        var usagePath = copilot?.SaveUsage == true ? Path.Combine(output.FullName, "copilot-usage.json") : null;
        using var process = new Process();

        var timer = Stopwatch.StartNew();
        using var timeout = new CancellationTokenSource(RunTimeout);
        int? exitCode = null;
        string? error = null;
        try
        {
            process.StartInfo = BuildStartInfo(backend, workspace, prompt, isolateGitContext, model, copilot, usagePath);
            if (!process.Start())
                throw new InvalidOperationException("Could not start the worker CLI.");

            // Stdout is our only structured telemetry source; stderr is diagnostics only.
            var stdout = CaptureStdoutAsync(process.StandardOutput, tracePath, onStdoutLine);
            var stderr = SaveStderrAsync(process.StandardError.BaseStream, stderrPath);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                error = $"{backend} exceeded the five-minute run timeout.";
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
            File.Exists(stderrPath) ? stderrPath : null, usagePath);
    }

    private static string GetExecutable(string backend)
    {
        // Optional native launcher for installations that only add a shell shim to PATH.
        var executable = Environment.GetEnvironmentVariable($"EVAL_{backend.ToUpperInvariant()}_EXECUTABLE");
        if (string.IsNullOrWhiteSpace(executable))
            executable = OperatingSystem.IsWindows() ? backend + ".exe" : backend;
        else if (!Path.IsPathFullyQualified(executable) ||
                 (OperatingSystem.IsWindows() && !Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"EVAL_{backend.ToUpperInvariant()}_EXECUTABLE must be an absolute path to a native executable.");
        return executable;
    }

    public static string ResolveCopilotForPreflight()
    {
        var executable = GetExecutable("copilot");
        if (Path.IsPathFullyQualified(executable)) return executable;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var candidate = Path.Combine(directory, executable);
            if (Path.IsPathFullyQualified(candidate) && File.Exists(candidate)) return candidate;
        }
        throw new InvalidOperationException("No Copilot CLI on absolute PATH; configure EVAL_COPILOT_EXECUTABLE for this runner.");
    }

    private static ProcessStartInfo BuildStartInfo(string backend, string workspace, string prompt,
        bool isolateGitContext, string? model, CopilotControls? copilot, string? usagePath)
    {
        var info = new ProcessStartInfo(copilot?.Executable ?? GetExecutable(backend))
        {
            WorkingDirectory = workspace,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.Environment[WorkerFlag] = "1";
        if (isolateGitContext)
        {
            // Do not inherit ambient shell/repository pointers from the source checkout.
            info.Environment["PWD"] = Path.GetFullPath(workspace);
            info.Environment.Remove("OLDPWD");
            foreach (var key in new[]
            {
                "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_OBJECT_DIRECTORY",
                "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_INDEX_FILE", "GIT_NAMESPACE",
                "GIT_PREFIX", "GIT_CEILING_DIRECTORIES", "GIT_TRACE", "GIT_TRACE_SETUP"
            })
                info.Environment.Remove(key);
        }
        var arguments = backend == "codex"
            ? new[] { "-a", "never", "exec", "--json", "--sandbox", "workspace-write",
                "--skip-git-repo-check", "--", prompt + VerificationInstruction }
            : new[] { "-p", prompt + VerificationInstruction, "--output-format", "json" };
        if (model is not null)
        {
            info.ArgumentList.Add("--model");
            info.ArgumentList.Add(model);
        }
        copilot?.AddArguments(info, usagePath);
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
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
    int? ExitCode, string? Error, long ElapsedMs, string? TracePath, string? StderrPath, string? CopilotUsagePath);
