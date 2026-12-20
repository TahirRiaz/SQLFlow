using System.Globalization;
using SqlFlow.Core.Model;

namespace SqlFlow.Core.Engine;

/// <summary>
/// The one place that turns a resolved <see cref="ServerLocale"/> into SQL: the ordered date-style
/// candidates to probe, the numeric-normalization expression that strips grouping and rewrites the
/// decimal separator to '.', and the reading of a text every conversion starts from. Profiler (counting oracle), inferencer (emitted transform), and validator
/// all build their SQL from here, so the probe, the load, and the validation are guaranteed identical.
/// Pure and static - no database, fully testable.
/// </summary>
public static class LocaleConversion
{
    /// <summary>
    /// <c>date</c> style candidates, locale-preferred first, always ending with the unambiguous ISO
    /// style so genuinely ISO columns still convert. Ambiguous values (e.g. <c>01/02/2026</c>) are
    /// claimed by the preferred order, so every column in a file interprets them the same way.
    /// </summary>
    public static IReadOnlyList<int> DateStyleCandidates(DateOrder order) => order switch
    {
        // dd.mm.yyyy, dd/mm/yyyy, dd-mm-yyyy, then ISO, then the mdy fallback.
        DateOrder.Dmy => [104, 103, 105, 23, 101],
        // mm/dd/yyyy, mm-dd-yyyy, then ISO, then the dmy fallback.
        DateOrder.Mdy => [101, 110, 23, 103],
        // yyyy-mm-dd, yyyy.mm.dd, yyyy/mm/dd, then the day/month-first fallbacks.
        _ => [23, 102, 111, 103, 101],
    };

    /// <summary>
    /// <c>datetime2</c> style candidates (styles that also accept a trailing time component),
    /// locale-preferred first with the ISO datetime styles (121/120) as the safe fallback.
    /// </summary>
    public static IReadOnlyList<int> DateTimeStyleCandidates(DateOrder order) => order switch
    {
        DateOrder.Dmy => [104, 103, 105, 121, 120, 101],
        DateOrder.Mdy => [101, 110, 121, 120, 103],
        _ => [121, 120, 102, 103, 101],
    };

    /// <summary>A text column as its values are read: without the blanks around them, and no value where there is nothing
    /// else. SQL Server converts a blank text to 0, to false and to 1900-01-01.</summary>
    /// <param name="column">The column, bracketed, or any text expression.</param>
    public static string TextValue(string column)
    {
        ArgumentException.ThrowIfNullOrEmpty(column);
        return $"NULLIF(LTRIM(RTRIM({column})), '')";
    }

    /// <summary>
    /// A column ready for the cast to the type its author declared for it. A text column is read as an inferred one is
    /// (<see cref="TextValue"/>, <see cref="TypedInput"/>) where a blank is no value of the type: a number, a date or a time,
    /// a <c>bit</c>, a <c>uniqueidentifier</c>. Any other column, and any other type, is cast as it is.
    /// </summary>
    /// <param name="column">The column, bracketed.</param>
    /// <param name="storedType">The type the table stores the column under; null when it is not known.</param>
    /// <param name="type">The declared type.</param>
    public static string DeclaredInput(string column, string? storedType, string type)
    {
        ArgumentException.ThrowIfNullOrEmpty(column);
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        if (storedType is null || !TypeInferencer.IsText(storedType))
        {
            return column;
        }

        var declared = TypeInferencer.BaseType(type);
        return declared switch
        {
            "tinyint" or "smallint" or "int" or "bigint" => TypedInput(column, declared),
            "bit" or "uniqueidentifier" => TypedInput(TextValue(column), declared),
            "decimal" or "numeric" or "float" or "real" or "money" or "smallmoney"
                or "date" or "time" or "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" => TextValue(column),
            _ => column,
        };
    }

    /// <summary>
    /// <paramref name="value"/> ready for a conversion to <paramref name="type"/>, so that it converts to what it says or not at
    /// all. SQL Server's own conversion is more lenient: it knows no <c>yes</c>, reads every number but 0 as true and a lone
    /// sign as 0, and cuts whatever follows a uniqueidentifier. A value that is none of the type's is given back with words
    /// after it (before it, for a uniqueidentifier) that no conversion takes, so <c>CONVERT</c> stops on it, naming it, and
    /// <c>TRY_CONVERT</c> gives NULL. Other types are converted as they are.
    /// </summary>
    /// <param name="value">The text, trimmed (<see cref="TextValue"/>); for an integer, the column itself will do, since that
    /// conversion passes over the blanks around a number.</param>
    /// <param name="type">The SQL type, with or without its length.</param>
    public static string TypedInput(string value, string type)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        return type.Trim().ToLowerInvariant() switch
        {
            "bit" => $"CASE WHEN {value} IN ('0', '1') THEN {value} WHEN LOWER({value}) IN ('true', 'yes', 'y') THEN '1' " +
                     $"WHEN LOWER({value}) IN ('false', 'no', 'n') THEN '0' ELSE {value} + ' is neither true nor false' END",
            "tinyint" or "smallint" or "int" or "bigint" => $"CASE WHEN {value} LIKE '%[0-9]%' THEN {value} ELSE NULLIF({value}, '') + ' is not a number' END",
            "uniqueidentifier" => $"CASE WHEN LEN({value}) = 36 OR (LEN({value}) = 38 AND {value} LIKE '{{%}}') THEN {value} " +
                                  $"ELSE 'not a uniqueidentifier: ' + {value} END",
            _ => value,
        };
    }

    /// <summary>
    /// Wraps <paramref name="inner"/> so it becomes a '.'-decimal, no-grouping string ready for
    /// <c>CONVERT(decimal/float, ...)</c>.
    /// <para>
    /// A separator groups thousands only where thousands are: one to three digits before the first, not beginning with 0, and
    /// three after each. <c>1,234.5</c> is a number under a '.' decimal; <c>1,5</c> and <c>12 34</c> are not, and are given
    /// back as they are, which no conversion takes, rather than as 15 and 1234. Under a ',' decimal (nb-NO, say) '.' and
    /// spaces group only beside a comma; without one the value is left as it is, so dotted dates (<c>25.12.2026</c>) and
    /// invariant decimals (<c>12.5</c>) are not mangled, while <c>1.234,56</c> still parses.
    /// </para>
    /// </summary>
    /// <param name="inner">The text, trimmed (<see cref="TextValue"/>).</param>
    /// <param name="format">The numeric convention the column is read by.</param>
    /// <param name="locale">The server's locale.</param>
    /// <param name="grouped">Whether a value may carry a separator (<see cref="HasSeparator"/>). When the column is known to
    /// hold none, the text needs no more than its decimal made '.'.</param>
    public static string NumericInput(string inner, NumericFormat format, ServerLocale locale, bool grouped = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(inner);
        ArgumentNullException.ThrowIfNull(locale);

        var comma = Decimal(format, locale) == ',';
        var plain = comma ? $"REPLACE({inner}, ',', '.')" : inner;
        if (!grouped)
        {
            return plain;
        }

        // The whole part is compared with how SQL Server itself writes that number with separators (money under style 1), in
        // binary order, which costs a fraction of matching it against patterns. No separator may stand in the fraction.
        var value = $"({inner} COLLATE Latin1_General_BIN2)";
        string whole, noneInFraction;
        if (comma)
        {
            whole = $"REPLACE(REPLACE(REPLACE(LEFT({value}, CHARINDEX(',', {value}) - 1), '.', ','), ' ', ','), NCHAR(160), ',')";
            noneInFraction = $"SUBSTRING({value}, CHARINDEX(',', {value}), 4000) NOT LIKE '%[. ' + NCHAR(160) + ']%'";
        }
        else
        {
            var commas = $"REPLACE(REPLACE({value}, ' ', ','), NCHAR(160), ',')";
            whole = $"LEFT({commas}, CHARINDEX('.', {commas} + '.') - 1)";
            noneInFraction = $"CHARINDEX(',', {commas}, CHARINDEX('.', {commas} + '.')) = 0";
        }

        var thousands = $"CONVERT(varchar(40), TRY_CONVERT(money, {whole}), 1) = {whole} + '.00' AND {noneInFraction}";
        var separated = HasSeparator(value, format, locale);
        return comma
            ? $"CASE WHEN NOT ({separated}) THEN {plain} WHEN {thousands} THEN {WithoutSeparators(inner, format, locale)} ELSE {inner} END"
            : $"CASE WHEN {separated} AND {thousands} THEN {WithoutSeparators(inner, format, locale)} ELSE {inner} END";
    }

    /// <summary><paramref name="value"/> with every separator taken out and its decimal made '.', wherever they stand: what
    /// <see cref="NumericInput"/> gives for a number, and what its digits are counted by.</summary>
    /// <param name="value">The text, trimmed (<see cref="TextValue"/>).</param>
    /// <param name="format">The numeric convention the column is read by.</param>
    /// <param name="locale">The server's locale.</param>
    public static string WithoutSeparators(string value, NumericFormat format, ServerLocale locale)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        ArgumentNullException.ThrowIfNull(locale);
        return Decimal(format, locale) == ','
            ? $"CASE WHEN CHARINDEX(',', {value}) > 0 THEN REPLACE(REPLACE(REPLACE(REPLACE({value}, '.', ''), ' ', ''), NCHAR(160), ''), ',', '.') ELSE {value} END"
            : $"REPLACE(REPLACE(REPLACE({value}, ',', ''), ' ', ''), NCHAR(160), '')";
    }

    /// <summary>The predicate for a value that carries what may be a thousands separator under <paramref name="format"/>: a
    /// comma or a space under a '.' decimal, and a '.' or a space beside a comma under a ',' one.</summary>
    /// <param name="value">The text, trimmed (<see cref="TextValue"/>).</param>
    /// <param name="format">The numeric convention the column is read by.</param>
    /// <param name="locale">The server's locale.</param>
    public static string HasSeparator(string value, NumericFormat format, ServerLocale locale)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        ArgumentNullException.ThrowIfNull(locale);
        return Decimal(format, locale) == ','
            ? $"{value} LIKE '%,%' AND {value} LIKE '%[. ' + NCHAR(160) + ']%'"
            : $"{value} LIKE '%[, ' + NCHAR(160) + ']%'";
    }

    private static char Decimal(NumericFormat format, ServerLocale locale)
        => format == NumericFormat.Invariant ? '.' : locale.DecimalSeparator;

    /// <summary>
    /// Reads a culture's date-component ordering from its short date pattern - used for an explicit
    /// culture override, where there is no SQL Server <c>date_format</c> to consult.
    /// </summary>
    public static DateOrder DateOrderFromCulture(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);

        foreach (var ch in culture.DateTimeFormat.ShortDatePattern)
        {
            switch (char.ToLowerInvariant(ch))
            {
                case 'y': return DateOrder.Ymd;
                case 'd': return DateOrder.Dmy;
                case 'm': return DateOrder.Mdy;
            }
        }

        return DateOrder.Ymd;
    }

    /// <summary>
    /// Derives a <see cref="ServerLocale"/> from a .NET culture and a SQL Server date order. The decimal
    /// separator comes from the culture; the grouping separator is normalized to the conventional pair
    /// ('.' decimal -> ',' group, ',' decimal -> '.' group) because file data rarely uses the culture's
    /// own (often non-breaking-space) group character. Cultures whose decimal separator is neither '.'
    /// nor ',' fall back to invariant numerics.
    /// </summary>
    public static ServerLocale FromCulture(CultureInfo culture, DateOrder order)
    {
        ArgumentNullException.ThrowIfNull(culture);

        var sep = culture.NumberFormat.NumberDecimalSeparator;
        var dec = sep.Length == 1 && (sep[0] == '.' || sep[0] == ',') ? sep[0] : '.';

        return new ServerLocale
        {
            Culture = string.IsNullOrWhiteSpace(culture.Name) ? "invariant" : culture.Name,
            DateOrder = order,
            DecimalSeparator = dec,
            GroupSeparator = dec == ',' ? '.' : ',',
        };
    }
}
