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
}
