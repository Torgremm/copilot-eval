using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Eval.CasePreparation;

/// <summary>
/// Frozen input to an evaluation. The reference commit and check evidence are kept
/// in this private descriptor; use <see cref="ForWorker"/> to make the prompt-only
/// projection exposed to a worker.
/// </summary>
public sealed record CaseDescriptor(
    int SchemaVersion,
    string CaseId,
    string RepositoryPath,
    string BaseCommit,
    string ReferenceCommit,
    string CommitSubject,
    string CommitBody,
    string Prompt,
    string PromptSha256,
    string PromptOrigin,
    string AcceptanceCheckId,
    bool? BaseCheckPassed,
    bool? ReferenceCheckPassed,
    string Qualification,
    DateTimeOffset FrozenAtUtc)
{
    public static CaseDescriptor Freeze(
        ResolvedCommit commit,
        string requirementsPrompt,
        string promptOrigin,
        string acceptanceCheckId = "",
        bool? baseCheckPassed = null,
        bool? referenceCheckPassed = null,
        DateTimeOffset? frozenAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(commit);
        ArgumentException.ThrowIfNullOrWhiteSpace(requirementsPrompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(promptOrigin);

        var prompt = NormalizePrompt(requirementsPrompt);
        var qualification = QualificationResult.Evaluate(
            acceptanceCheckId, baseCheckPassed, referenceCheckPassed);

        return new CaseDescriptor(
            SchemaVersion: 1,
            CaseId: Guid.NewGuid().ToString("N"),
            RepositoryPath: commit.RepositoryPath,
            BaseCommit: commit.BaseCommit,
            ReferenceCommit: commit.ReferenceCommit,
            CommitSubject: commit.Subject,
            CommitBody: commit.Body,
            Prompt: prompt,
            PromptSha256: HashPrompt(prompt),
            PromptOrigin: promptOrigin,
            AcceptanceCheckId: acceptanceCheckId ?? "",
            BaseCheckPassed: baseCheckPassed,
            ReferenceCheckPassed: referenceCheckPassed,
            Qualification: qualification.Status,
            FrozenAtUtc: frozenAtUtc ?? DateTimeOffset.UtcNow);
    }

    /// <summary>Safe worker-facing view: no reference SHA, commit message, or check details.</summary>
    public WorkerCase ForWorker() =>
        new(BaseCommit, Prompt, PromptSha256);

    public async Task SaveNewAsync(string path, CancellationToken cancellationToken = default)
    {
        Validate();
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, CaseJson.Options);
        await using var stream = new FileStream(
            fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 4096, options: FileOptions.Asynchronous | FileOptions.WriteThrough);
        await stream.WriteAsync(bytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    public static async Task<CaseDescriptor> LoadAsync(
        string path, CancellationToken cancellationToken = default)
    {
        await using var stream = File.OpenRead(path);
        var descriptor = await JsonSerializer.DeserializeAsync<CaseDescriptor>(
            stream, CaseJson.Options, cancellationToken)
            ?? throw new InvalidDataException("Case descriptor is empty.");
        descriptor.Validate();
        return descriptor;
    }

    public void Validate()
    {
        if (SchemaVersion != 1) throw new InvalidDataException($"Unsupported case schema version: {SchemaVersion}.");
        ArgumentException.ThrowIfNullOrWhiteSpace(CaseId);
        ArgumentException.ThrowIfNullOrWhiteSpace(BaseCommit);
        ArgumentException.ThrowIfNullOrWhiteSpace(ReferenceCommit);
        ArgumentException.ThrowIfNullOrWhiteSpace(Prompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(PromptOrigin);
        if (!string.Equals(PromptSha256, HashPrompt(NormalizePrompt(Prompt)), StringComparison.Ordinal))
            throw new InvalidDataException("Frozen prompt digest does not match the prompt.");
        var expected = QualificationResult.Evaluate(AcceptanceCheckId, BaseCheckPassed, ReferenceCheckPassed);
        if (!string.Equals(Qualification, expected.Status, StringComparison.Ordinal))
            throw new InvalidDataException("Qualification status does not match its recorded check results.");
    }

    private static string NormalizePrompt(string prompt) =>
        prompt.Replace("\r\n", "\n", StringComparison.Ordinal)
              .Replace('\r', '\n')
              .Trim();

    private static string HashPrompt(string prompt) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prompt))).ToLowerInvariant();
}

public sealed record WorkerCase(string StartingCommit, string Prompt, string PromptSha256);

public sealed record ResolvedCommit(
    string RepositoryPath,
    string BaseCommit,
    string ReferenceCommit,
    string Subject,
    string Body);

public sealed record QualificationResult(string Status, string? Reason)
{
    public static QualificationResult Evaluate(
        string? checkId, bool? basePassed, bool? referencePassed)
    {
        if (string.IsNullOrWhiteSpace(checkId) || basePassed is null || referencePassed is null)
            return new("ungraded", "An independent check has not produced results for both revisions.");
        if (basePassed == false && referencePassed == true)
            return new("qualified", null);
        return new("rejected", "The independent check must fail on the base and pass on the reference.");
    }
}

internal static class CaseJson
{
    internal static readonly JsonSerializerOptions Options =
        new(JsonSerializerDefaults.Web) { WriteIndented = true };
}

/// <summary>
/// Read-only Git metadata resolver. It never checks out code or executes repository
/// scripts. The caller must provide an explicit base for a root commit.
/// </summary>
public sealed class GitCaseResolver
{
    private readonly string repositoryPath;

    public GitCaseResolver(string repositoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
        this.repositoryPath = Path.GetFullPath(repositoryPath);
        if (!Directory.Exists(this.repositoryPath))
            throw new DirectoryNotFoundException(this.repositoryPath);
    }

    public async Task<ResolvedCommit> ResolveAsync(
        string reference, string? explicitBase = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        var referenceSha = await Git("rev-parse", "--verify", $"{reference}^{{commit}}", cancellationToken);
        referenceSha = RequireFullSha(referenceSha, "reference");

        var parentsLine = await Git("rev-list", "--parents", "-n", "1", referenceSha, cancellationToken);
        var revisions = parentsLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (revisions.Length == 0 || revisions[0] != referenceSha)
            throw new InvalidDataException("Git returned an unexpected commit record.");

        string baseSha;
        if (!string.IsNullOrWhiteSpace(explicitBase))
        {
            baseSha = RequireFullSha(
                await Git("rev-parse", "--verify", $"{explicitBase}^{{commit}}", cancellationToken), "base");
        }
        else
        {
            if (revisions.Length < 2)
                throw new InvalidOperationException("The reference has no parent; supply an explicit --base.");
            baseSha = RequireFullSha(revisions[1], "base");
        }

        if (baseSha == referenceSha)
            throw new InvalidOperationException("Base and reference must be different commits.");

        var ancestor = await GitExitCode(
            cancellationToken, "merge-base", "--is-ancestor", baseSha, referenceSha);
        if (ancestor != 0)
            throw new InvalidOperationException("Base must be an ancestor of the reference commit.");

        var message = await Git("show", "-s", "--format=%s%n%n%b", referenceSha, cancellationToken);
        var splitAt = message.IndexOf('\n');
        var subject = (splitAt < 0 ? message : message[..splitAt]).TrimEnd('\r');
        var body = splitAt < 0 ? "" : message[(splitAt + 1)..].TrimStart('\r', '\n');

        return new ResolvedCommit(
            this.repositoryPath, baseSha, referenceSha, subject, body);
    }

    private async Task<string> Git(string arg1, string arg2, string arg3, CancellationToken cancellationToken)
    {
        var args = new List<string> { arg1, arg2, arg3 };
        return await RunGit(args, cancellationToken);
    }

    private async Task<string> Git(string arg1, string arg2, string arg3, string arg4, CancellationToken cancellationToken)
    {
        var args = new List<string> { arg1, arg2, arg3, arg4 };
        return await RunGit(args, cancellationToken);
    }

    private async Task<string> Git(string arg1, string arg2, string arg3, string arg4, string arg5, CancellationToken cancellationToken)
    {
        var args = new List<string> { arg1, arg2, arg3, arg4, arg5 };
        return await RunGit(args, cancellationToken);
    }

    private async Task<int> GitExitCode(CancellationToken cancellationToken, params string[] args)
    {
        var (_, exitCode) = await RunGitCore(args, cancellationToken);
        return exitCode;
    }

    private async Task<string> RunGit(IReadOnlyCollection<string> args, CancellationToken cancellationToken)
    {
        var (output, exitCode) = await RunGitCore(args, cancellationToken);
        if (exitCode != 0)
            throw new InvalidOperationException($"Git command failed (exit {exitCode}): git {string.Join(' ', args)}");
        return output.TrimEnd('\r', '\n');
    }

    private async Task<(string Output, int ExitCode)> RunGitCore(
        IReadOnlyCollection<string> args, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = repositoryPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["PWD"] = repositoryPath;
        start.Environment.Remove("OLDPWD");
        foreach (var key in new[]
        {
            "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_OBJECT_DIRECTORY",
            "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_INDEX_FILE", "GIT_NAMESPACE",
            "GIT_PREFIX", "GIT_CEILING_DIRECTORIES"
        })
            start.Environment.Remove(key);

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start git.");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = await stdout;
        var error = await stderr;
        if (process.ExitCode != 0 && !args.Contains("--is-ancestor"))
            throw new InvalidOperationException($"Git metadata lookup failed: {error.Trim()}");
        return (output, process.ExitCode);
    }

    private static string RequireFullSha(string value, string name)
    {
        var sha = value.Trim();
        if (sha.Length is not (40 or 64) || sha.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidDataException($"Git did not resolve a full {name} commit SHA.");
        return sha.ToLowerInvariant();
    }
}
