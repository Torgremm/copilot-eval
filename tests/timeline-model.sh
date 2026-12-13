#!/usr/bin/env bash
set -eu
root=$(cd "$(dirname "$0")/.." && pwd)
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
cat > "$scratch/TimelineFixture.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup>
  <ItemGroup><Compile Include="$root/RunTimeline.cs" Link="RunTimeline.cs" /><Compile Include="Program.cs" /></ItemGroup>
</Project>
EOF
cat > "$scratch/Program.cs" <<'CS'
internal sealed record ToolCall(string ToolCallId, string? ToolName, string[] Paths, string? StartedAt, string? CompletedAt, bool SawStart, bool SawCompletion, bool? Success);
internal sealed record TelemetryReport(int TotalRecords, int MalformedLines, int UncorrelatedToolEvents, int DuplicateToolEvents, IReadOnlyDictionary<string, int> EventCounts, IReadOnlyList<ToolCall> ToolCalls);

internal static class Program
{
    private static void Main()
    {
var calls = new[]
{
    new ToolCall("a", "view", new[] { "private.txt" }, "2026-12-13T10:00:00Z", "2026-12-13T10:00:03Z", true, true, true),
    new ToolCall("b", "bash", Array.Empty<string>(), "2026-12-13T10:00:01Z", "2026-12-13T10:00:04Z", true, true, false),
    new ToolCall("c", "edit", Array.Empty<string>(), "not-a-date", null, true, false, null),
    new ToolCall("d", "mcp", Array.Empty<string>(), null, "2026-12-13T10:00:05Z", false, true, null),
    new ToolCall("e", "untimed", Array.Empty<string>(), null, null, true, true, null),
};
var telemetry = new TelemetryReport(9, 0, 0, 0, new Dictionary<string, int>(), calls);
var timeline = RunTimelineBuilder.Build(telemetry, 0, 9000);
if (timeline.ProcessOutcome != "process_succeeded" || timeline.WorkerExitCode != 0 || timeline.ProcessElapsedMs != 9000) throw new Exception("process status");
if (timeline.TimedSpanCount != 2 || timeline.UntimedSpanCount != 3) throw new Exception("timing coverage");
if (timeline.OverlapPairCount != 1) throw new Exception("overlap");
if (timeline.IncompleteSpanCount != 2) throw new Exception("gaps");
if (timeline.Spans.Single(s => s.Tool == "edit").Observation != "start_without_completion" || timeline.Spans.Single(s => s.Tool == "mcp").Observation != "completion_without_start") throw new Exception("unpaired spans");
var text = RunTimelineText.Render(timeline);
if (!text.Contains("not evidence of model thinking time", StringComparison.Ordinal)) throw new Exception("gap caveat");
if (text.Contains("private.txt", StringComparison.Ordinal)) throw new Exception("private path leaked");
if (RunTimelineBuilder.Build(telemetry, 7, 3).ProcessOutcome != "process_failed" || RunTimelineBuilder.Build(telemetry, 7, 3).WorkerExitCode != 7) throw new Exception("failed process");
Console.WriteLine("Timeline fixture checks passed.");
    }
}
CS
dotnet run --project "$scratch/TimelineFixture.csproj" --nologo
