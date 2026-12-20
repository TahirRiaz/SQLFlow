using SqlFlow.Core.Engine;
using SqlFlow.Core.Model;
using Xunit;

namespace SqlFlow.Tests;

public sealed class TypeInferencerTests
{
    private static readonly TypeInferencer Inferencer = new();

    // The locale only matters for numeric normalization and date-style ordering; the invariant locale
    // keeps these assertions stable (decimal '.', grouping stripped). Locale-specific behavior lives in
    // LocaleConversionTests and LocaleInferenceTests.
    private static readonly ServerLocale Locale = ServerLocale.Invariant;

    private static ColumnProfile Profile(
        long nonNull,
        long asBigInt = 0,
        long asDecimal = 0,
        long asFloat = 0,
        long asDateTime2 = 0,
        long asDate = 0,
        int? dateStyle = null,
        long asBitTokens = 0,
        long asGuid = 0,
        long leadingZeroInts = 0,
        int maxLen = 12,
        int maxIntDigits = 0,
        int maxScale = 0,
        long? min = null,
        long? max = null)
        => new()
        {
            ColumnName = "C",
            Total = nonNull,
            NonNull = nonNull,
            AsBigInt = asBigInt,
            AsGuid = asGuid,
            AsBitTokens = asBitTokens,
            LeadingZeroInts = leadingZeroInts,
            MaxLen = maxLen,
            MinValue = min,
            MaxValue = max,
            DateTimeCandidates = asDateTime2 > 0
                ? [new DateConversionCandidate { Style = dateStyle ?? 121, Count = asDateTime2 }]
                : [],
            DateCandidates = asDate > 0
                ? [new DateConversionCandidate { Style = dateStyle ?? 23, Count = asDate }]
                : [],
            NumericCandidates = asDecimal > 0 || asFloat > 0
                ? [new NumericConversionCandidate
                    {
                        Format = NumericFormat.Locale,
                        AsDecimal = asDecimal,
                        AsFloat = asFloat,
                        MaxScale = maxScale,
                        MaxIntegerDigits = maxIntDigits,
                    }]
                : [],
        };

    [Fact]
    public void AllNull_KeepsString()
    {
        var result = Inferencer.Infer(Profile(nonNull: 0), new TypeInferencePolicy(), Locale);

        Assert.False(result.Converted);
        Assert.Equal("[C]", result.SelectExpression);
    }

    [Fact]
    public void Integers_PickSmallestFittingType_WithConvertByDefault()
    {
        // Fail-loud is the default, so the emitted transform uses CONVERT (a bad value halts the load).
        var result = Inferencer.Infer(Profile(100, asBigInt: 100, min: 1, max: 1000), new TypeInferencePolicy(), Locale);

        Assert.Equal("smallint", result.DataType);
        Assert.Equal("CONVERT(smallint, CASE WHEN [C] LIKE '%[0-9]%' THEN [C] ELSE NULLIF([C], '') + ' is not a number' END)", result.SelectExpression);
    }

    [Fact]
    public void LeadingZeros_KeepString_WhenPreserveEnabled()
    {
        var profile = Profile(100, asBigInt: 100, leadingZeroInts: 100, min: 1, max: 9);
        var result = Inferencer.Infer(profile, new TypeInferencePolicy { PreserveLeadingZeros = true }, Locale);

        Assert.False(result.Converted);
    }

    [Fact]
    public void Decimal_ComputesPrecisionAndScale()
    {
        var result = Inferencer.Infer(Profile(100, asDecimal: 100, maxIntDigits: 5, maxScale: 2), new TypeInferencePolicy(), Locale);

        Assert.Equal("decimal(7, 2)", result.DataType);
        Assert.StartsWith("CONVERT(decimal(7, 2),", result.SelectExpression, StringComparison.Ordinal);
        Assert.Equal(NumericFormat.Locale, result.NumericFormat);
    }

    [Fact]
    public void Date_UsesChosenStyle()
    {
        var result = Inferencer.Infer(Profile(100, asDate: 100, dateStyle: 103), new TypeInferencePolicy(), Locale);

        Assert.Equal("date", result.DataType);
        Assert.Equal("CONVERT(date, NULLIF(LTRIM(RTRIM([C])), ''), 103)", result.SelectExpression);
        Assert.Equal(103, result.Style);
    }

    [Fact]
    public void BitTokens_InferBit()
        => Assert.Equal("bit", Inferencer.Infer(Profile(100, asBitTokens: 100), new TypeInferencePolicy(), Locale).DataType);

    [Fact]
    public void SilentNullMode_UsesTryConvert()
    {
        var result = Inferencer.Infer(Profile(100, asBigInt: 100, min: 1, max: 5),
            new TypeInferencePolicy { OnConvertError = ConvertErrorMode.SilentNull }, Locale);

        Assert.Equal("TRY_CONVERT(tinyint, CASE WHEN [C] LIKE '%[0-9]%' THEN [C] ELSE NULLIF([C], '') + ' is not a number' END)", result.SelectExpression);
    }

    [Fact]
    public void FailMode_UsesConvertNotTryConvert()
    {
        var result = Inferencer.Infer(Profile(100, asBigInt: 100, min: 1, max: 5),
            new TypeInferencePolicy { OnConvertError = ConvertErrorMode.Fail }, Locale);

        Assert.Equal("CONVERT(tinyint, CASE WHEN [C] LIKE '%[0-9]%' THEN [C] ELSE NULLIF([C], '') + ' is not a number' END)", result.SelectExpression);
    }

    [Fact]
    public void KeepStringMode_NotFullyConvertible_KeepsString()
    {
        var profile = Profile(100, asBigInt: 90, min: 1, max: 5);
        var result = Inferencer.Infer(profile,
            new TypeInferencePolicy { OnConvertError = ConvertErrorMode.KeepString, Threshold = 0.9 }, Locale);

        Assert.False(result.Converted);
        Assert.Equal("[C]", result.SelectExpression);
    }

    [Fact]
    public void SilentNullMode_BelowFull_ButAboveThreshold_StillConverts()
    {
        var profile = Profile(100, asBigInt: 95, min: 1, max: 5);
        var result = Inferencer.Infer(profile,
            new TypeInferencePolicy { OnConvertError = ConvertErrorMode.SilentNull, Threshold = 0.9 }, Locale);

        Assert.True(result.Converted);
        Assert.Equal("TRY_CONVERT(tinyint, CASE WHEN [C] LIKE '%[0-9]%' THEN [C] ELSE NULLIF([C], '') + ' is not a number' END)", result.SelectExpression);
        Assert.StartsWith("5 of 100 landed value(s) do not convert to tinyint and read as NULL", result.Notice, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ConvertErrorMode.Fail, 95)] // the read of the view stops on them
    [InlineData(ConvertErrorMode.SilentNull, 100)]
    public void ValuesThatAllConvert_OrStopTheRead_SayNothing(ConvertErrorMode mode, long fits)
        => Assert.Null(Inferencer.Infer(
            Profile(100, asBigInt: fits, min: 1, max: 5), new TypeInferencePolicy { OnConvertError = mode, Threshold = 0.9 }, Locale).Notice);

    [Theory]
    [InlineData(100, 0, "smallint")]
    [InlineData(0, 100, "decimal(5, 2)")]
    public void AViewsBit_BecomesANumber_WhenOtherNumbersLand(long asBigInt, long asDecimal, string expected)
    {
        // CONVERT(bit) reads every number but 0 as 1, so keeping the type would give 2 and 7 back as the same value.
        var profile = Profile(100, asBigInt: asBigInt, asDecimal: asDecimal, maxIntDigits: 3, maxScale: 2, min: 0, max: 700);

        Assert.Equal(expected, Inferencer.Infer(profile, new TypeInferencePolicy(), Locale, existingType: "bit").DataType);
        Assert.Equal("bit", Inferencer.Infer(Profile(100, asBitTokens: 100, asBigInt: 100, min: 0, max: 1), new TypeInferencePolicy(), Locale, existingType: "bit").DataType);
    }

    // Times that all convert to datetime2 and to date, the way SQL Server converts one with an offset: without it.
    private static ColumnProfile Times(long withOffset) => Profile(100, asDateTime2: 100, asDate: 100, dateStyle: 127) with { WithOffset = withOffset };

    [Fact]
    public void Times_AtAnOffset_StayText_AndSayWhy()
    {
        // One value in a hundred is enough: its offset is the one that would be lost.
        var result = Inferencer.Infer(Times(withOffset: 1), new TypeInferencePolicy(), Locale, existingType: null, viewType: null);

        Assert.False(result.Converted);
        Assert.Equal("[C]", result.SelectExpression);
        Assert.Contains("1 landed value(s) carry an offset other than zero", result.Notice, StringComparison.Ordinal);
        Assert.Contains("so the column stays text", result.Notice, StringComparison.Ordinal);
        Assert.Contains("type: datetimeoffset", result.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public void Times_InUtc_AreDateTimes_AndSayNothing()
    {
        var result = Inferencer.Infer(Times(withOffset: 0), new TypeInferencePolicy(), Locale, existingType: null, viewType: null);

        Assert.Equal("datetime2", result.DataType);
        Assert.Null(result.Notice);
    }

    [Theory]
    [InlineData("datetime2(7)", "datetime2(7)")]
    [InlineData("datetime2", "datetime2")]
    [InlineData("date", "datetime2")] // a date becomes a date and time when times arrive, as it does without an offset
    public void Times_AtAnOffset_KeepTheTimeTypeAViewGivesThem_AndSayWhatItDrops(string viewType, string expected)
    {
        var result = Inferencer.Infer(Times(withOffset: 40), new TypeInferencePolicy(), Locale, existingType: viewType, viewType: viewType);

        Assert.Equal(expected, result.DataType);
        Assert.True(result.Converted);
        Assert.Contains(
            $"40 landed value(s) carry an offset other than zero (2026-06-01T12:00:00+05:00, say), and the view goes on reading the column as {expected}, which drops it.",
            result.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public void Times_AtAnOffset_InAColumnTheViewHasAsText_SayNothing()
    {
        // The view holds the offset already, and has said so once.
        var result = Inferencer.Infer(Times(withOffset: 40), new TypeInferencePolicy(), Locale, existingType: "varchar(255)", viewType: "varchar(255)");

        Assert.False(result.Converted);
        Assert.Null(result.Notice);
    }

    [Theory]
    [InlineData("float", null)] // its text has six digits, so a decimal taken from it would round the value
    [InlineData("datetime2(7)", null)]
    [InlineData("int", "int")]
    [InlineData("decimal(10,2)", "decimal(10, 2)")]
    [InlineData("datetimeoffset(7)", null)]
    [InlineData("datetimeoffset(7)", "datetime2(7)")] // no date style reads one, so the view that tried to failed
    public void AColumnThatHasAType_IsReadAsItIs(string stored, string? viewType)
    {
        var profile = Profile(100, asDecimal: 100, asFloat: 100, asDateTime2: 100, dateStyle: 121, maxIntDigits: 3, maxScale: 6) with { StoredType = stored, WithOffset = 3 };
        var result = Inferencer.Infer(profile, new TypeInferencePolicy(), Locale, existingType: viewType, viewType: viewType);

        Assert.Equal(stored, result.DataType);
        Assert.Equal("[C]", result.SelectExpression);
        Assert.False(result.Converted);
        Assert.Null(result.Notice);
    }

    [Fact]
    public void AFloatAViewReadsAsDecimal_KeepsThatType_AndSaysItRounds()
    {
        var profile = Profile(100, asDecimal: 100, asFloat: 100, maxIntDigits: 3, maxScale: 6) with { StoredType = "float" };
        var result = Inferencer.Infer(profile, new TypeInferencePolicy(), Locale, existingType: "decimal(9, 6)", viewType: "decimal(9, 6)");

        Assert.Equal("decimal(9, 6)", result.DataType);
        Assert.Contains("the table stores float and the view reads it as decimal(9, 6), which rounds it", result.Notice, StringComparison.Ordinal);
    }
}
