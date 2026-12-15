using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

internal sealed record CopilotControls(string Executable, int? SoftCreditLimit, bool SaveUsage)
{
    private const string CreditFlag = "--max-ai-credits";
    private const string UsageFlag = "--usage-output-file";

    public void AddArguments(ProcessStartInfo info, string? usagePath)
    {
        if (SoftCreditLimit is { } amount)
        {
            info.ArgumentList.Add(CreditFlag);
            info.ArgumentList.Add(amount.ToString(CultureInfo.InvariantCulture));
        }
        if (SaveUsage)
        {
            info.ArgumentList.Add(UsageFlag);
            info.ArgumentList.Add(usagePath!);
        }
    }

    // Checks the intended CLI binary's interface without sending a prompt.
    // Help text says nothing about authentication or enforcement by the service.
    public async Task RequireAdvertisedFlagsAsync(bool pinnedModel)
    {
        var info = new ProcessStartInfo(Executable)
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add("--help");
        using var child = Process.Start(info) ?? throw new InvalidOperationException("Could not start Copilot help.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string help;
        try
        {
            var stdout = child.StandardOutput.ReadToEndAsync(deadline.Token);
            var stderr = child.StandardError.ReadToEndAsync(deadline.Token);
            await child.WaitForExitAsync(deadline.Token);
            help = await stdout;
            _ = await stderr;
        }
        catch (OperationCanceledException)
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            throw new InvalidOperationException("Copilot CLI help timed out; no worker was started.");
        }
        if (child.ExitCode != 0)
            throw new InvalidOperationException("Copilot CLI help failed; no worker was started.");

        void Require(string flag)
        {
            if (!help.Split('\n').Any(line => line.TrimStart().StartsWith(flag + " ", StringComparison.Ordinal)))
                throw new InvalidOperationException($"Copilot CLI help did not advertise {flag}; no worker was started.");
        }
        if (pinnedModel) Require("--model");
        if (SoftCreditLimit is not null) Require(CreditFlag);
        if (SaveUsage) Require(UsageFlag);
    }
}

internal sealed record CopilotUsageArtifact(string Status, string? Path = null)
{
    private const int MaxBytes = 1024 * 1024;

    public static CopilotUsageArtifact Collect(string source, string target)
    {
        try
        {
            var file = new FileInfo(source);
            if (!file.Exists) return new("missing");
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length is <= 0 or > MaxBytes)
                return new("invalid");
            using var input = file.OpenRead();
            if (!input.CanSeek || input.Length is <= 0 or > MaxBytes) return new("invalid");
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) return new("invalid");
            using var json = JsonDocument.Parse(bytes);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return new("invalid");
            File.WriteAllBytes(target, bytes);
            return new("captured", target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new("invalid");
        }
    }
}
