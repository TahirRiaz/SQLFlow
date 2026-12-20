using System.Collections.Frozen;
using SqlFlow.Core.Model;

namespace SqlFlow.DuckDb;

/// <summary>The options the DuckDB reader reads under a flow's <c>source.options</c>. Which it asks for depends on the query it
/// builds, so they are listed here, and <c>DuckDbOptionNamesTests</c> holds the list to the reader's source.</summary>
public static class DuckDbOptionNames
{
    public static readonly FrozenSet<string> All = FrozenSet.ToFrozenSet(
    [
        "cloudAuth", "columns", "defaultColDataType", "deltaTimestamp", "deltaVersion", "extensions", "fileDate.from", "fileDate.hive",
        "fileDate.partitions", "fileDate.pattern", "filter", "format", "hivePartitioning", "incrementalAfterDate",
        WatermarkPredicate.ColumnOption, WatermarkPredicate.KindOption, WatermarkPredicate.ValueOption, "init", "initFromFileDate",
        "initToFileDate", "query", "unionByName",
    ], StringComparer.OrdinalIgnoreCase);

    /// <summary>Those that are on or off: this reader takes <c>true</c> for on and anything else for off.</summary>
    public static readonly FrozenSet<string> Switches = FrozenSet.ToFrozenSet(["hivePartitioning", "unionByName"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The options the reader reads, and those of <paramref name="source"/> whose value it would take for off though it
    /// does not say so (<c>yes</c>, say), with what it wants instead.</summary>
    public static FrozenSet<string> Read(SourceSpec source, out IReadOnlyDictionary<string, string> unreadValues)
    {
        ArgumentNullException.ThrowIfNull(source);
        unreadValues = source.Options
            .Where(o => Switches.Contains(o.Key) && !string.IsNullOrWhiteSpace(o.Value) && !bool.TryParse(o.Value, out _))
            .ToDictionary(o => o.Key, _ => "true or false", StringComparer.OrdinalIgnoreCase);
        return All;
    }
}
