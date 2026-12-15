using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// A trusted caller starts the grader separately. Only allowlisted source bytes
/// cross this channel. Never run a project, test executable or shell from a case.
/// </summary>
internal sealed class BehaviorGrader : IDisposable
{
    private const int MaxInputBytes = 2 * 1024 * 1024;
    private const int MaxReplyBytes = 1024;
    private readonly AnonymousPipeClientStream requests;
    private readonly AnonymousPipeClientStream responses;
    private readonly ReplayCheckSpec check;
    private readonly string[] paths;

    public BehaviorGrader(string requestHandle, string replyHandle, ReplayCheckSpec check)
    {
        this.check = check;
        paths = check.AllowedPaths!.ToArray();
        requests = OpenPrivatePipe(PipeDirection.Out, requestHandle);
        try { responses = OpenPrivatePipe(PipeDirection.In, replyHandle); }
        catch { requests.Dispose(); throw; }
    }

    // The grading parent explicitly inherits two descriptors into eval, not
    // into its Git/worker children. Do not trust inherited default flags.
    private static AnonymousPipeClientStream OpenPrivatePipe(PipeDirection direction, string handle)
    {
        if (!long.TryParse(handle, out var number) || number < 3)
            throw new InvalidDataException("Expected a caller-provided anonymous pipe handle.");
        var pipe = new AnonymousPipeClientStream(direction, handle);
        var value = pipe.SafePipeHandle.DangerousGetHandle();
        const int SetFd = 2, CloseOnExec = 1;
        const uint InheritFlag = 1;
        var ok = OperatingSystem.IsWindows()
            ? SetHandleInformation(value, InheritFlag, 0)
            : SetDescriptorFlags(value.ToInt32(), SetFd, CloseOnExec) == 0;
        if (ok) return pipe;
        pipe.Dispose();
        throw new IOException("Could not prevent grader pipe inheritance.");
    }

    [DllImport("libc", EntryPoint = "fcntl")]
    private static extern int SetDescriptorFlags(int fd, int command, int flags);

    [DllImport("kernel32.dll")]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    public void Dispose()
    {
        requests.Dispose();
        responses.Dispose();
    }

    public static void Validate(ReplayCheckSpec check)
    {
        var files = check.AllowedPaths;
        if (check.Assertions is not null || files is null || files.Count is < 1 or > 64 ||
            files.Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
            throw new InvalidDataException("Behavior checks require 1–64 distinct allowed files and no assertions.");
        foreach (var file in files)
        {
            if (string.IsNullOrWhiteSpace(file) || file.Contains('\\') || file.Contains(':') ||
                file.Split('/').Any(p => p is "" or "." or ".." || p.EndsWith('.') ||
                    p.EndsWith(' ') || p.Equals(".git", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Behavior inputs must be exact relative file paths, separated by '/'.");
        }
    }

    // Keep one connection for base, reference and attempts. Do not reconnect to
    // a replacement endpoint after the worker has been given control.
    public async Task<CheckOutcome> EvaluateAsync(string workspace)
    {
        var input = new Dictionary<string, byte[]>();
        var remaining = MaxInputBytes;
        foreach (var path in paths)
        {
            var file = ReplayCommand.SafePath(workspace, path);
            // Avoid opening zero-length special files (notably Unix FIFOs).
            if (new FileInfo(file).Length == 0)
            {
                input.Add(path, []);
                continue;
            }
            using var stream = File.OpenRead(file);
            if (!stream.CanSeek || stream.Length > remaining)
                throw new InvalidDataException("Expected bounded regular files (2 MiB total).");
            var data = new byte[(int)stream.Length];
            stream.ReadExactly(data);
            remaining -= data.Length;
            input.Add(path, data);
        }

        var nonce = Guid.NewGuid().ToString("N");
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, nonce, checkId = check.Id, files = input });
        return await ExchangeAsync(payload, nonce).WaitAsync(TimeSpan.FromMinutes(2));
    }

    private async Task<CheckOutcome> ExchangeAsync(byte[] payload, string nonce)
    {
        await requests.WriteAsync(payload);
        await requests.WriteAsync("\n"u8.ToArray());
        var reply = new byte[MaxReplyBytes];
        for (var i = 0; i < reply.Length; i++)
        {
            await responses.ReadExactlyAsync(reply.AsMemory(i, 1));
            if (reply[i] != '\n') continue;
            var response = JsonSerializer.Deserialize<Reply>(reply.AsSpan(0, i), ReplyOptions);
            if (response is null || response.Version != 1 || response.Nonce != nonce ||
                response.Verdict is not ("pass" or "fail"))
                throw new InvalidDataException("Invalid or unavailable grader verdict; replay cannot be scored.");
            return new CheckOutcome(response.Verdict == "pass", [], "behavior");
        }
        throw new InvalidDataException("Grader response exceeded the protocol limit.");
    }

    private sealed record Reply(int Version, string Nonce, string Verdict);
    private static readonly JsonSerializerOptions ReplyOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };
}

/// <summary>
/// Compare complete workspace contents without consulting the worker's Git
/// index, config, hooks or ignore rules. Exclude only the synthetic .git root.
/// </summary>
internal static class WorkspaceFiles
{
    public static Dictionary<string, string> Snapshot(string root)
    {
        if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Behavior workspace must not be a link.");
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        Visit(root);
        return files;

        void Visit(string directory)
        {
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if (directory == root && entry.Name == ".git") continue;
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("Behavior grading does not accept links or reparse points.");
                if (entry is DirectoryInfo folder)
                {
                    Visit(folder.FullName);
                    continue;
                }
                var mode = OperatingSystem.IsWindows() ? "" : ((int)entry.UnixFileMode).ToString();
                var hash = "";
                if (((FileInfo)entry).Length > 0)
                {
                    using var stream = File.OpenRead(entry.FullName);
                    hash = Convert.ToHexString(SHA256.HashData(stream));
                }
                var path = Path.GetRelativePath(root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                files.Add(path, mode + ":" + hash);
            }
        }
    }

    public static string[] Changes(Dictionary<string, string> before, string root)
    {
        var after = Snapshot(root);
        return before.Keys.Union(after.Keys, StringComparer.Ordinal)
            .Where(path => before.GetValueOrDefault(path) != after.GetValueOrDefault(path))
            .Order(StringComparer.Ordinal).ToArray();
    }
}
