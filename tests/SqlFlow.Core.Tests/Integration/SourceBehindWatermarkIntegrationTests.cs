using SqlFlow.Core.Ingestion;
using SqlFlow.SqlServer.Ingestion;
using Xunit;

namespace SqlFlow.Tests.Integration;

/// <summary>
/// An incremental read that finds nothing, against the real sink: a run says when the source's own highest value has fallen
/// below the watermark, so a table that was recreated and counts from the start again is not read as one with nothing new. A
/// source that is simply at rest raises nothing, whatever types the two sides store the value in.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SourceBehindWatermarkIntegrationTests
{
    private const int FlowId = 96201;
    private const string Src = "_SfBehind_Src";
    private const string Trg = "_SfBehind_Trg";

    private static IngestionFlow Flow(IncrementalPolicy incremental, string? filter = null) => new()
    {
        FlowId = FlowId,
        SysAlias = Trg,
        Source = new IngestionSource { Server = "sink", Table = new RelationalObject { Database = "db", Schema = "dbo", Name = Src }, Filter = filter },
        Target = new IngestionTarget { Server = "sink", Table = new RelationalObject { Database = "db", Schema = "dbo", Name = Trg } },
        Load = new IngestionLoadPolicy { KeyColumns = ["Id"] },
        Incremental = incremental,
        SchemaSync = new SchemaSyncPolicy { Sync = true },
    };

    private static async Task<(long Staged, IReadOnlyList<string> Warnings)> RunAsync(IngestionFlow flow)
    {
        var events = new RecordingRunEventSink();
        var result = await RelationalIngestionHarness.BuildRunner().RunAsync(flow, new IngestionRunOptions { Events = events });
        Assert.True(result.Success, result.Error);
        return (result.RowsStaged, events.Warnings("incremental.window"));
    }

    private static async Task ResetAsync(string cs)
    {
        await IntegrationDb.DropTableAsync(cs, Src);
        await IntegrationDb.DropTableAsync(cs, Trg);
        await RelationalIngestionHarness.DropStagingAsync(cs, FlowId);
    }

    [SkippableFact]
    public async Task A_source_recreated_with_its_ids_restarted_is_a_warning_until_it_is_dealt_with()
    {
        var cs = IntegrationDb.Require();
        await ResetAsync(cs);
        try
        {
            await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{Src}] ([Id] int NOT NULL, [V] int NULL); INSERT INTO [dbo].[{Src}] VALUES (1000, 1), (1001, 2);");
            var flow = Flow(new IncrementalPolicy { Columns = ["Id"] });
            Assert.Equal(2, (await RunAsync(flow)).Staged);
            Assert.Empty((await RunAsync(flow)).Warnings);

            await IntegrationDb.ExecuteAsync(cs, $"DROP TABLE [dbo].[{Src}]; CREATE TABLE [dbo].[{Src}] ([Id] int NOT NULL, [V] int NULL); INSERT INTO [dbo].[{Src}] VALUES (1, 1), (2, 2);");
            var (staged, warnings) = await RunAsync(flow);
            Assert.Equal(0, staged);
            var warning = Assert.Single(warnings);
            Assert.Contains("its own highest [Id] is 2, below 1001 (target MAX [dbo].[_SfBehind_Trg])", warning, StringComparison.Ordinal);
            Assert.Contains("empty the target first", warning, StringComparison.Ordinal);

            // What it says to do settles it.
            await IntegrationDb.ExecuteAsync(cs, $"TRUNCATE TABLE [dbo].[{Trg}];");
            Assert.Equal(2, (await RunAsync(flow)).Staged);
            Assert.Empty((await RunAsync(flow)).Warnings);
        }
        finally
        {
            await ResetAsync(cs);
        }
    }

    [SkippableFact]
    public async Task An_empty_source_and_one_with_nothing_new_are_no_warning()
    {
        var cs = IntegrationDb.Require();
        await ResetAsync(cs);
        try
        {
            // The target rounds both watermarks up from what the source holds: a datetime to .997, a decimal to one digit.
            await IntegrationDb.ExecuteAsync(cs, $"""
                CREATE TABLE [dbo].[{Src}] ([Id] int NOT NULL, [At] datetime2(7) NULL, [Amount] decimal(9,4) NULL, [Code] varchar(20) NULL, [Kind] int NOT NULL);
                INSERT INTO [dbo].[{Src}] VALUES (1, '2026-06-01 12:00:00.9960000', 10.9951, 'b1', 1), (2, '2026-07-01', 99, 'c9', 2);
                CREATE TABLE [dbo].[{Trg}] ([Id] int NOT NULL, [At] datetime NULL, [Amount] decimal(9,1) NULL, [Code] varchar(20) NULL, [Kind] int NULL);
                INSERT INTO [dbo].[{Trg}] VALUES (1, '2026-06-01 12:00:00.997', 11.0, 'B1', 1);
                """);
            foreach (var incremental in new[]
            {
                new IncrementalPolicy { DateColumn = "At", OverlapDays = 0 },
                new IncrementalPolicy { Columns = ["Amount"] },
                new IncrementalPolicy { Columns = ["Code"] },
            })
            {
                // The filter leaves the second row out, so its higher values never count.
                var flow = Flow(incremental, "AND [Kind] = 1") with { SchemaSync = new SchemaSyncPolicy { Sync = false }, SystemColumns = new SystemColumnsPolicy { InsertedDate = false, UpdatedDate = false } };
                Assert.Equal((0L, 0), (await RunAsync(flow) is var r ? (r.Staged, r.Warnings.Count) : default));
            }

            await IntegrationDb.ExecuteAsync(cs, $"DELETE FROM [dbo].[{Src}];");
            var emptied = Flow(new IncrementalPolicy { Columns = ["Id"] }) with { SchemaSync = new SchemaSyncPolicy { Sync = false }, SystemColumns = new SystemColumnsPolicy { InsertedDate = false, UpdatedDate = false } };
            Assert.Empty((await RunAsync(emptied)).Warnings);
        }
        finally
        {
            await ResetAsync(cs);
        }
    }

    [SkippableTheory]
    [InlineData("date")]
    [InlineData("rowversion")]
    [InlineData("filter")]
    public async Task Every_kind_of_watermark_that_fell_behind_is_said(string kind)
    {
        var cs = IntegrationDb.Require();
        await ResetAsync(cs);
        try
        {
            var type = kind == "rowversion" ? "binary(8)" : "date";
            var (high, low) = kind == "rowversion" ? ("0x00000000000007D1", "0x0000000000000001") : ("'2026-06-01'", "'2025-01-01'");
            await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{Src}] ([Id] int NOT NULL, [Mark] {type} NULL, [Kind] int NOT NULL); INSERT INTO [dbo].[{Src}] VALUES (1, {high}, 1);");
            var flow = Flow(
                kind == "rowversion" ? new IncrementalPolicy { Columns = ["Mark"] } : new IncrementalPolicy { DateColumn = "Mark", OverlapDays = 7 },
                kind == "filter" ? "AND [Kind] = 1" : null);
            Assert.Equal(1, (await RunAsync(flow)).Staged);

            // Under the filter, a row of another kind above the watermark does not hide that this flow's rows fell behind.
            await IntegrationDb.ExecuteAsync(cs, $"UPDATE [dbo].[{Src}] SET [Mark] = {low};" + (kind == "filter" ? $"INSERT INTO [dbo].[{Src}] VALUES (2, '2030-01-01', 2);" : string.Empty));
            Assert.Contains("[Mark] is ", Assert.Single((await RunAsync(flow)).Warnings), StringComparison.Ordinal);
        }
        finally
        {
            await ResetAsync(cs);
        }
    }
}
