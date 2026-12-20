using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlFlow.Core.Engine;
using SqlFlow.Core.Model;
using Xunit;

namespace SqlFlow.Tests.Integration;

/// <summary>A number with separators as SQL Server converts it under each decimal convention: the number it says, or none.
/// A separator counts only where thousands are, so a decimal comma read by the wrong convention is no number rather than one
/// ten or a hundred times as large.</summary>
[Trait("Category", "Integration")]
public sealed class NumericInputIntegrationTests
{
    private static readonly ServerLocale Norwegian = new() { Culture = "nb-NO", DateOrder = DateOrder.Dmy, DecimalSeparator = ',', GroupSeparator = '.' };

    [SkippableTheory]
    [InlineData("12", "12", "12")]
    [InlineData("-12.5", "-12.5", "-12.5")]
    [InlineData("1,234.5", "1234.5", null)]
    [InlineData("1,234,567", "1234567", null)]
    [InlineData("-1,234", "-1234", "-1.234")] // read by each convention as it means it there
    [InlineData("1 234", "1234", null)]
    [InlineData("12 345.678", "12345.678", null)]
    [InlineData("1,5", null, "1.5")]
    [InlineData("0,125", null, "0.125")]
    [InlineData("1234,567", null, "1234.567")]
    [InlineData("1.234,56", null, "1234.56")]
    [InlineData("-12 345,6", null, "-12345.6")]
    [InlineData("1\u00a0234\u00a0567,8", null, "1234567.8")]
    [InlineData("1.23,4", null, null)]
    [InlineData("12 34", null, null)]
    [InlineData("1,,234", null, null)]
    [InlineData(",123", null, "0.123")]
    [InlineData("1,234.5 6", null, null)]
    [InlineData("25.12.2026", null, null)]
    [InlineData("$1,234", null, null)]
    public async Task A_value_converts_to_the_number_it_says_or_to_none(string written, string? point, string? comma)
    {
        var cs = IntegrationDb.Require();
        Assert.Equal((point, comma), (await ConvertAsync(cs, written, NumericFormat.Invariant), await ConvertAsync(cs, written, NumericFormat.Locale)));
    }

    private static async Task<string?> ConvertAsync(string cs, string written, NumericFormat format)
    {
        await using var connection = new SqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new SqlCommand($"SELECT TRY_CONVERT(decimal(28, 6), {LocaleConversion.NumericInput("@v", format, Norwegian)});", connection);
        command.Parameters.Add(new SqlParameter("@v", System.Data.SqlDbType.NVarChar, 255) { Value = written });
        return await command.ExecuteScalarAsync() is decimal number ? number.ToString("0.######", CultureInfo.InvariantCulture) : null;
    }
}
