using SqlFlow.Core.Ingestion;
using Xunit;

namespace SqlFlow.Tests;

public sealed class UnfinishedLoadTests
{
    [Fact]
    public void A_record_reads_back_as_it_was_written()
    {
        var load = new UnfinishedLoad
        {
            RunId = Guid.NewGuid(),
            AtUtc = new DateTime(2026, 12, 20, 8, 30, 0, DateTimeKind.Utc),
            Columns = ["Stamp", "Day"],
            Bound = new Dictionary<string, string> { ["where"] = " AND [Stamp] > N'o''brien'" },
        };

        var read = UnfinishedLoad.Parse(load.ToJson());

        Assert.Equal((load.RunId, load.AtUtc), (read.RunId, read.AtUtc));
        Assert.Equal(load.Bound, read.Bound);
        Assert.True(read.IsOn(["stamp", "DAY"]));
        Assert.False(read.IsOn(["Stamp"]));
        Assert.Equal($"the load of run {load.RunId} (2026-12-20 08:30 UTC) did not finish", read.Describe());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{\"runId\":")]
    [InlineData("null")]
    [InlineData("{\"columns\":[\"Id\"]}")]
    public void A_record_nobody_can_read_still_says_a_load_did_not_finish_and_bounds_nothing(string? json)
    {
        var read = UnfinishedLoad.Parse(json);
        Assert.Empty(read.Bound);
        Assert.False(read.IsOn(["Id"]));
        Assert.Equal("an earlier run's load did not finish", read.Describe());
    }

    [Fact]
    public void A_work_table_is_named_for_its_flow_and_never_outgrows_an_identifier()
    {
        Assert.Equal("[raw].[resume_dbo_Order_Lines_42]", Name("resume", "Order Lines", "42"));
        Assert.Equal("[raw].[dbo_Orders_42]", Name(null, "Orders", "42"));

        var longest = StagingConventions.WorkTable("resume", "db", "dbo", new string('x', 200), "279975153").Name;
        Assert.Equal(128, longest.Length);
        Assert.EndsWith("_279975153", longest, StringComparison.Ordinal);

        static string Name(string? prefix, string table, string flowId)
        {
            var work = StagingConventions.WorkTable(prefix, "db", "dbo", table, flowId);
            return $"[{work.Schema}].[{work.Name}]";
        }
    }
}
