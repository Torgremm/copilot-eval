using System.Text.Json.Serialization;

internal sealed record ModelEvidence(string? Requested, string[] Observed, string Status)
{
    [JsonIgnore]
    public bool CanScore => Status is "not_requested" or "reported_match";

    public static ModelEvidence Create(string? requested, IWorkerTelemetry telemetry)
    {
        var observed = telemetry.ObservedModels;
        var status = requested is null ? "not_requested"
            : observed.Any(model => model != requested) ? "reported_mismatch"
            : observed.Length == 0 || telemetry.MissingModelOnUsage ? "not_observed"
            : "reported_match";
        return new(requested, observed, status);
    }

    public static bool IsLiteralId(string value) =>
        value.Length is > 0 and <= 128 && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/') &&
        !value.Equals("auto", StringComparison.OrdinalIgnoreCase);
}
