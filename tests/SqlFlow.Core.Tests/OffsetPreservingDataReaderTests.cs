using System.Data;
using SqlFlow.Core;
using SqlFlow.SqlServer;
using Xunit;

namespace SqlFlow.Tests;

/// <summary>The rows a bulk load hands SqlBulkCopy: a time going into a column of another shape is converted before it gets
/// there, so the time zone of the machine running the load never enters into it.</summary>
public sealed class OffsetPreservingDataReaderTests
{
    private static object Load(object value, string targetType)
    {
        using var table = new DataTable();
        table.Columns.Add("At", typeof(object));
        table.Rows.Add(value);
        using var rows = OffsetPreservingDataReader.Wrap(
            table.CreateDataReader(), ["At"], new Dictionary<string, string>(StringComparer.Ordinal) { ["At"] = targetType }, "[dbo].[T]");
        Assert.True(rows.Read());
        var values = new object[1];
        Assert.Equal(1, rows.GetValues(values));
        Assert.Equal(values[0], rows["At"]);
        Assert.Equal(values[0], rows[0]);
        return rows.GetValue(0);
    }

    private static readonly DateTime Noon = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Unspecified);

    [Fact]
    public void A_time_with_no_offset_is_at_zero_in_a_column_that_keeps_one()
    {
        var expected = new DateTimeOffset(Noon, TimeSpan.Zero);
        Assert.Equal(expected, Assert.IsType<DateTimeOffset>(Load(Noon, "datetimeoffset")));
        Assert.Equal(expected, Assert.IsType<DateTimeOffset>(Load(DateTime.SpecifyKind(Noon, DateTimeKind.Utc), "datetimeoffset")));
        Assert.Equal(TimeSpan.Zero, Assert.IsType<DateTimeOffset>(Load("2026-06-01 12:00:00", "datetimeoffset")).Offset);
        Assert.Equal(Noon, Assert.IsType<DateTimeOffset>(Load("2026-06-01 12:00:00", "datetimeoffset")).DateTime);

        // This machine's own time is a known instant.
        var local = DateTime.SpecifyKind(Noon, DateTimeKind.Local);
        Assert.Equal(local.ToUniversalTime(), Assert.IsType<DateTimeOffset>(Load(local, "datetimeoffset")).UtcDateTime);
    }

    [Fact]
    public void A_time_with_an_offset_keeps_it_in_a_column_that_does()
    {
        var expected = new DateTimeOffset(Noon, TimeSpan.FromHours(5));
        Assert.Equal(expected, Load(expected, "datetimeoffset"));
        Assert.Equal(TimeSpan.FromHours(5), Assert.IsType<DateTimeOffset>(Load("2026-06-01T12:00:00+05:00", "datetimeoffset")).Offset);
    }

    [Theory]
    [InlineData("datetime2")]
    [InlineData("datetime")]
    [InlineData("smalldatetime")]
    [InlineData("date")]
    public void A_time_at_zero_is_itself_in_a_column_that_keeps_no_offset_and_any_other_stops_the_load(string type)
    {
        Assert.Equal(Noon, Load(new DateTimeOffset(Noon, TimeSpan.Zero), type));
        Assert.Equal(Noon, Load("2026-06-01T12:00:00Z", type));
        Assert.Equal(Noon, Load("2026-06-01T12:00:00+00:00", type));
        Assert.Equal(Noon, Load(Noon, type));

        foreach (var value in new object[] { new DateTimeOffset(Noon, TimeSpan.FromHours(-3)), "2026-06-01T12:00:00-03:00" })
        {
            var ex = Assert.Throws<SqlFlowException>(() => Load(value, type));
            Assert.Contains($"Row 1 of the load into [dbo].[T] holds '2026-06-01T12:00:00-03:00' for column [At], which is {type}", ex.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("datetime2")]
    [InlineData("datetimeoffset")]
    public void Anything_else_passes_as_it_is(string type)
    {
        Assert.Equal(DBNull.Value, Load(DBNull.Value, type));
        Assert.Equal("no date", Load("no date", type));
        Assert.Equal(7, Load(7, type));
    }

    [Fact]
    public void Text_with_no_offset_is_left_to_the_bulk_copy()
        => Assert.Equal("2026-06-01 12:00", Load("2026-06-01 12:00", "datetime2"));

    [Fact]
    public void A_load_with_no_time_column_reads_the_source_itself()
    {
        using var table = new DataTable();
        table.Columns.Add("At", typeof(string));
        using var source = table.CreateDataReader();
        Assert.Same(source, OffsetPreservingDataReader.Wrap(
            source, ["At"], new Dictionary<string, string>(StringComparer.Ordinal) { ["At"] = "varchar" }, "[dbo].[T]"));
    }
}
