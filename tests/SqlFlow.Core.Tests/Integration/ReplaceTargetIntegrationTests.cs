using SqlFlow.Core.Ingestion;
using SqlFlow.Core.Runs;
using SqlFlow.SqlServer.Ingestion;
using Xunit;

namespace SqlFlow.Tests.Integration;

/// <summary>
/// A target replaced on each run (<c>target.truncateBeforeLoad</c>), against the real sink: it is replaced only by a read
/// that returned rows, unless the flow says its source may be empty; and the truncate and the load commit together, so a
/// load that fails leaves the rows the target held.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ReplaceTargetIntegrationTests
{
    private const int FlowId = 96001;

    private static RelationalObject Table(string name) => new() { Database = "db", Schema = "dbo", Name = name };

    private static IngestionFlow Flow(string src, string trg, bool allowEmptySource = false) => new()
    {
        FlowId = FlowId,
        SysAlias = trg,
        Source = new IngestionSource { Server = "sink", Table = Table(src) },
        Target = new IngestionTarget { Server = "sink", Table = Table(trg), TruncateBeforeLoad = true, AllowEmptySource = allowEmptySource },
        Load = new IngestionLoadPolicy { KeyColumns = ["Id"] },
    };

    private static async Task<(IngestionRunResult Result, RecordingRunEventSink Events)> RunAsync(
        IngestionFlow flow, RunParameters? parameters = null, RelationalObject? watermarkTable = null)
    {
        var events = new RecordingRunEventSink();
        var result = await RelationalIngestionHarness.BuildRunner().RunAsync(
            flow, new IngestionRunOptions { Events = events, Parameters = parameters ?? RunParameters.None, WatermarkSourceTable = watermarkTable });
        return (result, events);
    }

    private static async Task ResetAsync(string cs, params string[] tables)
    {
        foreach (var table in tables)
        {
            await IntegrationDb.DropTableAsync(cs, table);
        }

        await RelationalIngestionHarness.DropStagingAsync(cs, FlowId);
    }

    [SkippableFact]
    public async Task A_read_that_returns_no_rows_keeps_the_target_and_warns()
    {
        var cs = IntegrationDb.Require();
        const string src = "_SfRepl_EmptySrc";
        const string trg = "_SfRepl_EmptyTrg";
        await ResetAsync(cs, src, trg);
        await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{src}] ([Id] int NOT NULL, [V] int NULL); INSERT INTO [dbo].[{src}] VALUES (1,10),(2,20);");
        try
        {
            var (first, _) = await RunAsync(Flow(src, trg));
            Assert.True(first.Success, first.Error);

            // Replaced, not merged: the row the source no longer holds is gone, and the changed one is the source's.
            await IntegrationDb.ExecuteAsync(cs, $"DELETE FROM [dbo].[{src}] WHERE [Id] = 1; UPDATE [dbo].[{src}] SET [V] = 21;");
            var (replaced, quiet) = await RunAsync(Flow(src, trg));
            Assert.True(replaced.Success, replaced.Error);
            Assert.Equal(1, await IntegrationDb.RowCountAsync(cs, trg));
            Assert.Equal(21, await IntegrationDb.ScalarAsync<int?>(cs, $"SELECT [V] FROM [dbo].[{trg}]"));
            Assert.Empty(quiet.Warnings("target.truncate"));
            Assert.Contains(replaced.SqlTrace, s => s.Step == "target.truncate");

            await IntegrationDb.ExecuteAsync(cs, $"DELETE FROM [dbo].[{src}];");
            var (empty, events) = await RunAsync(Flow(src, trg));
            Assert.True(empty.Success, empty.Error);
            Assert.Equal(1, await IntegrationDb.RowCountAsync(cs, trg));
            var warning = Assert.Single(events.Warnings("target.truncate"));
            Assert.Contains("the source returned no rows", warning, StringComparison.Ordinal);
            Assert.Contains("target.allowEmptySource: true", warning, StringComparison.Ordinal);
            Assert.DoesNotContain(empty.SqlTrace, s => s.Step == "target.truncate");

            // The flow says its source may be empty: the same read empties the target, with nothing to warn about.
            var (allowed, after) = await RunAsync(Flow(src, trg, allowEmptySource: true));
            Assert.True(allowed.Success, allowed.Error);
            Assert.Equal(0, await IntegrationDb.RowCountAsync(cs, trg));
            Assert.Empty(after.Warnings("target.truncate"));

            // A target that holds nothing has nothing to keep, so an empty source is no warning either.
            var (nothing, none) = await RunAsync(Flow(src, trg));
            Assert.True(nothing.Success, nothing.Error);
            Assert.Empty(none.Warnings("target.truncate"));
        }
        finally
        {
            await ResetAsync(cs, src, trg);
        }
    }

    [SkippableFact]
    public async Task A_load_that_fails_leaves_the_rows_the_target_held()
    {
        var cs = IntegrationDb.Require();
        const string src = "_SfRepl_FailSrc";
        const string trg = "_SfRepl_FailTrg";
        await ResetAsync(cs, src, trg);
        await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{src}] ([Id] int NOT NULL, [V] int NULL); INSERT INTO [dbo].[{src}] VALUES (1,10),(2,20);");
        try
        {
            // The batched apply, which commits per window on its own, joins the truncate's transaction here too.
            var flow = Flow(src, trg) with
            {
                Load = new IngestionLoadPolicy { KeyColumns = ["Id"], BatchUpsertToAvoidLockEscalation = true, BatchUpsertRowCount = 1 },
            };
            var (first, _) = await RunAsync(flow);
            Assert.True(first.Success, first.Error);

            await IntegrationDb.ExecuteAsync(cs,
                $"ALTER TABLE [dbo].[{trg}] ADD CONSTRAINT [CK_SfRepl_Fail] CHECK ([V] < 100); INSERT INTO [dbo].[{src}] VALUES (3,30),(4,400);");
            var (failed, _) = await RunAsync(flow);
            Assert.False(failed.Success);
            Assert.Contains("CK_SfRepl_Fail", failed.Error, StringComparison.Ordinal);
            Assert.Equal(2, await IntegrationDb.RowCountAsync(cs, trg));

            await IntegrationDb.ExecuteAsync(cs, $"DELETE FROM [dbo].[{src}] WHERE [Id] = 4;");
            var (again, _) = await RunAsync(flow);
            Assert.True(again.Success, again.Error);
            Assert.Equal(3, await IntegrationDb.RowCountAsync(cs, trg));
        }
        finally
        {
            await ResetAsync(cs, src, trg);
        }
    }

    [SkippableFact]
    public async Task An_incremental_read_with_nothing_new_keeps_the_rows_its_own_watermark_rests_on_and_empties_a_landing_target()
    {
        var cs = IntegrationDb.Require();
        const string src = "_SfRepl_IncSrc";
        const string trg = "_SfRepl_IncTrg";
        const string ods = "_SfRepl_IncOds";
        await ResetAsync(cs, src, trg, ods);
        await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{src}] ([Id] int NOT NULL, [V] int NULL); INSERT INTO [dbo].[{src}] VALUES (1,10),(2,20);");
        try
        {
            var flow = Flow(src, trg) with { Incremental = new IncrementalPolicy { Columns = ["Id"] } };
            var (first, _) = await RunAsync(flow);
            Assert.True(first.Success, first.Error);

            // Bounded by its own MAX(Id): nothing new is the resting state, so nothing is truncated and nothing warned.
            var (resting, events) = await RunAsync(flow);
            Assert.True(resting.Success, resting.Error);
            Assert.Equal(0, resting.RowsStaged);
            Assert.Equal(2, await IntegrationDb.RowCountAsync(cs, trg));
            Assert.Empty(events.Warnings("target.truncate"));

            // Bounded by the table downstream: the target is a landing table, whose rows are downstream already.
            await IntegrationDb.ExecuteAsync(cs, $"SELECT [Id], [V] INTO [dbo].[{ods}] FROM [dbo].[{src}];");
            var (landing, quiet) = await RunAsync(flow, watermarkTable: Table(ods));
            Assert.True(landing.Success, landing.Error);
            Assert.Equal(0, landing.RowsStaged);
            Assert.Equal(0, await IntegrationDb.RowCountAsync(cs, trg));
            Assert.Empty(quiet.Warnings("target.truncate"));
        }
        finally
        {
            await ResetAsync(cs, src, trg, ods);
        }
    }

    [SkippableFact]
    public async Task A_run_given_a_filter_that_selects_nothing_keeps_the_target_and_warns()
    {
        var cs = IntegrationDb.Require();
        const string src = "_SfRepl_ParSrc";
        const string trg = "_SfRepl_ParTrg";
        await ResetAsync(cs, src, trg);
        await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{src}] ([Id] int NOT NULL, [V] int NULL); INSERT INTO [dbo].[{src}] VALUES (1,10),(2,20);");
        try
        {
            var flow = Flow(src, trg) with { Incremental = new IncrementalPolicy { Columns = ["Id"] } };
            Assert.True((await RunAsync(flow)).Result.Success);
            var (run, events) = await RunAsync(flow, new RunParameters { SourceFilter = "AND [Id] > 1000" });
            Assert.True(run.Success, run.Error);
            Assert.Equal(2, await IntegrationDb.RowCountAsync(cs, trg));
            Assert.Single(events.Warnings("target.truncate"));
        }
        finally
        {
            await ResetAsync(cs, src, trg);
        }
    }
}
