using SqlFlow.Core;
using SqlFlow.Core.Ingestion;
using SqlFlow.SqlServer.Ingestion;
using SqlFlow.SqlServer.Schema;
using Xunit;

namespace SqlFlow.Tests;

public sealed class InitLoadPlannerTests
{
    private static RelationalObject Source() => new() { Database = "db", Schema = "dbo", Name = "Orders" };

    private static IngestionFlow Flow(InitLoadPolicy initLoad, IncrementalPolicy? incremental = null)
        => new()
        {
            FlowId = 1,
            Source = new IngestionSource { Server = "s", Table = Source() },
            Target = new IngestionTarget { Server = "t", Table = new RelationalObject { Database = "db", Schema = "dbo", Name = "OrdersDw" } },
            InitLoad = initLoad,
            Incremental = incremental ?? new IncrementalPolicy(),
        };

    private static IReadOnlyList<SourceProjection> Cols(params string[] names)
        => names.Select(n => new SourceProjection { SourceName = n, TargetName = n }).ToList();

    [Fact]
    public void Month_ProducesCalendarAlignedHalfOpenSegments_PlusNull()
    {
        var flow = Flow(
            new InitLoadPolicy { Enabled = true, BatchBy = "M", BatchSize = 1, FromDate = new DateOnly(2023, 11, 15), ToDate = new DateOnly(2024, 2, 10) },
            new IncrementalPolicy { DateColumn = "OrderDate" });

        var segments = InitLoadPlanner.Plan(flow, Source(), Cols("Id", "OrderDate", "Amt"));

        Assert.Equal(5, segments.Count);
        Assert.Equal(" AND ([OrderDate] >= '2023-11-15' AND [OrderDate] < '2023-12-01')", segments[0].WhereClause);
        Assert.Equal(" AND ([OrderDate] >= '2023-12-01' AND [OrderDate] < '2024-01-01')", segments[1].WhereClause);
        Assert.Equal(" AND ([OrderDate] >= '2024-01-01' AND [OrderDate] < '2024-02-01')", segments[2].WhereClause);
        Assert.Equal(" AND ([OrderDate] >= '2024-02-01' AND [OrderDate] < '2024-02-11')", segments[3].WhereClause);
        Assert.Equal(" AND ([OrderDate] IS NULL)", segments[4].WhereClause);
        Assert.Equal(
            "SELECT [Id], [OrderDate], [Amt] FROM [dbo].[Orders] WHERE 1=1 AND ([OrderDate] >= '2023-11-15' AND [OrderDate] < '2023-12-01')",
            segments[0].Sql);
    }

    [Fact]
    public void VirtualProjection_IsReadAsItsExpressionAliasedToItsName()
    {
        var flow = Flow(new InitLoadPolicy { Enabled = true, BatchBy = "K", BatchSize = 100, KeyColumn = "OrderId", KeyMaxValue = 50 });
        IReadOnlyList<SourceProjection> projections =
        [
            new SourceProjection { SourceName = "OrderId", TargetName = "OrderId" },
            new SourceProjection { SourceName = "Region_DW", TargetName = "Region_DW", Expression = "UPPER([Region])" },
        ];

        var segments = InitLoadPlanner.Plan(flow, Source(), projections);

        Assert.StartsWith("SELECT [OrderId], UPPER([Region]) AS [Region_DW] FROM [dbo].[Orders] WHERE 1=1", segments[0].Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Key_ProducesInclusiveBuckets_PlusNull()
    {
        var flow = Flow(new InitLoadPolicy { Enabled = true, BatchBy = "K", BatchSize = 100000, KeyColumn = "OrderId", KeyMaxValue = 250000 });

        var segments = InitLoadPlanner.Plan(flow, Source(), Cols("OrderId", "Amt"));

        // keyMaxValue is declared, so nothing above it is read; no setting bounds the keys below 0, so they always are.
        Assert.Equal(
            [
                " AND ([OrderId] < 0)",
                " AND ([OrderId] >= 0 AND [OrderId] <= 99999)",
                " AND ([OrderId] >= 100000 AND [OrderId] <= 199999)",
                " AND ([OrderId] >= 200000 AND [OrderId] <= 250000)",
                " AND ([OrderId] IS NULL)",
            ],
            segments.Select(s => s.WhereClause));
    }

    [Fact]
    public void Key_WithNoMaximumDeclared_ReadsEveryKeyAboveTheLastBucketToo()
    {
        var flow = Flow(new InitLoadPolicy { Enabled = true, BatchBy = "K", BatchSize = 5_000_000, KeyColumn = "OrderId" });

        Assert.Equal(
            [
                " AND ([OrderId] < 0)",
                " AND ([OrderId] >= 0 AND [OrderId] <= 4999999)",
                " AND ([OrderId] >= 5000000 AND [OrderId] <= 9999999)",
                " AND ([OrderId] >= 10000000 AND [OrderId] <= 10000000)",
                " AND ([OrderId] > 10000000)",
                " AND ([OrderId] IS NULL)",
            ],
            InitLoadPlanner.Plan(flow, Source(), Cols("OrderId")).Select(s => s.WhereClause));
    }

    // Each case is the declared bounds, and the first and the last segment ahead of the IS NULL one. The chunks meet end to
    // end, so together they read every row a declared bound does not leave out.
    [Theory]
    [InlineData(null, null, true, true)]
    [InlineData("2024-01-31", null, false, true)]
    [InlineData("2090-01-31", null, false, true)]
    [InlineData(null, "2024-01-31", true, false)]
    [InlineData(null, "1999-12-31", true, false)]
    [InlineData(null, "2090-12-31", true, false)]
    [InlineData("2024-01-31", "2024-01-31", false, false)]
    public void Dates_OnlyADeclaredBoundLeavesRowsOut(string? fromDate, string? toDate, bool readsBefore, bool readsAfter)
    {
        foreach (var unit in new[] { "M", "D", null })
        {
            var flow = Flow(
                new InitLoadPolicy { Enabled = true, BatchBy = unit, BatchSize = 30, FromDate = Day(fromDate), ToDate = Day(toDate) },
                new IncrementalPolicy { DateColumn = "D" });
            var wheres = InitLoadPlanner.Plan(flow, Source(), Cols("D")).Select(s => s.WhereClause).ToList();

            Assert.Equal(" AND ([D] IS NULL)", wheres[^1]);
            Assert.Equal(readsBefore, wheres[0].StartsWith(" AND ([D] < '", StringComparison.Ordinal));
            Assert.Equal(readsAfter, !wheres[^2].Contains('<', StringComparison.Ordinal));
            var chunks = wheres[..^1].Select(w => System.Text.RegularExpressions.Regex.Matches(w, "'(.{10})'").Select(m => m.Groups[1].Value).ToList()).ToList();
            foreach (var (chunk, next) in chunks.Zip(chunks.Skip(1)))
            {
                Assert.Equal(chunk[^1], next[0]);
            }

            if (Day(fromDate) is { } from)
            {
                Assert.Equal($"{from:yyyy-MM-dd}", chunks[0][0]);
            }

            if (Day(toDate) is { } to)
            {
                Assert.Equal($"{to.AddDays(1):yyyy-MM-dd}", chunks[^1][^1]);
            }
        }

        static DateOnly? Day(string? text) => text is null ? null : DateOnly.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void Dates_FromAfterTo_Throws()
    {
        var flow = Flow(
            new InitLoadPolicy { Enabled = true, FromDate = new DateOnly(2024, 2, 1), ToDate = new DateOnly(2024, 1, 1) },
            new IncrementalPolicy { DateColumn = "D" });
        var ex = Assert.Throws<SqlFlowException>(() => InitLoadPlanner.Plan(flow, Source(), Cols("D")));
        Assert.Contains("initLoad.fromDate 2024-02-01 is after initLoad.toDate 2024-01-01", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("X")]
    [InlineData("month")]
    public void UnknownUnit_Throws(string unit)
    {
        var ex = Assert.Throws<SqlFlowException>(() => InitLoadPlanner.Plan(Flow(new InitLoadPolicy { Enabled = true, BatchBy = unit }), Source(), Cols("Id")));
        Assert.Contains($"got '{unit}'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DateModeWithoutDateColumn_Throws()
        => Assert.Throws<SqlFlowException>(() => InitLoadPlanner.Plan(Flow(new InitLoadPolicy { Enabled = true, BatchBy = "M" }), Source(), Cols("Id")));

    [Fact]
    public void KeyModeWithoutKeyColumn_Throws()
        => Assert.Throws<SqlFlowException>(() => InitLoadPlanner.Plan(Flow(new InitLoadPolicy { Enabled = true, BatchBy = "K", KeyMaxValue = 100 }), Source(), Cols("Id")));

    [Theory]
    [InlineData("M")]
    [InlineData("D")]
    [InlineData("K")]
    public void ChunkWidthBelowOne_Throws(string unit)
    {
        // A width of 0 chunked nothing, so a keyed first load read only the rows without a key and reported success.
        var flow = Flow(
            new InitLoadPolicy { Enabled = true, BatchBy = unit, KeyColumn = "OrderId", KeyMaxValue = 100, BatchSize = 0 },
            new IncrementalPolicy { DateColumn = "D" });
        var ex = Assert.Throws<SqlFlowException>(() => InitLoadPlanner.Plan(flow, Source(), Cols("OrderId")));
        Assert.Contains("initLoad.batchSize must be at least 1, got 0", ex.Message, StringComparison.Ordinal);
    }
}
