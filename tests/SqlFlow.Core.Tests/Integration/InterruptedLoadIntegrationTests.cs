using SqlFlow.Core.Ingestion;
using SqlFlow.Core.Model;
using SqlFlow.Core.Runs;
using SqlFlow.SqlServer.Ingestion;
using Xunit;

namespace SqlFlow.Tests.Integration;

/// <summary>
/// An incremental load that commits in pieces and stops part way, against the real sink: what it committed holds values above
/// rows that never arrived, so the next run reads from where the stopped one began, until a run has loaded all of it. The
/// record that says so (<see cref="UnfinishedLoad"/>) is there only while something is owed.
/// </summary>
[Trait("Category", "Integration")]
public sealed class InterruptedLoadIntegrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sqlflow_halfway_" + Guid.NewGuid().ToString("N"));

    public InterruptedLoadIntegrationTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static RelationalObject Table(string name) => new() { Database = "db", Schema = "dbo", Name = name };

    private static async Task<(IngestionRunResult Result, RecordingRunEventSink Events)> RunAsync(IngestionFlow flow, RunParameters? parameters = null)
    {
        var events = new RecordingRunEventSink();
        var result = await RelationalIngestionHarness.BuildRunner().RunAsync(
            flow, new IngestionRunOptions { Events = events, Parameters = parameters ?? RunParameters.None });
        return (result, events);
    }

    private static Task<int?> OwedAsync(string cs, int flowId)
        => IntegrationDb.ScalarAsync<int?>(cs,
            $"SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID('raw') AND name LIKE 'resume[_]%[_]{flowId}'");

    /// <summary>One flow with its own tables: 1 loaded row, then eight more whose watermark falls as their key rises, so the
    /// batches that commit first hold the highest values.</summary>
    private sealed class Estate(string cs, int flowId, string name) : IAsyncDisposable
    {
        public string Src { get; } = $"_SfHalf_{name}Src";

        public string Trg { get; } = $"_SfHalf_{name}Trg";

        public IngestionFlow Flow => new()
        {
            FlowId = flowId,
            SysAlias = Trg,
            Source = new IngestionSource { Server = "sink", Table = Table(Src) },
            Target = new IngestionTarget { Server = "sink", Table = Table(Trg) },
            Load = new IngestionLoadPolicy { KeyColumns = ["Id"], BatchUpsertToAvoidLockEscalation = true, BatchUpsertRowCount = 1 },
            Incremental = new IncrementalPolicy { Columns = ["Stamp"], DateColumn = "Day", OverlapDays = 0 },
        };

        public async Task SeedAsync()
        {
            await DisposeAsync();
            await IntegrationDb.ExecuteAsync(cs, $"""
                CREATE TABLE [dbo].[{Src}] ([Id] int NOT NULL, [Stamp] int NOT NULL, [Day] date NULL, [Ds] int NOT NULL);
                INSERT INTO [dbo].[{Src}] VALUES (1, 10, '2026-01-10', 1);
                """);
        }

        public Task MoreAsync()
            => IntegrationDb.ExecuteAsync(cs,
                $"INSERT INTO [dbo].[{Src}] SELECT v, 100 - v, DATEADD(day, 100 - v, '2026-01-01'), 1 FROM (VALUES (2),(3),(4),(5),(6),(7),(8),(9)) AS x(v);");

        /// <summary>Fails the insert that takes the target past <paramref name="rows"/> rows: which rows those are is the
        /// plan's choice, and no load promises an order.</summary>
        public Task BreakPastAsync(int rows)
            => IntegrationDb.ExecuteAsync(cs,
                $"CREATE OR ALTER TRIGGER [dbo].[TR{Trg}] ON [dbo].[{Trg}] AFTER INSERT AS IF (SELECT COUNT(*) FROM [dbo].[{Trg}]) > {rows} THROW 50001, 'the connection broke', 1;");

        public Task MendAsync() => IntegrationDb.ExecuteAsync(cs, $"DROP TRIGGER [dbo].[TR{Trg}];");

        public async ValueTask DisposeAsync()
        {
            await IntegrationDb.ExecuteAsync(cs, $"DROP VIEW IF EXISTS [raw].[resume_dbo_{Trg}_{flowId}];");
            await IntegrationDb.DropTableAsync(cs, Src);
            await IntegrationDb.DropTableAsync(cs, Trg);
            await RelationalIngestionHarness.DropStagingAsync(cs, flowId);
        }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_run_after_a_batched_load_that_stopped_loads_what_never_arrived(bool byDataSet)
    {
        var cs = IntegrationDb.Require();
        const int flowId = 96101;
        await using var estate = new Estate(cs, flowId, "Run");
        await estate.SeedAsync();
        var flow = estate.Flow;
        flow = flow with { Load = flow.Load with { DataSetColumn = byDataSet ? "Ds" : null } };
        var (first, _) = await RunAsync(flow);
        Assert.True(first.Success, first.Error);
        Assert.Equal(0, await OwedAsync(cs, flowId));

        // It stops twice, further along the second time, with more rows arriving in between.
        await estate.MoreAsync();
        await estate.BreakPastAsync(4);
        Assert.False((await RunAsync(flow)).Result.Success);
        Assert.Equal(4, await IntegrationDb.RowCountAsync(cs, estate.Trg));
        Assert.Equal(1, await OwedAsync(cs, flowId));
        await IntegrationDb.ExecuteAsync(cs, $"INSERT INTO [dbo].[{estate.Src}] VALUES (10, 200, '2026-12-01', 1);");
        await estate.BreakPastAsync(7);
        Assert.False((await RunAsync(flow)).Result.Success);
        Assert.Equal(7, await IntegrationDb.RowCountAsync(cs, estate.Trg));
        Assert.Equal(1, await OwedAsync(cs, flowId));

        await estate.MendAsync();
        var (next, events) = await RunAsync(flow);
        Assert.True(next.Success, next.Error);
        Assert.Equal(10, await IntegrationDb.RowCountAsync(cs, estate.Trg));
        Assert.Contains(events.Events, e => e.Step == "incremental.window" && e.Message.Contains("did not finish, so this run reads again what that run read", StringComparison.Ordinal));
        Assert.Contains("and the unfinished load of run", next.Incremental!.WatermarkSource, StringComparison.Ordinal);

        // Nothing is owed any more: the read is past the target's own watermark again.
        Assert.Equal(0, await OwedAsync(cs, flowId));
        var (quiet, _) = await RunAsync(flow);
        Assert.Equal((true, 0L, " AND [Stamp] > 200"), (quiet.Success, quiet.RowsStaged, quiet.SourceWhere));
    }

    [SkippableFact]
    public async Task A_run_given_its_own_slice_leaves_what_is_owed_to_the_next_ordinary_one()
    {
        var cs = IntegrationDb.Require();
        const int flowId = 96102;
        await using var estate = new Estate(cs, flowId, "Slice");
        await estate.SeedAsync();
        Assert.True((await RunAsync(estate.Flow)).Result.Success);
        await estate.MoreAsync();
        await estate.BreakPastAsync(4);
        Assert.False((await RunAsync(estate.Flow)).Result.Success);
        await estate.MendAsync();

        var (slice, _) = await RunAsync(estate.Flow, new RunParameters { SourceFilter = "AND [Id] = 9" });
        Assert.True(slice.Success, slice.Error);
        Assert.Equal(1, await OwedAsync(cs, flowId));

        Assert.True((await RunAsync(estate.Flow)).Result.Success);
        Assert.Equal(9, await IntegrationDb.RowCountAsync(cs, estate.Trg));
        Assert.Equal(0, await OwedAsync(cs, flowId));
    }

    [SkippableFact]
    public async Task A_full_load_settles_what_is_owed()
    {
        var cs = IntegrationDb.Require();
        const int flowId = 96103;
        await using var estate = new Estate(cs, flowId, "Full");
        await estate.SeedAsync();
        Assert.True((await RunAsync(estate.Flow)).Result.Success);
        await estate.MoreAsync();
        await estate.BreakPastAsync(4);
        Assert.False((await RunAsync(estate.Flow)).Result.Success);
        await estate.MendAsync();

        Assert.True((await RunAsync(estate.Flow, new RunParameters { FullLoad = true })).Result.Success);
        Assert.Equal(9, await IntegrationDb.RowCountAsync(cs, estate.Trg));
        Assert.Equal(0, await OwedAsync(cs, flowId));
    }

    [SkippableTheory]
    [InlineData(false, 9)]
    [InlineData(true, 8)]
    public async Task A_first_load_that_stopped_is_finished_by_the_incremental_run_that_follows(bool bounded, int expected)
    {
        var cs = IntegrationDb.Require();
        const int flowId = 96104;
        await using var estate = new Estate(cs, flowId, "Init");
        await estate.SeedAsync();
        await estate.MoreAsync();

        // The target exists before the load, so that a row can break it. Bounded, the first load starts after row 1's date.
        await IntegrationDb.ExecuteAsync(cs, $"SELECT * INTO [dbo].[{estate.Trg}] FROM [dbo].[{estate.Src}] WHERE 1 = 0;");
        await estate.BreakPastAsync(4);
        var initial = estate.Flow with
        {
            InitLoad = new InitLoadPolicy { Enabled = true, FromDate = bounded ? new DateOnly(2026, 2, 1) : null },
        };
        Assert.False((await RunAsync(initial)).Result.Success);
        await estate.MendAsync();

        // Turned off again without having finished. Only the rows the flow asked for are read, and all of those.
        Assert.True((await RunAsync(estate.Flow)).Result.Success);
        Assert.Equal(expected, await IntegrationDb.RowCountAsync(cs, estate.Trg));
        Assert.Equal(0, await OwedAsync(cs, flowId));
    }

    [SkippableFact]
    public async Task A_load_whose_start_cannot_be_kept_commits_as_one()
    {
        var cs = IntegrationDb.Require();
        const int flowId = 96105;
        await using var estate = new Estate(cs, flowId, "Deny");
        await estate.SeedAsync();
        Assert.True((await RunAsync(estate.Flow)).Result.Success);
        await estate.MoreAsync();
        await estate.BreakPastAsync(4);

        // Something else holds the name, so the record cannot be written.
        await IntegrationDb.ExecuteAsync(cs, $"EXEC(N'CREATE VIEW [raw].[resume_dbo_{estate.Trg}_{flowId}] AS SELECT 1 AS [Load]');");
        var (broken, events) = await RunAsync(estate.Flow);
        Assert.False(broken.Success);
        Assert.Contains("so it is applied in one transaction", Assert.Single(events.Warnings("upsert.apply")), StringComparison.Ordinal);
        Assert.Equal(1, await IntegrationDb.RowCountAsync(cs, estate.Trg));

        await estate.MendAsync();
        Assert.True((await RunAsync(estate.Flow)).Result.Success);
        Assert.Equal(9, await IntegrationDb.RowCountAsync(cs, estate.Trg));
    }

    [SkippableFact]
    public async Task A_batched_history_closes_a_version_and_opens_the_next_in_one_commit()
    {
        var cs = IntegrationDb.Require();
        const int flowId = 96106;
        await using var estate = new Estate(cs, flowId, "Hist");
        await estate.SeedAsync();
        var flow = estate.Flow with { Versioning = new VersioningPolicy { Scd2 = new Scd2Policy { Enabled = true } } };
        var (first, _) = await RunAsync(flow);
        Assert.True(first.Success, first.Error);

        await IntegrationDb.ExecuteAsync(cs, $"UPDATE [dbo].[{estate.Src}] SET [Stamp] = 11, [Ds] = 2;");
        await estate.BreakPastAsync(1);
        Assert.False((await RunAsync(flow)).Result.Success);
        Assert.Equal(1, await IntegrationDb.ScalarAsync<int?>(cs, $"SELECT COUNT(*) FROM [dbo].[{estate.Trg}] WHERE [IsCurrent_DW] = 1"));
    }

    private static FlowDefinition FileFlow(string cs, string table, string location, IncrementalSpec incremental, LoadMode mode = LoadMode.Append) => new()
    {
        Name = table,
        Source = new SourceSpec { Type = "csv", Location = location, Options = new Dictionary<string, string?> { ["srcFile"] = "*.csv" } },
        Target = new TargetSpec { Connection = cs, Schema = "dbo", Table = table },
        Schema = new SchemaPolicy { Evolve = SchemaEvolution.Widen },
        Load = new LoadPolicy { BatchSize = 2, Mode = mode },
        Incremental = incremental,
    };

    private async Task WriteAsync(string name, int hoursAgo, params string[] rows)
    {
        var path = Path.Combine(_dir, name);
        await File.WriteAllLinesAsync(path, ["Id,V", .. rows]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-hoursAgo));
    }

    private static Task<int?> FileOwedAsync(string cs, string table)
        => IntegrationDb.ScalarAsync<int?>(cs, $"SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID('raw') AND name LIKE 'resume[_]dbo[_]{table}[_]%'");

    private static Task<int?> KeysAsync(string cs, string table)
        => IntegrationDb.ScalarAsync<int?>(cs, $"SELECT COUNT(DISTINCT [Id]) FROM [dbo].[{table}]");

    // By the file's date, the half that loaded carries the whole file's date; by a column of the rows, a file's rows come in
    // the file's order, so the half that loaded can hold the highest value.
    [SkippableTheory]
    [InlineData(null, LoadMode.Append)]
    [InlineData("Id", LoadMode.Append)]
    [InlineData(null, LoadMode.TruncateLoad)]
    public async Task The_run_after_a_file_load_that_stopped_reads_the_rest_of_the_file(string? watermarkColumn, LoadMode mode)
    {
        var cs = IntegrationDb.Require();
        var table = "ITHalf" + Guid.NewGuid().ToString("N")[..8];
        var tooLong = new string('x', 300);
        try
        {
            await WriteAsync("a.csv", 5, "01,a");
            var flow = FileFlow(cs, table, _dir, new IncrementalSpec { WatermarkColumn = watermarkColumn }, mode);
            var first = await IntegrationDb.RealRunner().RunAsync(flow);
            Assert.True(first.Status == FlowStatus.Success, first.Error);
            Assert.Equal(0, await FileOwedAsync(cs, table));

            // Batches of two rows: the first two commit, and the fifth row stops the load.
            await WriteAsync("b.csv", 3, "09,a", "08,b", "07,c", "06,d", "05," + tooLong, "04,f");
            await WriteAsync("c.csv", 2, "10,a");
            var broken = await IntegrationDb.RealRunner().RunAsync(flow);
            Assert.Equal(FlowStatus.Failed, broken.Status);
            Assert.InRange((await KeysAsync(cs, table))!.Value, 2, 5);
            Assert.Equal(1, await FileOwedAsync(cs, table));

            // A run given one file only finishes, and settles nothing of what the other files still owe.
            await IntegrationDb.ExecuteAsync(cs, $"ALTER TABLE [dbo].[{table}] ALTER COLUMN [V] varchar(max);");
            var narrow = flow with { Source = flow.Source with { Options = new Dictionary<string, string?> { ["srcFile"] = "c.csv" } } };
            var one = await IntegrationDb.RealRunner().RunAsync(narrow, null, null, null, null, narrowed: true);
            Assert.True(one.Status == FlowStatus.Success, one.Error);
            Assert.Equal(1, await FileOwedAsync(cs, table));

            var next = await IntegrationDb.RealRunner().RunAsync(flow);
            Assert.True(next.Status == FlowStatus.Success, next.Error);
            Assert.Equal(7, next.RowsLoaded);
            Assert.Equal(mode == LoadMode.TruncateLoad ? 7 : 8, await KeysAsync(cs, table));
            Assert.Contains("the unfinished load of run", next.Incremental!.WatermarkSource, StringComparison.Ordinal);
            Assert.Equal(0, await FileOwedAsync(cs, table));

            var quiet = await IntegrationDb.RealRunner().RunAsync(flow);
            Assert.Equal((FlowStatus.Success, 0L), (quiet.Status, quiet.RowsLoaded));
        }
        finally
        {
            await IntegrationDb.ExecuteAsync(cs,
                $"DECLARE @sql nvarchar(max) = N''; SELECT @sql += 'DROP TABLE [raw].[' + name + '];' FROM sys.tables WHERE schema_id = SCHEMA_ID('raw') AND name LIKE 'resume[_]dbo[_]{table}[_]%'; EXEC sys.sp_executesql @sql;");
            await IntegrationDb.DropTableAsync(cs, table);
        }
    }
}
