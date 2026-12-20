using System.Globalization;
using SqlFlow.Core;
using SqlFlow.Core.Connections;
using SqlFlow.Core.Ingestion;
using SqlFlow.SqlServer.Schema;

namespace SqlFlow.SqlServer.Ingestion;

/// <summary>One chunk of an InitLoad backfill: the WHERE fragment and the full source SELECT for it.</summary>
public sealed record InitLoadSegment(string WhereClause, string Sql);

/// <summary>
/// Plans the chunked source reads for a one-time InitLoad backfill, porting the legacy
/// CommonDB.GetSrcSelectBatched plus Functions.BatchByMonth / BatchByDay / GetKeyRanges. It chunks by month
/// ('M'), day ('D'), or integer key ('K'); date intervals are half-open <c>[start, end+1day)</c>, as are key
/// intervals <c>[lo, hi+1)</c> up to the last, which ends at the key max; a trailing <c>IS NULL</c> segment is always appended so rows with a
/// NULL date/key are not dropped. Only a bound the flow declares leaves rows out. An unset one takes the legacy
/// metadata-SP default as the edge of the chunking (three years back, today, key max 10,000,000; month chunks of
/// size 1), and one more segment reads everything beyond that edge, so a first load that says nothing about its range
/// reads every row. Keys below 0 have no setting of their own and are always read. The date column is the flow's
/// incremental DateColumn (legacy has no separate InitLoad date column). Pure and deterministic given the inputs; the
/// only ambient value is "today", used solely when a bound is unset.
/// </summary>
public static class InitLoadPlanner
{
    private const int DefaultKeyMaxValue = 10_000_000;

    /// <summary>The unit a flow chunks by, as the planner reads it: <c>M</c> when unset, else one of <c>M</c>, <c>D</c>
    /// and <c>K</c>. Anything else is refused: it would plan no read at all, and the run would report success over
    /// nothing.</summary>
    /// <exception cref="SqlFlowException">The unit is none of the three.</exception>
    public static string Unit(InitLoadPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var unit = string.IsNullOrWhiteSpace(policy.BatchBy) ? "M" : policy.BatchBy.Trim().ToUpperInvariant();
        return unit is "M" or "D" or "K"
            ? unit
            : throw new SqlFlowException($"initLoad.batchBy must be M (calendar months), D (days) or K (integer key ranges), got '{policy.BatchBy}'.");
    }

    /// <summary>The chunk width, 1 when unset.</summary>
    /// <exception cref="SqlFlowException">The width is below 1, which would chunk nothing.</exception>
    public static int Size(InitLoadPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var size = policy.BatchSize ?? 1;
        return size >= 1 ? size : throw new SqlFlowException($"initLoad.batchSize must be at least 1, got {size}.");
    }

    public static IReadOnlyList<InitLoadSegment> Plan(IngestionFlow flow, RelationalObject source, IReadOnlyList<SourceProjection> projections, ISourceSqlDialect? dialect = null)
    {
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(projections);
        dialect ??= new SqlServerSourceDialect();

        var by = Unit(flow.InitLoad);
        var size = Size(flow.InitLoad);
        var dateColumn = flow.Incremental.DateColumn;
        var keyColumn = flow.InitLoad.KeyColumn;

        // Trust-boundary validation: legacy would emit broken SQL here; V3 fails fast with a clear message.
        if ((by == "D" || by == "M") && string.IsNullOrWhiteSpace(dateColumn))
        {
            throw new SqlFlowException("InitLoad by date requires Incremental.DateColumn to be set.");
        }

        if (by == "K" && string.IsNullOrWhiteSpace(keyColumn))
        {
            throw new SqlFlowException("InitLoad by key requires InitLoad.KeyColumn to be set.");
        }

        var prefix = BuildPrefix(source, projections, flow.Source.Filter, dialect);
        var segments = new List<InitLoadSegment>();
        void Add(string predicate)
        {
            var where = $" AND ({predicate})";
            segments.Add(new InitLoadSegment(where, prefix + where));
        }

        if (by == "K")
        {
            var keyMax = flow.InitLoad.KeyMaxValue ?? DefaultKeyMaxValue;
            var key = dialect.QuoteIdentifier(keyColumn!);
            Add($"{key} < 0");
            foreach (var (lo, hi) in ChunkRanges.ByKey(0, keyMax, size))
            {
                // Up to the next bucket, so a key of 99.5 is in the bucket of 99; the last ends at the key max itself.
                Add(hi < keyMax ? $"{key} >= {lo} AND {key} < {hi + 1}" : $"{key} >= {lo} AND {key} <= {hi}");
            }

            if (flow.InitLoad.KeyMaxValue is null)
            {
                Add($"{key} > {keyMax}");
            }

            Add($"{key} IS NULL");
            return segments;
        }

        // The edges of the chunking. An unset bound's default follows the declared one, so a range open on one side never
        // turns inside out (a fromDate ahead of today, a toDate more than three years back).
        var today = DateOnly.FromDateTime(DateTime.Today);
        var from = flow.InitLoad.FromDate ?? Earlier(flow.InitLoad.ToDate ?? today, today).AddYears(-3);
        var to = flow.InitLoad.ToDate ?? Later(from, today);
        if (from > to)
        {
            throw new SqlFlowException($"initLoad.fromDate {Date(from)} is after initLoad.toDate {Date(to)}, so the range holds no date.");
        }

        var date = dialect.QuoteIdentifier(dateColumn!);
        if (flow.InitLoad.FromDate is null)
        {
            Add($"{date} < '{Date(from)}'");
        }

        foreach (var (start, end) in by == "M" ? ChunkRanges.ByMonth(from, to, size) : ChunkRanges.ByDay(from, to, size))
        {
            Add($"{date} >= '{Date(start)}' AND {date} < '{Date(end.AddDays(1))}'");
        }

        if (flow.InitLoad.ToDate is null)
        {
            Add($"{date} >= '{Date(to.AddDays(1))}'");
        }

        Add($"{date} IS NULL");
        return segments;
    }

    /// <summary>
    /// The rows a first load reads as one fragment beginning with <c>" AND "</c>: those within the bounds the flow declares,
    /// and those with no date or key. Empty when no bound is declared, and the load reads every row.
    /// </summary>
    public static string DeclaredRange(IngestionFlow flow, ISourceSqlDialect? dialect = null)
    {
        ArgumentNullException.ThrowIfNull(flow);
        dialect ??= new SqlServerSourceDialect();
        var policy = flow.InitLoad;
        var bounds = new List<string>();
        string column;
        if (Unit(policy) == "K")
        {
            column = dialect.QuoteIdentifier(policy.KeyColumn ?? string.Empty);
            if (policy.KeyMaxValue is { } max)
            {
                bounds.Add($"{column} <= {max.ToString(CultureInfo.InvariantCulture)}");
            }
        }
        else
        {
            column = dialect.QuoteIdentifier(flow.Incremental.DateColumn ?? string.Empty);
            if (policy.FromDate is { } from)
            {
                bounds.Add($"{column} >= '{Date(from)}'");
            }

            if (policy.ToDate is { } to)
            {
                bounds.Add($"{column} < '{Date(to.AddDays(1))}'");
            }
        }

        return bounds.Count == 0 ? string.Empty : $" AND (({string.Join(" AND ", bounds)}) OR {column} IS NULL)";
    }

    private static DateOnly Earlier(DateOnly a, DateOnly b) => a < b ? a : b;

    private static DateOnly Later(DateOnly a, DateOnly b) => a > b ? a : b;

    private static string BuildPrefix(RelationalObject source, IReadOnlyList<SourceProjection> projections, string? filter, ISourceSqlDialect dialect)
    {
        // The same projections as the regular source read, so a virtual column's expression is evaluated per chunk.
        var columnList = string.Join(", ", projections.Select(p => p.Render(dialect)));
        var filterClause = string.IsNullOrWhiteSpace(filter) ? string.Empty : " " + filter.Trim();
        return $"SELECT {columnList} FROM {dialect.QualifyObject(source)} WHERE 1=1{filterClause}";
    }

    private static string Date(DateOnly value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
