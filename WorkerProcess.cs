using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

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
        var hookDirectory = Path.Combine(output.FullName, "tool-hooks");
        Directory.CreateDirectory(hookDirectory);
        CopilotHookInstallation? copilotHooks = null;
        string? hookWarning = null;
        using var process = new Process();

        var timer = Stopwatch.StartNew();
        using var timeout = new CancellationTokenSource(RunTimeout);
        int? exitCode = null;
        string? error = null;
        try
        {
            if (backend == "copilot")
            {
                try { copilotHooks = InstallCopilotHooks(workspace, hookDirectory); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    // Hook setup is optional telemetry. Never fail or broaden the worker run for it.
                    hookWarning = "Copilot hook instrumentation could not be installed safely.";
                }
            }
            process.StartInfo = BuildStartInfo(backend, workspace, prompt, isolateGitContext, model,
                copilot, usagePath, hookDirectory);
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
        finally
        {
            if (copilotHooks is not null && !TryCleanupCopilotHooks(copilotHooks))
            {
                hookWarning = "Copilot hook instrumentation cleanup failed; inspect the workspace before reuse.";
            }
        }

        return new ProcessCapture(exitCode, error, timer.ElapsedMilliseconds,
            File.Exists(tracePath) ? tracePath : null,
            File.Exists(stderrPath) ? stderrPath : null, usagePath, output.FullName,
            ToolHookCapture.Read(hookDirectory, hookWarning));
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
        bool isolateGitContext, string? model, CopilotControls? copilot, string? usagePath,
        string hookDirectory)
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
        if (backend == "codex") AddCodexHookOverrides(info, hookDirectory);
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

    private sealed record CopilotHookInstallation(string FilePath, string GithubDirectory,
        string HooksDirectory, bool CreatedGithubDirectory, bool CreatedHooksDirectory);

    private static CopilotHookInstallation InstallCopilotHooks(string workspace, string captureDirectory)
    {
        var root = Path.GetFullPath(workspace);
        if (!Directory.Exists(root) || IsReparsePoint(root))
            throw new InvalidOperationException("Worker workspace is not a safe directory.");
        var githubDirectory = Path.Combine(root, ".github");
        var hooksDirectory = Path.Combine(githubDirectory, "hooks");
        EnsureSafeDirectoryOrMissing(githubDirectory);
        EnsureSafeDirectoryOrMissing(hooksDirectory);
        var createdGithub = false;
        var createdHooks = false;
        try
        {
            if (!Directory.Exists(githubDirectory))
            {
                Directory.CreateDirectory(githubDirectory);
                createdGithub = true;
            }
            EnsureSafeDirectory(githubDirectory);
            if (!Directory.Exists(hooksDirectory))
            {
                Directory.CreateDirectory(hooksDirectory);
                createdHooks = true;
            }
            EnsureSafeDirectory(hooksDirectory);
            var target = Path.Combine(hooksDirectory, "copilot-eval-tool-observation-" + Guid.NewGuid().ToString("N") + ".json");
            var fullTarget = Path.GetFullPath(target);
            if (!fullTarget.StartsWith(hooksDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidOperationException("Hook config escaped the worker workspace.");
            var hooks = new Dictionary<string, object[]>();
            foreach (var eventName in new[] { "sessionStart", "sessionEnd", "preToolUse", "postToolUse", "postToolUseFailure" })
            {
                var invocation = SelfArguments("copilot", eventName, captureDirectory);
                hooks[eventName] = [new
                {
                    type = "command",
                    exec = invocation.Executable,
                    args = invocation.Arguments,
                    timeoutSec = 2
                }];
            }
            using var file = new FileStream(fullTarget, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(file);
            writer.Write(JsonSerializer.Serialize(new { version = 1, hooks }));
            return new CopilotHookInstallation(fullTarget, githubDirectory, hooksDirectory, createdGithub, createdHooks);
        }
        catch
        {
            TryRemoveCreatedDirectory(hooksDirectory, createdHooks);
            TryRemoveCreatedDirectory(githubDirectory, createdGithub);
            throw;
        }
    }

    private static bool TryCleanupCopilotHooks(CopilotHookInstallation install)
    {
        try
        {
            EnsureSafeDirectory(install.HooksDirectory);
            if (File.Exists(install.FilePath)) File.Delete(install.FilePath);
            if (File.Exists(install.FilePath)) return false;
            if (!TryRemoveCreatedDirectory(install.HooksDirectory, install.CreatedHooksDirectory)) return false;
            if (!TryRemoveCreatedDirectory(install.GithubDirectory, install.CreatedGithubDirectory)) return false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void EnsureSafeDirectoryOrMissing(string path)
    {
        if (File.Exists(path)) throw new InvalidOperationException("Hook config path is not a directory.");
        if (Directory.Exists(path)) EnsureSafeDirectory(path);
    }

    private static void EnsureSafeDirectory(string path)
    {
        if (!Directory.Exists(path) || IsReparsePoint(path))
            throw new InvalidOperationException("Hook config directory is missing or redirected.");
    }

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool TryRemoveCreatedDirectory(string path, bool created)
    {
        if (!created) return true;
        if (!Directory.Exists(path)) return true;
        if (IsReparsePoint(path)) return false;
        if (Directory.EnumerateFileSystemEntries(path).Any()) return false;
        Directory.Delete(path);
        return !Directory.Exists(path);
    }

    private static void AddCodexHookOverrides(ProcessStartInfo info, string captureDirectory)
    {
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add("features.hooks=true");
        foreach (var eventName in new[] { "SessionStart", "SessionEnd", "PreToolUse", "PostToolUse" })
        {
            var invocation = SelfArguments("codex", eventName, captureDirectory);
            var command = ShellCommand(invocation.Executable, invocation.Arguments);
            var commandWindows = WindowsShellCommand(invocation.Executable, invocation.Arguments);
            var toml = "hooks." + eventName + "=[{hooks=[{type=\"command\",command=\"" +
                EscapeToml(command) + "\",commandWindows=\"" + EscapeToml(commandWindows) + "\",timeout=2}]}]";
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(toml);
        }
    }

    private static (string Executable, string[] Arguments) SelfArguments(
        string backend, string eventName, string captureDirectory)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot resolve evaluator executable for tool hooks.");
        var arguments = new List<string>();
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            arguments.Add(Assembly.GetExecutingAssembly().Location);
        arguments.Add("telemetry-hook");
        arguments.Add(backend);
        arguments.Add(eventName);
        arguments.Add(captureDirectory);
        return (executable, arguments.ToArray());
    }

    private static string ShellCommand(string executable, IReadOnlyList<string> arguments)
    {
        static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        return string.Join(" ", new[] { executable }.Concat(arguments).Select(Quote));
    }

    private static string WindowsShellCommand(string executable, IReadOnlyList<string> arguments)
    {
        static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        return "& " + string.Join(" ", new[] { executable }.Concat(arguments).Select(Quote));
    }

    private static string EscapeToml(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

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
    int? ExitCode, string? Error, long ElapsedMs, string? TracePath, string? StderrPath,
    string? CopilotUsagePath, string CaptureDirectory, ToolHookReport ToolHooks);
