using System.Data.Common;
using System.Globalization;
using SqlFlow.Core;
using SqlFlow.Core.Engine;

namespace SqlFlow.SqlServer;

/// <summary>
/// Keeps a bulk load from moving a time. SqlBulkCopy converts a value to its column's type on the machine that runs the
/// load, and for a time that conversion reads the machine's own time zone: text or a value with no offset going into a
/// <c>datetimeoffset</c> column is given the machine's offset, and text with one going into a <c>datetime2</c> column is
/// moved to the machine's local time. The same file would load as different instants on two nodes, with nothing said.
/// This reader hands each such value over already converted, by the rule the table-to-table load checks its staged values
/// with (<see cref="Schema.LosslessConversion"/>), which is also how SQL Server itself converts the two types:
/// <list type="bullet">
/// <item>a time with no offset going into <c>datetimeoffset</c> is that time at <c>+00:00</c>;</item>
/// <item>a time at offset zero (<c>Z</c>, <c>+00:00</c>) going into a type that holds no offset is that time;</item>
/// <item>a time at any other offset going into such a type stops the load, because storing it would lose the offset.</item>
/// </list>
/// Every other value passes as it is, and text that is no date reaches SqlBulkCopy to be refused there.
/// </summary>
internal sealed class OffsetPreservingDataReader : ForwardingDataReader
{
    private readonly TimeColumn?[] _columns;
    private readonly string _target;
    private long _row;

    private OffsetPreservingDataReader(DbDataReader inner, TimeColumn?[] columns, string target)
        : base(inner)
    {
        _columns = columns;
        _target = target;
    }

    /// <summary>A target column that holds a time: its name, its type, and whether the type keeps an offset.</summary>
    private sealed record TimeColumn(string Name, string Type, bool KeepsOffset);

    /// <summary>
    /// <paramref name="inner"/>, wrapped when one of its columns loads into a date or time column under another shape; itself
    /// when none does, so a load of untyped text columns reads exactly as before.
    /// </summary>
    /// <param name="inner">The source's rows.</param>
    /// <param name="destinations">The target column each source column loads into, by source ordinal.</param>
    /// <param name="targetTypes">The target's column types, by column name as the table spells it.</param>
    /// <param name="target">The target's qualified name, for the error message.</param>
    public static DbDataReader Wrap(DbDataReader inner, IReadOnlyList<string> destinations, IReadOnlyDictionary<string, string> targetTypes, string target)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(destinations);
        ArgumentNullException.ThrowIfNull(targetTypes);

        var columns = new TimeColumn?[destinations.Count];
        for (var i = 0; i < columns.Length; i++)
        {
            columns[i] = targetTypes.GetValueOrDefault(destinations[i]) switch
            {
                "datetimeoffset" => new TimeColumn(destinations[i], "datetimeoffset", KeepsOffset: true),
                "datetime2" or "datetime" or "smalldatetime" or "date" => new TimeColumn(destinations[i], targetTypes[destinations[i]], KeepsOffset: false),
                _ => null,
            };
        }

        return Array.TrueForAll(columns, c => c is null) ? inner : new OffsetPreservingDataReader(inner, columns, target);
    }

    public override bool Read() => Count(Inner.Read());

    public override async Task<bool> ReadAsync(CancellationToken cancellationToken)
        => Count(await Inner.ReadAsync(cancellationToken).ConfigureAwait(false));

    public override object this[int ordinal] => GetValue(ordinal);

    public override object this[string name] => GetValue(GetOrdinal(name));

    public override object GetValue(int ordinal)
    {
        var value = Inner.GetValue(ordinal);
        return _columns[ordinal] is { } column ? Converted(value, column) : value;
    }

    public override int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var count = Math.Min(values.Length, FieldCount);
        for (var i = 0; i < count; i++)
        {
            values[i] = GetValue(i);
        }

        return count;
    }

    private bool Count(bool read)
    {
        if (read)
        {
            _row++;
        }

        return read;
    }

    private object Converted(object value, TimeColumn column) => (value, column.KeepsOffset) switch
    {
        // A reader that knows the zone says so (DateTimeKind.Local is this machine's); any other time is taken as written.
        (DateTime { Kind: DateTimeKind.Local } local, true) => new DateTimeOffset(local),
        (DateTime time, true) => new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Unspecified), TimeSpan.Zero),
        (DateTimeOffset time, false) => WithoutOffset(time, time.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture), column),
        (string text, true) => DateTimeOffset.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : value,
        (string text, false) => TextWithoutOffset(text, column) ?? value,
        _ => value,
    };

    /// <summary>The time <paramref name="text"/> writes when it carries an offset, as its column holds it; null when it
    /// carries none or is no date, and SqlBulkCopy reads it as it always did. The culture is the one SqlBulkCopy parses
    /// with, so no text becomes another date here.</summary>
    private object? TextWithoutOffset(string text, TimeColumn column)
        => DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.RoundtripKind, out var read)
           && read.Kind != DateTimeKind.Unspecified
           && DateTimeOffset.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.None, out var time)
            ? WithoutOffset(time, text, column)
            : null;

    private DateTime WithoutOffset(DateTimeOffset time, string written, TimeColumn column)
        => time.Offset == TimeSpan.Zero
            ? time.DateTime
            : throw new SqlFlowException(string.Create(CultureInfo.InvariantCulture,
                $"Row {_row} of the load into {_target} holds '{written}' for column [{column.Name}], which is {column.Type} and keeps no offset: " +
                $"storing it would lose the offset, and two rows written at different offsets would read as one clock. Write the source's times " +
                $"in UTC ('Z' or +00:00), or let the column be datetimeoffset or text."));
}
