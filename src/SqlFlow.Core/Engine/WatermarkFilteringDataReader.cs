using System.Data.Common;
using SqlFlow.Core.Model;

namespace SqlFlow.Core.Engine;

/// <summary>
/// A pass-through <see cref="DbDataReader"/> that drops every row whose watermark column is not strictly past
/// the incremental bound, so a re-run loads only new rows. It is reader-agnostic: wrapping the reader the
/// engine already streams to the bulk loader gives row-level incremental to every source kind (Parquet, CSV,
/// JSON, DuckDB, relational) from one place. DuckDB additionally pushes the same predicate into its scan, so
/// this decorator then passes those rows through unchanged; the bound is identical, so the two never disagree.
/// The watermark column ordinal is resolved once, lazily, from the inner reader's own schema.
/// </summary>
internal sealed class WatermarkFilteringDataReader : ForwardingDataReader
{
    private readonly string _column;
    private readonly string _canonicalValue;
    private readonly WatermarkKind _kind;
    private int _ordinal = -1;

    public WatermarkFilteringDataReader(DbDataReader inner, string column, string canonicalValue, WatermarkKind kind)
        : base(inner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(column);
        ArgumentNullException.ThrowIfNull(canonicalValue);
        _column = column;
        _canonicalValue = canonicalValue;
        _kind = kind;
    }

    private int Ordinal()
    {
        if (_ordinal >= 0)
        {
            return _ordinal;
        }

        for (var i = 0; i < Inner.FieldCount; i++)
        {
            if (string.Equals(Inner.GetName(i), _column, StringComparison.OrdinalIgnoreCase))
            {
                return _ordinal = i;
            }
        }

        throw new SqlFlowException(
            $"Incremental watermark column '{_column}' is not in the source result; available: {string.Join(", ", Enumerable.Range(0, Inner.FieldCount).Select(Inner.GetName))}.");
    }

    private bool RowIsAfterBound() => WatermarkPredicate.IsAfter(Inner.GetValue(Ordinal()), _canonicalValue, _kind);

    public override bool Read()
    {
        while (Inner.Read())
        {
            if (RowIsAfterBound())
            {
                return true;
            }
        }

        return false;
    }

    public override async Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        while (await Inner.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (RowIsAfterBound())
            {
                return true;
            }
        }

        return false;
    }
}
