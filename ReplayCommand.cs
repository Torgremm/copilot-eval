using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Eval.CasePreparation;

internal sealed record ReplayCheckSpec(string Id, IReadOnlyList<ReplayFileAssertion>? Assertions = null,
    IReadOnlyList<string>? AllowedPaths = null, string Kind = "files");
internal sealed record ReplayFileAssertion(string Path, string Kind, string? Value = null);
internal sealed record AssertionResult(string Path, string Kind, bool Passed);
internal sealed record CheckOutcome(bool Passed, IReadOnlyList<AssertionResult> Assertions, string Kind = "files");
internal sealed record ReplayAttempt(
    int Number, int? WorkerExitCode, string? Error, long ElapsedMs, string? WorkerAnswer,
    string Grade, string ScopeOutcome, IReadOnlyList<string> ChangedPaths, CheckOutcome? Acceptance, TelemetryReport Telemetry,
    RunTimeline Timeline, string? TracePath, string? StderrPath, ModelEvidence ModelEvidence,
    CopilotUsageArtifact? CopilotUsage);
internal sealed record ReplayReport(
    int SchemaVersion, string CaseId, string Backend, int RequestedRuns,
    string PromptSha256, string Qualification, CheckOutcome? BaseCheck,
    CheckOutcome? ReferenceCheck, IReadOnlyList<ReplayAttempt> Attempts,
    string CaseDescriptorPath, string CoordinatorEvidencePath, DateTimeOffset StartedAtUtc,
    DateTimeOffset FinishedAtUtc, string? RequestedModel, int? RequestedCopilotSoftCreditLimit);

/// <summary>
/// Local, sequential replay orchestration. It snapshots only the requested base with
/// git archive, creates a new synthetic one-commit repository for each worker, and
/// never places the original repository's .git directory or reference commit in a
/// worker checkout. Checks are file assertions or a separately provisioned behavioral grader.
/// </summary>
internal static class ReplayCommand
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        AllowDuplicateProperties = false
    };

    public static async Task<int> RunAsync(string[] args)
    {
        if (!TryParse(args, out var options, out var error))
        {
            Console.Error.WriteLine(error);
            return 64;
        }

        CopilotControls? copilot = null;
        if (options.CopilotSoftCredits is not null || options.SaveCopilotUsage)
        {
            copilot = new(WorkerProcess.ResolveCopilotForPreflight(), options.CopilotSoftCredits, options.SaveCopilotUsage);
            await copilot.RequireAdvertisedFlagsAsync(pinnedModel: options.Model is not null);
        }

        var started = DateTimeOffset.UtcNow;
        var repo = Path.GetFullPath(options.Repository ?? ".");
        ReplayCheckSpec? check = null;
        if (options.CheckFile is not null)
        {
            var checkPath = Path.GetFullPath(options.CheckFile);
            EnsureOutsideRepository(repo, checkPath, "Acceptance check file");
            check = JsonSerializer.Deserialize<ReplayCheckSpec>(await File.ReadAllTextAsync(checkPath), Json)
                ?? throw new InvalidDataException("Acceptance check file is empty.");
            ValidateCheck(check);
        }

        if ((check?.Kind == "behavior") != (options.RequestHandle is not null))
            throw new InvalidDataException("A behavior check and --grader-pipes must be supplied together.");
        using var grader = options.RequestHandle is null ? null :
            new BehaviorGrader(options.RequestHandle, options.ReplyHandle!, check!);

        Task<CheckOutcome> CheckAsync(string workspace) =>
            grader?.EvaluateAsync(workspace) ?? Task.FromResult(Evaluate(check!, workspace));

        var resolved = await new GitCaseResolver(repo).ResolveAsync(options.Reference, options.Base);
        string prompt;
        string origin;
        if (options.PromptFile is not null)
        {
            var promptPath = Path.GetFullPath(options.PromptFile);
            prompt = await File.ReadAllTextAsync(promptPath);
            origin = "requirements-file";
        }
        else
        {
            prompt = string.Join("\n\n", new[] { resolved.Subject, resolved.Body }
                .Where(part => !string.IsNullOrWhiteSpace(part))).Trim();
            origin = "commit-message-draft";
        }

        if (string.IsNullOrWhiteSpace(prompt))
            throw new InvalidOperationException("No requirements prompt is available. Supply --prompt-file or a commit message.");

        Console.Error.WriteLine("Frozen worker prompt preview (review for requirements-only wording and solution leakage):");
        Console.Error.WriteLine("-----");
        Console.Error.WriteLine(prompt);
        Console.Error.WriteLine("-----");
        if (!options.AcceptPrompt)
        {
            Console.Error.Write("Run this exact prompt? Type 'yes' to continue: ");
            var approval = await Console.In.ReadLineAsync();
            if (!string.Equals(approval, "yes", StringComparison.Ordinal))
                throw new InvalidOperationException("Prompt was not approved; no worker was started.");
        }

        var qualificationRoot = Path.Combine(Path.GetTempPath(), "copilot-eval-qualification-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(qualificationRoot);
        var reportRoot = Path.GetFullPath(options.ReportDirectory ??
            Path.Combine(repo, ".copilot-eval", "runs", DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]));
        Directory.CreateDirectory(reportRoot);

        try
        {
            CheckOutcome? baseline = null;
            CheckOutcome? reference = null;
            if (check is not null)
            {
                var baseWorkspace = Path.Combine(qualificationRoot, "base");
                var referenceWorkspace = Path.Combine(qualificationRoot, "reference");
                await CreateSnapshotAsync(repo, resolved.BaseCommit, baseWorkspace, makeGitRepository: false);
                await CreateSnapshotAsync(repo, resolved.ReferenceCommit, referenceWorkspace, makeGitRepository: false);
                baseline = await CheckAsync(baseWorkspace);
                reference = await CheckAsync(referenceWorkspace);
            }

            var caseDescriptor = CaseDescriptor.Freeze(
                resolved,
                prompt,
                origin,
                check?.Id ?? "",
                baseline?.Passed,
                reference?.Passed,
                started);
            await caseDescriptor.SaveNewAsync(Path.Combine(reportRoot, "case.json"));
            var qualification = caseDescriptor.Qualification;
            var attempts = new List<ReplayAttempt>(options.Runs);

            // An invalid behavior case must never consume a paid worker attempt.
            var runs = grader is not null && qualification != "qualified" ? 0 : options.Runs;
            for (var number = 1; number <= runs; number++)
            {
                var workerRoot = Path.Combine(Path.GetTempPath(), "copilot-eval-worker-" + Guid.NewGuid().ToString("N"));
                var workspace = Path.Combine(workerRoot, "workspace");
                Directory.CreateDirectory(workerRoot);
                try
                {
                    await CreateSnapshotAsync(repo, resolved.BaseCommit, workspace, makeGitRepository: true);
                    var startingSha = grader is null ? (await RunProcessOutputAsync("git", workspace, ["rev-parse", "HEAD"])).Trim() : null;
                    var before = grader is null ? null : WorkspaceFiles.Snapshot(workspace);
                    IWorkerTelemetry telemetry = options.Backend == "codex"
                        ? new CodexTelemetry()
                        : new CopilotTelemetry();
                    var capture = await WorkerProcess.RunAsync(options.Backend, workspace, prompt, telemetry.RecordLine,
                        isolateGitContext: true, model: options.Model, copilot: copilot);
                    var modelEvidence = ModelEvidence.Create(options.Model, telemetry);
                    var attemptDirectory = Path.Combine(reportRoot, $"run-{number:D2}");
                    Directory.CreateDirectory(attemptDirectory);
                    var tracePath = CopyArtifact(capture.TracePath, attemptDirectory, "events.jsonl");
                    var stderrPath = CopyArtifact(capture.StderrPath, attemptDirectory, "worker.stderr");
                    var usage = capture.CopilotUsagePath is { } usagePath
                        ? CopilotUsageArtifact.Collect(usagePath, Path.Combine(attemptDirectory, "copilot-usage.json"))
                        : null;
                    var hasRequestedUsage = usage is null or { Status: "captured" };
                    CleanupCapture(capture);
                    var observation = telemetry.Snapshot();
                    var changedPaths = before is null
                        ? await ReadChangedPathsAsync(workspace, startingSha!)
                        : WorkspaceFiles.Changes(before, workspace);
                    CheckOutcome? acceptance = null;
                    var scopeOutcome = ScopeOutcome(check, changedPaths);
                    var grade = "ungraded";
                    if (check is not null && qualification == "qualified")
                    {
                        // Never send an out-of-scope behavior patch for execution.
                        if (grader is null || scopeOutcome == "pass")
                            acceptance = await CheckAsync(workspace);
                        if (scopeOutcome != "not_configured" && modelEvidence.CanScore && hasRequestedUsage)
                        {
                            var workerSucceeded = capture.Error is null && capture.ExitCode == 0 && !telemetry.TurnFailed;
                            grade = workerSucceeded && acceptance?.Passed == true && scopeOutcome == "pass"
                                ? "accepted" : "rejected";
                        }
                    }

                    var timeline = RunTimelineBuilder.Build(observation, capture.ExitCode, capture.ElapsedMs);
                    attempts.Add(new ReplayAttempt(
                        number, capture.ExitCode, capture.Error ?? (telemetry.TurnFailed ? "Worker reported a failed turn." : null),
                        capture.ElapsedMs, telemetry.WorkerAnswer, grade, scopeOutcome, changedPaths, acceptance, observation,
                        timeline, tracePath, stderrPath, modelEvidence, usage));
                    // Do not repeat a pinned attempt with missing or contradictory evidence.
                    if (!modelEvidence.CanScore || !hasRequestedUsage) break;
                }
                finally
                {
                    if (Directory.Exists(workerRoot)) Directory.Delete(workerRoot, recursive: true);
                }
            }

            var report = new ReplayReport(
                1, caseDescriptor.CaseId, options.Backend, options.Runs,
                caseDescriptor.PromptSha256, qualification, baseline, reference,
                attempts, Path.Combine(reportRoot, "case.json"),
                Path.Combine(reportRoot, "coordinator-evidence.json"), started, DateTimeOffset.UtcNow, options.Model, options.CopilotSoftCredits);
            var serialized = JsonSerializer.Serialize(report, Json);
            await File.WriteAllTextAsync(Path.Combine(reportRoot, "report.json"), serialized);
            await File.WriteAllTextAsync(Path.Combine(reportRoot, "coordinator-evidence.json"), serialized);
            Console.WriteLine(serialized);
            return 0;
        }
        finally
        {
            if (Directory.Exists(qualificationRoot))
                Directory.Delete(qualificationRoot, recursive: true);
        }
    }

    private static bool TryParse(string[] args, out Options options, out string error)
    {
        options = new Options();
        error = "Usage: eval replay <commit> [--base <sha>] [--repo <path>] [--prompt-file <path>] [--check-file <json>] [--grader-pipes <write-handle> <read-handle>] [--backend codex|copilot] [--model <model-id>] [--copilot-soft-credits <integer>=30] [--save-copilot-usage] [--runs 1..5] [--report-dir <path>] [--accept-prompt]";
        var usage = error;
        if (args.Length < 2 || args[0] != "replay") return false;
        options.Reference = args[1];
        for (var i = 2; i < args.Length; i++)
        {
            string Value() => ++i < args.Length ? args[i] : throw new ArgumentException(usage);
            switch (args[i])
            {
                case "--base": options.Base = Value(); break;
                case "--repo": options.Repository = Value(); break;
                case "--prompt-file": options.PromptFile = Value(); break;
                case "--check-file": options.CheckFile = Value(); break;
                case "--grader-pipes":
                    options.RequestHandle = Value();
                    options.ReplyHandle = Value();
                    break;
                case "--report-dir": options.ReportDirectory = Value(); break;
                case "--backend":
                    options.Backend = Value();
                    if (options.Backend is not ("copilot" or "codex")) return false;
                    break;
                case "--model":
                    if (options.Model is not null) return false;
                    options.Model = Value();
                    if (!ModelEvidence.IsLiteralId(options.Model)) return false;
                    break;
                case "--copilot-soft-credits":
                    if (options.CopilotSoftCredits is not null ||
                        !int.TryParse(Value(), System.Globalization.NumberStyles.None,
                            System.Globalization.CultureInfo.InvariantCulture, out var credits) || credits < 30)
                        return false;
                    options.CopilotSoftCredits = credits;
                    break;
                case "--save-copilot-usage":
                    if (options.SaveCopilotUsage) return false;
                    options.SaveCopilotUsage = true;
                    break;
                case "--runs":
                    if (!int.TryParse(Value(), out var runs) || runs is < 1 or > 5) return false;
                    options.Runs = runs;
                    break;
                case "--accept-prompt": options.AcceptPrompt = true; break;
                default: return false;
            }
        }
        if (options.Backend != "copilot" && (options.CopilotSoftCredits is not null || options.SaveCopilotUsage))
        {
            error = "Credit and usage options are only supported by the Copilot backend.";
            return false;
        }
        return true;
    }

    private static void ValidateCheck(ReplayCheckSpec check)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(check.Id);
        if (check.Kind == "behavior")
        {
            BehaviorGrader.Validate(check);
            return;
        }
        if (check.Kind != "files") throw new InvalidDataException("Unknown acceptance check kind.");
        if (check.Assertions is null || check.Assertions.Count == 0) throw new InvalidDataException("Acceptance check must contain at least one assertion.");
        foreach (var assertion in check.Assertions)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(assertion.Path);
            if (assertion.Kind is not ("file_exists" or "file_contains" or "file_not_contains"))
                throw new InvalidDataException($"Unsupported check kind: {assertion.Kind}");
            if (assertion.Kind != "file_exists" && assertion.Value is null)
                throw new InvalidDataException($"Check {assertion.Kind} requires a value.");
            EnsureRelativePath(assertion.Path);
        }
        if (check.AllowedPaths is not null)
            foreach (var allowed in check.AllowedPaths) EnsureRelativePath(allowed);
    }

    private static string ScopeOutcome(ReplayCheckSpec? check, IReadOnlyList<string> changedPaths)
    {
        if (check?.AllowedPaths is null) return "not_configured";
        if (check.Kind == "behavior")
            return changedPaths.All(path => check.AllowedPaths.Contains(path, StringComparer.Ordinal)) ? "pass" : "fail";
        return changedPaths.All(path => check.AllowedPaths.Any(allowed =>
            path.Equals(allowed, StringComparison.Ordinal) ||
            path.StartsWith(allowed.TrimEnd('/') + "/", StringComparison.Ordinal)))
            ? "pass" : "fail";
    }

    private static async Task<IReadOnlyList<string>> ReadChangedPathsAsync(string workspace, string startingSha)
    {
        var changed = (await RunProcessOutputAsync("git", workspace, ["diff", "--name-only", "-z", startingSha]))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var untracked = (await RunProcessOutputAsync("git", workspace, ["ls-files", "--others", "-z"]))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return changed.Concat(untracked).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    private static CheckOutcome Evaluate(ReplayCheckSpec check, string workspace)
    {
        var results = new List<AssertionResult>();
        foreach (var assertion in check.Assertions!)
        {
            var path = SafePath(workspace, assertion.Path);
            var exists = File.Exists(path);
            var passed = assertion.Kind switch
            {
                "file_exists" => exists,
                "file_contains" => exists && File.ReadAllText(path).Contains(assertion.Value!, StringComparison.Ordinal),
                "file_not_contains" => !exists || !File.ReadAllText(path).Contains(assertion.Value!, StringComparison.Ordinal),
                _ => false
            };
            results.Add(new AssertionResult(assertion.Path, assertion.Kind, passed));
        }
        return new CheckOutcome(results.All(result => result.Passed), results);
    }

    private static async Task CreateSnapshotAsync(string repo, string sha, string destination, bool makeGitRepository)
    {
        Directory.CreateDirectory(destination);
        var archive = Path.Combine(Path.GetDirectoryName(destination)!, Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            await RunProcessAsync("git", repo, ["archive", "--format=zip", "--output", archive, sha]);
            using var zip = ZipFile.OpenRead(archive);
            foreach (var entry in zip.Entries)
            {
                var target = Path.GetFullPath(Path.Combine(destination, entry.FullName));
                var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
                if (!target.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidDataException("Git archive contains a path outside the snapshot.");
                if (entry.FullName.EndsWith("/", StringComparison.Ordinal))
                {
                    Directory.CreateDirectory(target);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await using var source = entry.Open();
                await using var output = File.Create(target);
                await source.CopyToAsync(output);
            }

            if (makeGitRepository)
            {
                await RunProcessAsync("git", destination, ["init", "--quiet"]);
                await RunProcessAsync("git", destination, ["add", "--force", "--all"]);
                await RunProcessAsync("git", destination,
                    ["-c", "user.name=Local Evaluator", "-c", "user.email=evaluator@local.invalid",
                     "commit", "--quiet", "--allow-empty", "-m", "Evaluation base snapshot"]);
            }
        }
        finally
        {
            if (File.Exists(archive)) File.Delete(archive);
        }
    }

    private static async Task RunProcessAsync(string executable, string workingDirectory, IReadOnlyList<string> arguments)
    {
        _ = await RunProcessOutputAsync(executable, workingDirectory, arguments);
    }

    private static async Task<string> RunProcessOutputAsync(string executable, string workingDirectory, IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["PWD"] = Path.GetFullPath(workingDirectory);
        start.Environment.Remove("OLDPWD");
        foreach (var key in new[]
        {
            "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_OBJECT_DIRECTORY",
            "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_INDEX_FILE", "GIT_NAMESPACE",
            "GIT_PREFIX", "GIT_CEILING_DIRECTORIES"
        })
            start.Environment.Remove(key);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {executable}.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{executable} failed (exit {process.ExitCode}): {stderr.Trim()}");
        return stdout;
    }

    private static void CleanupCapture(ProcessCapture capture)
    {
        var directory = capture.TracePath is not null ? Path.GetDirectoryName(capture.TracePath)
            : capture.StderrPath is not null ? Path.GetDirectoryName(capture.StderrPath) : null;
        if (directory is not null && Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private static string? CopyArtifact(string? source, string destination, string name)
    {
        if (source is null || !File.Exists(source)) return null;
        var target = Path.Combine(destination, name);
        File.Copy(source, target, overwrite: true);
        return target;
    }

    private static void EnsureOutsideRepository(string repo, string path, string label)
    {
        var relative = Path.GetRelativePath(repo, path);
        if (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException($"{label} must be outside the source repository to keep it out of the archived checkout; this is not a confidentiality boundary.");
    }

    internal static string SafePath(string root, string relative)
    {
        EnsureRelativePath(relative);
        var fullRoot = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!target.StartsWith(fullRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("Check path escapes the workspace.");

        var current = Path.GetFullPath(root);
        foreach (var segment in relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (File.Exists(current) || Directory.Exists(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Checks do not follow symbolic links or reparse points.");
        }
        return target;
    }

    private static void EnsureRelativePath(string relative)
    {
        if (relative.Contains('\0') || Path.IsPathRooted(relative) || relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
                .Any(segment => segment is "." or ".."))
            throw new InvalidDataException("Check paths must be normalized relative paths.");
    }

    private sealed class Options
    {
        public string Reference { get; set; } = "";
        public string? Base { get; set; }
        public string? Repository { get; set; }
        public string? PromptFile { get; set; }
        public string? RequestHandle { get; set; }
        public string? ReplyHandle { get; set; }
        public string? CheckFile { get; set; }
        public string? ReportDirectory { get; set; }
        public string Backend { get; set; } = "copilot";
        public string? Model { get; set; } = null;
        public int? CopilotSoftCredits { get; set; }
        public bool SaveCopilotUsage { get; set; }
        public int Runs { get; set; } = 3;
        public bool AcceptPrompt { get; set; }
    }
}
