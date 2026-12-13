using System.Globalization;

internal sealed record TimelineSpan(
    int Index,
    string Tool,
    string Observation,
    string Outcome,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    long? DurationMs);

internal sealed record RunTimeline(
    string ProcessOutcome,
    int? WorkerExitCode,
    long ProcessElapsedMs,
    int TimedSpanCount,
    int UntimedSpanCount,
    int OverlapPairCount,
    int IncompleteSpanCount,
    IReadOnlyList<TimelineSpan> Spans);

/// <summary>
/// Builds a backend-neutral view from normalized tool-call observations. This is
/// deliberately not an inference about model reasoning or unobserved activity.
/// </summary>
internal static class RunTimelineBuilder
{
    public static RunTimeline Build(TelemetryReport telemetry, int? workerExitCode, long processElapsedMs)
    {
        ArgumentNullException.ThrowIfNull(telemetry);
        var orderedCalls = telemetry.ToolCalls
            .Select((call, originalIndex) => new
            {
                Call = call,
                OriginalIndex = originalIndex,
                Started = Parse(call.StartedAt),
                Completed = Parse(call.CompletedAt)
            })
            .OrderBy(x => x.Started ?? x.Completed ?? DateTimeOffset.MaxValue)
            .ThenBy(x => x.OriginalIndex)
            .ToArray();

        var spans = new List<TimelineSpan>(orderedCalls.Length);
        foreach (var entry in orderedCalls)
        {
            var call = entry.Call;
            var hasStart = call.SawStart;
            var hasCompletion = call.SawCompletion;
            var elapsed = hasStart && hasCompletion && entry.Started.HasValue &&
                entry.Completed.HasValue && entry.Completed.Value >= entry.Started.Value
                    ? (long?)(entry.Completed.Value - entry.Started.Value).TotalMilliseconds
                    : null;
            var observation = (hasStart, hasCompletion) switch
            {
                (true, true) when elapsed.HasValue => "timed",
                (true, true) => "timing_unavailable",
                (true, false) => "start_without_completion",
                (false, true) => "completion_without_start",
                _ => "no_events"
            };
            var outcome = !hasCompletion ? "pending" : call.Success switch
            {
                true => "success",
                false => "failure",
                null => "unknown"
            };
            spans.Add(new TimelineSpan(
                spans.Count + 1,
                SafeLabel(call.ToolName),
                observation,
                outcome,
                entry.Started,
                entry.Completed,
                elapsed));
        }

        return new RunTimeline(
            workerExitCode switch
            {
                null => "not_started_or_unknown",
                0 => "process_succeeded",
                _ => "process_failed"
            },
            workerExitCode,
            Math.Max(0, processElapsedMs),
            spans.Count(s => s.DurationMs.HasValue),
            spans.Count(s => !s.DurationMs.HasValue),
            CountOverlaps(spans),
            spans.Count(s => s.Observation is "start_without_completion" or "completion_without_start"),
            spans);
    }

    private static DateTimeOffset? Parse(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;

    private static string SafeLabel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "unknown_tool";
        var label = new string(value.Where(c => !char.IsControl(c)).Take(64).ToArray()).Trim();
        return label.Length == 0 ? "unknown_tool" : label;
    }

    private static int CountOverlaps(IReadOnlyList<TimelineSpan> spans)
    {
        var timed = spans.Where(s => s.StartedAt.HasValue && s.CompletedAt.HasValue &&
            s.CompletedAt.Value >= s.StartedAt.Value).ToArray();
        var count = 0;
        for (var i = 0; i < timed.Length; i++)
        for (var j = i + 1; j < timed.Length; j++)
            if (timed[i].StartedAt!.Value < timed[j].CompletedAt!.Value &&
                timed[j].StartedAt!.Value < timed[i].CompletedAt!.Value)
                count++;
        return count;
    }
}

/// <summary>Renders only normalized span labels and timing, never arguments or results.</summary>
internal static class RunTimelineText
{
    public static string Render(RunTimeline timeline)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        var lines = new List<string>
        {
            "Tool timeline (observed events only)",
            $"Process: {timeline.ProcessOutcome} (exit {(timeline.WorkerExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unavailable")}); elapsed: {timeline.ProcessElapsedMs} ms",
            $"Spans: {timeline.Spans.Count}; timed: {timeline.TimedSpanCount}; timing unavailable: {timeline.UntimedSpanCount}; incomplete: {timeline.IncompleteSpanCount}; overlapping pairs: {timeline.OverlapPairCount}"
        };

        foreach (var span in timeline.Spans)
        {
            var start = span.StartedAt?.ToString("HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) ?? "time unavailable";
            var duration = span.DurationMs.HasValue ? $"{span.DurationMs.Value} ms" : "duration unavailable";
            lines.Add($"#{span.Index} {span.Tool} | {span.Observation} | {span.Outcome} | {start} | {duration}");
        }

        lines.Add("Unavailable spans are not evidence of model thinking time. Arguments, results, and paths are omitted from this summary.");
        return string.Join(Environment.NewLine, lines);
    }
}