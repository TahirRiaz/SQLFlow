using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SqlFlow.Core.Ingestion;

/// <summary>Why a key match withheld its action (<see cref="MatchKeyOutcome.Withheld"/>), by the names run.json and the note keep.</summary>
public static class MatchKeyWithheldReasons
{
    /// <summary>More of the target would have been marked or deleted than the threshold allows.</summary>
    public const string Threshold = "threshold";

    /// <summary>The source's keys read none, on a run given a threshold of its own, which no threshold lets through.</summary>
    public const string EmptySource = "empty-source";
}

/// <summary>
/// What one run's key match (deleted-row detection, <see cref="MatchKeyPolicy"/>) came to, as the run's result keeps it: the
/// threshold it was held to and where that came from, what it compared, and whether it acted or withheld its action. Read from
/// run.json by anyone asking why a key match marked or deleted nothing.
/// </summary>
public sealed record MatchKeyOutcome
{
    /// <summary><c>tag</c> (mark deleted) or <c>delete</c>.</summary>
    public required string Action { get; init; }

    /// <summary>The share of the target, 0 to 100, the run's key match was allowed to mark or delete.</summary>
    public required int ThresholdPercent { get; init; }

    /// <summary>The document's <c>matchKeys.thresholdPercent</c>, which the run kept or was given another in place of.</summary>
    public required int FlowThresholdPercent { get; init; }

    /// <summary>True when the run gave the key match a threshold of its own (<c>matchKeysThresholdPercent</c>, <c>matchKeysThresholdRows</c>).</summary>
    public bool ThresholdFromRun { get; init; }

    /// <summary>The most rows the run's key match was allowed to mark or delete, whatever their share
    /// (<c>matchKeysThresholdRows</c>); null when the run gave no such bound.</summary>
    public long? ThresholdRows { get; init; }

    /// <summary>Distinct keys the source's key read landed.</summary>
    public required long SourceKeys { get; init; }

    /// <summary>The rows the key match weighed before the action: the target's rows within its filter, and when it marks, only
    /// those not marked yet (and within its ignore window). The threshold holds the share of them the candidates are.</summary>
    public required long TotalRows { get; init; }

    /// <summary>Target rows whose key the source no longer holds: the rows the action would mark or delete.</summary>
    public required long CandidateRows { get; init; }

    /// <summary>Rows the action marked or deleted; 0 when it withheld its action.</summary>
    public required long AffectedRows { get; init; }

    /// <summary>Marked rows whose key is back in the source, unmarked whatever the threshold.</summary>
    public required long ResurrectedRows { get; init; }

    /// <summary>Why the key match withheld its action (<see cref="MatchKeyWithheldReasons"/>); null when it acted.</summary>
    public string? Withheld { get; init; }

    /// <summary>The share of the weighed rows the candidates are, to one decimal.</summary>
    [JsonIgnore]
    public double CandidatePercent => TotalRows > 0 ? Math.Round(CandidateRows * 100.0 / TotalRows, 1) : 0;

    private static readonly JsonSerializerOptions ResultOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The key match a run's result keeps (<c>result.matchKeys</c> of run.json, as the catalog projects the result), or null
    /// when the result holds none: the run ran no key match, failed before it, or its result was too large to keep. A
    /// <c>matchKeys</c> that is not an outcome this engine wrote is a <see cref="SqlFlowException"/> naming the run's result.
    /// </summary>
    public static MatchKeyOutcome? FromRunResult(string? resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(resultJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "matchKeys", StringComparison.OrdinalIgnoreCase))
                {
                    return property.Value.ValueKind == JsonValueKind.Object
                        ? property.Value.Deserialize<MatchKeyOutcome>(ResultOptions)
                        : null;
                }
            }

            return null;
        }
        catch (JsonException ex)
        {
            throw new SqlFlowException($"The run's result does not hold a key match outcome this engine reads: {ex.Message}", ex);
        }
    }
}

/// <summary>
/// The note a key match that withheld its action leaves on its target table, as an extended property named
/// <see cref="PropertyName"/>, and takes off when a later key match acts: until then the table's deleted marks are incomplete,
/// and whoever reads them (a downstream flow, a person in a query window) can tell by asking the table. One JSON object, which
/// <see cref="ToJson"/> writes and <see cref="TryParse"/> reads.
/// </summary>
public sealed record MatchKeyNote
{
    /// <summary>The extended property on the target table that holds the note.</summary>
    public const string PropertyName = "SqlFlow_MatchKeysWithheld";

    /// <summary>The longest flow name a note keeps; a longer one is cut, so the note stays within an extended property's bound.</summary>
    public const int MaxFlowLength = 400;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The ingestion flow whose key match withheld its action.</summary>
    public required string Flow { get; init; }

    /// <summary>The run whose key match withheld it.</summary>
    public required Guid RunId { get; init; }

    /// <summary>When it did, UTC.</summary>
    public required DateTime AtUtc { get; init; }

    /// <summary><c>tag</c> or <c>delete</c>.</summary>
    public required string Action { get; init; }

    /// <summary>Why (<see cref="MatchKeyWithheldReasons"/>).</summary>
    public required string Reason { get; init; }

    /// <summary>The rows it would have marked or deleted.</summary>
    public required long CandidateRows { get; init; }

    /// <summary>The rows it weighed: the table's rows within its filter, not marked yet when it marks.</summary>
    public required long TotalRows { get; init; }

    /// <summary>The threshold it was held to.</summary>
    public required int ThresholdPercent { get; init; }

    /// <summary>True when that threshold was the run's own rather than the flow's.</summary>
    public bool ThresholdFromRun { get; init; }

    /// <summary>The most rows the run allowed it to mark or delete, when the run gave such a bound (an approval of an earlier
    /// withheld key match gives the rows the person was shown); null otherwise.</summary>
    public long? ThresholdRows { get; init; }

    /// <summary>The note as the extended property holds it.</summary>
    public string ToJson()
        => JsonSerializer.Serialize(Flow.Length > MaxFlowLength ? this with { Flow = Flow[..MaxFlowLength] } : this, JsonOptions);

    /// <summary>
    /// Reads a note an extended property holds; false, with <paramref name="note"/> null and <paramref name="problem"/> saying why,
    /// when the text is not a note this engine wrote (edited by hand, or written by a later version that changed its shape).
    /// </summary>
    public static bool TryParse(string? json, out MatchKeyNote? note, out string? problem)
    {
        note = null;
        problem = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            problem = $"the extended property {PropertyName} is empty";
            return false;
        }

        try
        {
            note = JsonSerializer.Deserialize<MatchKeyNote>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            problem = $"the extended property {PropertyName} is not a note SQLFlow's key match wrote: {ex.Message}";
            return false;
        }

        if (note is null || string.IsNullOrWhiteSpace(note.Flow) || note.TotalRows < 0 || note.CandidateRows < 0 || note.ThresholdRows < 0)
        {
            note = null;
            problem = $"the extended property {PropertyName} is not a note SQLFlow's key match wrote";
            return false;
        }

        return true;
    }

    /// <summary>The note in a sentence: which run's key match withheld how many of how many rows, and why.</summary>
    public string Describe()
    {
        var share = TotalRows > 0 ? CandidateRows * 100.0 / TotalRows : 0;
        var verb = Action == "delete" ? "deletions" : "marks";
        var why = Reason == MatchKeyWithheldReasons.EmptySource
            ? "since the source's keys read none"
            : ThresholdRows is { } rows && CandidateRows > rows
                ? string.Create(CultureInfo.InvariantCulture, $"above the {rows} row(s) its run allowed")
                : string.Create(CultureInfo.InvariantCulture, $"above its {ThresholdPercent}% threshold{(ThresholdFromRun ? " (the run's own)" : string.Empty)}");
        return string.Create(CultureInfo.InvariantCulture,
            $"the key match of {Flow} run {RunId} at {AtUtc:yyyy-MM-dd HH:mm} UTC withheld {CandidateRows} of {TotalRows} {verb} ({share:0.#}%) {why}");
    }
}
