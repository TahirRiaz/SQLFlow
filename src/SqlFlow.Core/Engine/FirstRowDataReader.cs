using System.Data.Common;

namespace SqlFlow.Core.Engine;

/// <summary>
/// A reader whose first row has been asked for already, so a run can know whether the source holds one before it empties the
/// table that row replaces. The load reads on from that row as if nobody had looked.
/// </summary>
internal sealed class FirstRowDataReader : ForwardingDataReader
{
    private bool _ahead = true;

    private FirstRowDataReader(DbDataReader inner, bool hasRow)
        : base(inner)
    {
        HasRow = hasRow;
    }

    /// <summary>Whether the source returned a row.</summary>
    public bool HasRow { get; }

    /// <summary>Reads the first row of <paramref name="inner"/>, which the returned reader owns from here on.</summary>
    public static async Task<FirstRowDataReader> OpenAsync(DbDataReader inner, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(inner);
        return new FirstRowDataReader(inner, await inner.ReadAsync(ct).ConfigureAwait(false));
    }

    public override bool Read() => First() ?? Inner.Read();

    public override Task<bool> ReadAsync(CancellationToken cancellationToken)
        => First() is { } first ? Task.FromResult(first) : Inner.ReadAsync(cancellationToken);

    // The answer already read, once; null from then on.
    private bool? First()
    {
        if (!_ahead)
        {
            return null;
        }

        _ahead = false;
        return HasRow;
    }
}
