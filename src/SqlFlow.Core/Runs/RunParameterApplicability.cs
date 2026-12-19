using System.Text.Json.Serialization;

namespace SqlFlow.Core.Runs;

/// <summary>The input control a client renders for one applicable run parameter. Serialized by name so the GUI
/// switches on a stable string, not an ordinal, regardless of the host's global serializer settings.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RunParameterInput
{
    /// <summary>A single on/off toggle (<c>fullLoad</c>, <c>assertionsOnly</c>).</summary>
    Toggle,

    /// <summary>A from/to date-time pair bounding the run (<c>backfillFrom</c> / <c>backfillTo</c>).</summary>
    DateRange,

    /// <summary>A file-name glob narrowing selection (<c>filePattern</c>).</summary>
    Glob,

    /// <summary>A raw SQL predicate fragment appended to a relational source read (<c>sourceFilter</c>). Rendered
    /// as free text because the operator writes it in the SOURCE's dialect, which the client cannot model.</summary>
    SqlPredicate,

    /// <summary>A whole number between <see cref="RunParameterDescriptor.Minimum"/> and
    /// <see cref="RunParameterDescriptor.Maximum"/> standing in for a value the flow's document gives
    /// (<see cref="RunParameterDescriptor.DocumentValue"/>), for this run alone (<c>matchKeysThresholdPercent</c>), or bounding
    /// the run where the document gives nothing (<c>matchKeysThresholdRows</c>).</summary>
    WholeNumber,
}

/// <summary>
/// One run parameter that applies to a flow, carrying the presentation metadata a client needs to render a
/// labelled input with help text. <see cref="Key"/> is the stable identifier the GUI maps back to the trigger
/// request: <c>fullLoad</c>, <c>backfillWindow</c> (the from/to pair), <c>filePattern</c>, <c>sourceFilter</c>,
/// <c>assertionsOnly</c>, <c>matchKeysThresholdPercent</c>, <c>matchKeysThresholdRows</c>. A parameter that stands in for a setting of the flow's document
/// says where the document writes it and the value it gives, so a client shows what the run changes.
/// </summary>
public sealed record RunParameterDescriptor(string Key, RunParameterInput Input, string Label, string Help)
{
    /// <summary>Where the flow's document writes the setting this parameter stands in for (<c>matchKeys.thresholdPercent</c>); null
    /// for a parameter no document key writes.</summary>
    public string? DocumentKey { get; init; }

    /// <summary>The value the flow's document gives that setting, as text; null when it gives none.</summary>
    public string? DocumentValue { get; init; }

    /// <summary>The smallest whole number a <see cref="RunParameterInput.WholeNumber"/> takes.</summary>
    public long? Minimum { get; init; }

    /// <summary>The largest whole number a <see cref="RunParameterInput.WholeNumber"/> takes.</summary>
    public long? Maximum { get; init; }
}

/// <summary>
/// The single source of truth for WHICH run parameters apply to a flow of a given kind, mirroring the engine's own
/// per-kind interpretation (the copy engine's modified-window resolution, and the file/relational/export executors):
/// a copy or file flow takes a date backfill window, a relational ingestion takes an incremental-column window only
/// when it declares a date column, file flows also take a glob, ingestion also takes assertions-only, export takes a
/// window, and the kinds with no selection surface (stored procedure, health check, inventory) take none. A
/// relational ingestion additionally always takes a raw source filter, which needs no declared column, and, when it runs
/// the key match, a threshold of the run's own for it and a bound on the rows it may mark. A client renders exactly this set, so a user is never offered a
/// control the run would ignore or reject.
/// </summary>
public static class RunParameterApplicability
{
    private static readonly RunParameterDescriptor FullLoad = new(
        "fullLoad", RunParameterInput.Toggle, "Full load",
        "Ignore the incremental watermark and process everything the flow selects (a forced full reload).");

    private static readonly RunParameterDescriptor AssertionsOnly = new(
        "assertionsOnly", RunParameterInput.Toggle, "Assertions only",
        "Evaluate the flow's data-quality assertions against the current target and load nothing else.");

    private static readonly RunParameterDescriptor FilePattern = new(
        "filePattern", RunParameterInput.Glob, "File pattern",
        "Restrict this run to files matching a glob, for example orders_2026-03*.json.");

    private static RunParameterDescriptor BackfillWindow(string help)
        => new("backfillWindow", RunParameterInput.DateRange, "Backfill window", help);

    private static readonly RunParameterDescriptor SourceFilter = new(
        "sourceFilter", RunParameterInput.SqlPredicate, "Source filter",
        "Extra predicate ANDed onto the source read for this run, in the source's own SQL dialect and starting "
        + "with AND, for example \"AND pk > 92992\". It replaces the incremental watermark for the run, so it can "
        + "reach rows already below the high-water mark, and needs no declared date column.");

    /// <summary>The key match's threshold for one run, standing in for the document's <paramref name="flowThreshold"/>.</summary>
    private static RunParameterDescriptor MatchKeysThreshold(int flowThreshold) => new(
        "matchKeysThresholdPercent", RunParameterInput.WholeNumber, "Key match threshold, %",
        "The share of the target this run's key match may mark deleted (or delete) before it withholds its action, 0 to 100: "
        + "raise it to let a large removal of source rows through on this run alone. A source read that lands no key is still "
        + "withheld, and schedules keep the flow's value.")
    {
        DocumentKey = "matchKeys.thresholdPercent",
        DocumentValue = flowThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Minimum = 0,
        Maximum = 100,
    };

    /// <summary>The most rows the key match may mark on one run, whatever their share; the document gives no such bound.</summary>
    private static readonly RunParameterDescriptor MatchKeysThresholdRows = new(
        "matchKeysThresholdRows", RunParameterInput.WholeNumber, "Key match, rows at most",
        "The most rows this run's key match may mark deleted (or delete), whatever their share; it withholds its action when more "
        + "would be. Give it with a threshold of 100 to let through exactly the rows a withheld run named, and no more if the "
        + "source has lost others since (Approve on that run's page does this). A source read that lands no key is still withheld.")
    {
        Minimum = 0,
    };

    /// <summary>The applicable parameters for a flow, given its kind and (for relational ingestion) whether it
    /// declares an incremental date column a window can bound and, when it runs the key match, the threshold its document
    /// gives it (<paramref name="matchKeysThresholdPercent"/>, null for a flow that runs none). An unknown kind returns an
    /// empty list.</summary>
    public static IReadOnlyList<RunParameterDescriptor> For(string? flowKind, bool hasIncrementalDateColumn, int? matchKeysThresholdPercent = null)
    {
        switch ((flowKind ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "cpy":
                return
                [
                    FullLoad with { Help = "Copy every file the flow selects, ignoring its modifiedWithinDays window." },
                    BackfillWindow("Copy only files last-modified within this range, overriding the flow's modifiedWithinDays default."),
                ];
            case "file":
                return
                [
                    FullLoad,
                    BackfillWindow("Bound the run to files whose date falls within this range (the init file-date window, inclusive)."),
                    FilePattern,
                ];
            case "ing":
                var ing = new List<RunParameterDescriptor> { FullLoad };
                if (hasIncrementalDateColumn)
                {
                    ing.Add(BackfillWindow("Reload the incremental date column bounded to this range (>= from, < to)."));
                }

                // Unlike the window, this is offered whatever the flow declares: it bounds the read on any column
                // the SOURCE exposes, so a flow with no incremental date column (or one whose watermark sits past
                // the rows being recovered) is still backfillable without a YAML edit.
                ing.Add(SourceFilter);
                ing.Add(AssertionsOnly);

                // Offered only to a flow that runs the key match: on any other, the threshold would apply to nothing.
                if (matchKeysThresholdPercent is { } threshold)
                {
                    ing.Add(MatchKeysThreshold(threshold));
                    ing.Add(MatchKeysThresholdRows);
                }

                return ing;
            case "exp":
                return [BackfillWindow("Export rows whose date falls within this range instead of the flow's default window.")];
            case "api":
                return
                [
                    FullLoad with { Help = "Ignore the stored watermark and re-fetch from the flow's declared bounds or seed." },
                    BackfillWindow("Re-window every date-window iteration to this range, re-fetching that historical slice."),
                ];
            case "sftp":
                return
                [
                    FullLoad with { Help = "Transfer every matched file, ignoring the modifiedWithinDays window." },
                    BackfillWindow("Transfer files whose modified date falls within this range, overriding modifiedWithinDays."),
                ];
            default:
                return [];
        }
    }
}
