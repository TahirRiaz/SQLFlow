using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using SqlFlow.Core.Abstractions;
using SqlFlow.Core.Engine;
using SqlFlow.Core.Ingestion;
using SqlFlow.Core.Model;
using Xunit;

namespace SqlFlow.Tests.Integration;

/// <summary>
/// A file flow that replaces its target on each run (<c>load.mode: truncateLoad</c>) and a source that holds no rows, against
/// the real sink. The target is emptied only once a row is there to take its place, or when the flow says an empty source may
/// empty it; a run that keeps the rows says so.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EmptySourceFileLoadIntegrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sqlflow_empty_" + Guid.NewGuid().ToString("N"));

    public EmptySourceFileLoadIntegrationTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private FlowDefinition Flow(string cs, string table, string content, bool allowEmptySource = false, IncrementalSpec? incremental = null)
    {
        var path = Path.Combine(_dir, "orders.csv");
        File.WriteAllText(path, content);
        return new FlowDefinition
        {
            Name = table,
            Source = new SourceSpec { Type = "csv", Location = path, Options = new Dictionary<string, string?>() },
            Target = new TargetSpec { Connection = cs, Schema = IntegrationDb.Schema, Table = table },
            Load = new LoadPolicy { Mode = LoadMode.TruncateLoad, AllowEmptySource = allowEmptySource },
            Incremental = incremental,
        };
    }

    private static async Task<(FlowResult Result, RecordingFlowEventSink Events)> RunAsync(
        FlowDefinition flow, RelationalObject? downstream = null, params ISourceReader[] readers)
    {
        var events = new RecordingFlowEventSink();
        var result = await IntegrationDb.RealRunner(readers).RunAsync(flow, null, null, null, downstream, events);
        return (result, events);
    }

    private static async Task WithTableAsync(Func<string, string, Task> test)
    {
        var cs = IntegrationDb.Require();
        var table = "IT_Empty_" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            await test(cs, table);
        }
        finally
        {
            await IntegrationDb.DropTableAsync(cs, table);
        }
    }

    [SkippableFact]
    public Task A_file_with_only_its_header_keeps_the_rows_and_warns() => WithTableAsync(async (cs, table) =>
    {
        Assert.Equal(FlowStatus.Success, (await RunAsync(Flow(cs, table, "OrderId\n1\n2\n3\n"))).Result.Status);

        var (result, events) = await RunAsync(Flow(cs, table, "OrderId\n"));

        Assert.True(result.Status == FlowStatus.Success, result.Error);
        Assert.Equal(0, result.RowsLoaded);
        Assert.Equal(3, await IntegrationDb.RowCountAsync(cs, table));
        var warning = Assert.Single(events.Warnings("target.truncate"));
        Assert.Contains($"the source holds no rows, so [dbo].[{table}] was NOT truncated and keeps the rows it holds", warning, StringComparison.Ordinal);
        Assert.Contains("load.allowEmptySource: true", warning, StringComparison.Ordinal);
    });

    [SkippableFact]
    public Task A_flow_that_allows_an_empty_source_is_emptied_by_one() => WithTableAsync(async (cs, table) =>
    {
        Assert.Equal(FlowStatus.Success, (await RunAsync(Flow(cs, table, "OrderId\n1\n2\n3\n"))).Result.Status);

        var (result, events) = await RunAsync(Flow(cs, table, "OrderId\n", allowEmptySource: true));

        Assert.True(result.Status == FlowStatus.Success, result.Error);
        Assert.Equal(0, await IntegrationDb.RowCountAsync(cs, table));
        Assert.Empty(events.Warnings("target.truncate"));
    });

    [SkippableFact]
    public Task A_target_that_holds_nothing_has_nothing_to_warn_about() => WithTableAsync(async (cs, table) =>
    {
        var (result, events) = await RunAsync(Flow(cs, table, "OrderId\n"));

        Assert.True(result.Status == FlowStatus.Success, result.Error);
        Assert.Empty(events.Warnings("target.truncate"));
    });

    [SkippableFact]
    public Task Rows_replace_the_target_with_the_first_of_them() => WithTableAsync(async (cs, table) =>
    {
        Assert.Equal(FlowStatus.Success, (await RunAsync(Flow(cs, table, "OrderId\n1\n2\n3\n"))).Result.Status);

        // The first row is read before the table is emptied, and is still loaded.
        Assert.Equal(FlowStatus.Success, (await RunAsync(Flow(cs, table, "OrderId\n8\n9\n"))).Result.Status);
        Assert.Equal("8,9", await IntegrationDb.ScalarAsync<string>(cs, $"SELECT STRING_AGG([OrderId], ',') WITHIN GROUP (ORDER BY [OrderId]) FROM [dbo].[{table}];"));
    });

    [SkippableFact]
    public Task A_read_past_the_targets_own_watermark_that_finds_nothing_new_keeps_the_rows_without_a_warning() => WithTableAsync(async (cs, table) =>
    {
        var incremental = new IncrementalSpec { WatermarkColumn = "OrderId" };
        Assert.Equal(FlowStatus.Success, (await RunAsync(Flow(cs, table, "OrderId\n1\n2\n3\n", incremental: incremental))).Result.Status);

        var (result, events) = await RunAsync(Flow(cs, table, "OrderId\n1\n2\n3\n", incremental: incremental));

        Assert.True(result.Status == FlowStatus.Success, result.Error);
        Assert.Equal(3, await IntegrationDb.RowCountAsync(cs, table));
        Assert.Empty(events.Warnings("target.truncate"));
        Assert.Contains(events.Events, e => e.Message.StartsWith("the source holds nothing past the target's own watermark", StringComparison.Ordinal));
    });

    [SkippableFact]
    public Task A_landing_table_whose_rows_are_downstream_is_emptied_by_a_read_that_finds_nothing_new() => WithTableAsync(async (cs, table) =>
    {
        var incremental = new IncrementalSpec { WatermarkColumn = "OrderId" };
        Assert.Equal(FlowStatus.Success, (await RunAsync(Flow(cs, table, "OrderId\n1\n2\n3\n", incremental: incremental))).Result.Status);
        var downstream = table + "_ods";
        await IntegrationDb.ExecuteAsync(cs, $"SELECT * INTO [dbo].[{downstream}] FROM [dbo].[{table}];");
        try
        {
            var (result, events) = await RunAsync(
                Flow(cs, table, "OrderId\n1\n2\n3\n", incremental: incremental),
                new RelationalObject { Database = new SqlConnectionStringBuilder(cs).InitialCatalog, Schema = "dbo", Name = downstream });

            Assert.True(result.Status == FlowStatus.Success, result.Error);
            Assert.Equal(0, await IntegrationDb.RowCountAsync(cs, table));
            Assert.Equal(3, await IntegrationDb.RowCountAsync(cs, downstream));
            Assert.Empty(events.Warnings("target.truncate"));
        }
        finally
        {
            await IntegrationDb.DropTableAsync(cs, downstream);
        }
    });

    [SkippableFact]
    public Task A_source_that_fails_on_its_first_row_leaves_the_target_as_it_was() => WithTableAsync(async (cs, table) =>
    {
        var flow = Flow(cs, table, "OrderId\n1\n2\n3\n");
        Assert.Equal(FlowStatus.Success, (await RunAsync(flow)).Result.Status);

        var (result, _) = await RunAsync(flow with { Source = flow.Source with { Type = "unreadable" } }, null, new UnreadableSource());

        Assert.Equal(FlowStatus.Failed, result.Status);
        Assert.Contains("the first row does not parse", result.Error, StringComparison.Ordinal);
        Assert.Equal(3, await IntegrationDb.RowCountAsync(cs, table));
    });

    /// <summary>A source that opens, and fails when its first row is asked for.</summary>
    private sealed class UnreadableSource : ISourceReader
    {
        public bool CanHandle(string sourceType) => sourceType == "unreadable";

        public Task<IReadOnlyList<SourceColumn>> GetColumnsAsync(SourceSpec source, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SourceColumn>>([new SourceColumn { Name = "OrderId", Type = typeof(string) }]);

        public Task<SourceReadResult> OpenAsync(SourceSpec source, IReadOnlyList<SourceColumn> columns, CancellationToken ct = default)
        {
            var table = new DataTable();
            table.Columns.Add("OrderId", typeof(string));
            return Task.FromResult(new SourceReadResult { Reader = new Unreadable(table.CreateDataReader()) });
        }

        private sealed class Unreadable(DbDataReader inner) : ForwardingDataReader(inner)
        {
            public override bool Read() => throw new InvalidDataException("the first row does not parse");

            public override Task<bool> ReadAsync(CancellationToken cancellationToken) => throw new InvalidDataException("the first row does not parse");
        }
    }
}
