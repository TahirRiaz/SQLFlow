using SqlFlow.Core.Ingestion;
using SqlFlow.SqlServer.Ingestion;
using Xunit;

namespace SqlFlow.Tests.Integration;

/// <summary>
/// A source that holds one key more than once, against the real sink, through every way a load applies its staged rows: the
/// latest row by the flow's watermark (or by the file and line it was landed from) is the one the target holds, the same
/// row is picked on every run, and a history opens a version only when that row changed.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DuplicateStagedKeyIntegrationTests
{
    private const int FlowId = 96010;
    private const string Src = "_SfDupKey_FlowSrc";
    private const string Trg = "_SfDupKey_FlowTrg";

    private static IngestionFlow Flow(IngestionLoadPolicy? load = null, IncrementalPolicy? incremental = null) => new()
    {
        FlowId = FlowId,
        SysAlias = Trg,
        Source = new IngestionSource { Server = "sink", Table = new RelationalObject { Database = "db", Schema = "dbo", Name = Src } },
        Target = new IngestionTarget { Server = "sink", Table = new RelationalObject { Database = "db", Schema = "dbo", Name = Trg } },
        Load = load ?? new IngestionLoadPolicy { KeyColumns = ["Id"] },
        Incremental = incremental ?? new IncrementalPolicy(),
    };

    private static async Task<IngestionRunResult> RunAsync(IngestionFlow flow)
    {
        var result = await RelationalIngestionHarness.BuildRunner().RunAsync(flow);
        Assert.True(result.Success, result.Error);
        return result;
    }

    private static async Task ResetAsync(string cs)
    {
        await IntegrationDb.DropTableAsync(cs, Src);
        await IntegrationDb.DropTableAsync(cs, Trg);
        await RelationalIngestionHarness.DropStagingAsync(cs, FlowId);
    }

    /// <summary>100 keys, ten rows each, stamped 0 to 999: a key's latest row is the one stamped 900 or more.</summary>
    private static async Task SeedAsync(string cs)
    {
        await ResetAsync(cs);
        await IntegrationDb.ExecuteAsync(cs, $"""
            CREATE TABLE [dbo].[{Src}] ([Id] int NOT NULL, [Stamp] int NULL, [Day] date NULL, [File] varchar(10) NOT NULL, [V] int NULL);
            INSERT INTO [dbo].[{Src}]
            SELECT n % 100, n, DATEADD(day, n / 100, '2026-01-01'), 'a.csv', n
            FROM (SELECT TOP (1000) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) - 1 AS n FROM sys.all_objects) AS x
            ORDER BY NEWID();
            """);
    }

    public static TheoryData<string> Applies => ["plain", "batched", "data set loop", "file replace", "by date"];

    [SkippableTheory]
    [MemberData(nameof(Applies))]
    public async Task The_latest_row_of_a_key_is_the_one_loaded(string apply)
    {
        var cs = IntegrationDb.Require();
        await SeedAsync(cs);
        try
        {
            var load = new IngestionLoadPolicy { KeyColumns = ["Id"] };
            var flow = apply switch
            {
                "batched" => Flow(load with { BatchUpsertToAvoidLockEscalation = true, BatchUpsertRowCount = 7 }, new IncrementalPolicy { Columns = ["Stamp"] }),
                "data set loop" => Flow(load with { DataSetColumn = "File" }, new IncrementalPolicy { Columns = ["Stamp"] }),
                "file replace" => Flow(load with { ReloadColumn = "File" }, new IncrementalPolicy { Columns = ["Stamp"] }),
                "by date" => Flow(load, new IncrementalPolicy { DateColumn = "Day" }),
                _ => Flow(load, new IncrementalPolicy { Columns = ["Stamp"] }),
            };
            await RunAsync(flow);
            Assert.Equal(100, await IntegrationDb.RowCountAsync(cs, Trg));
            Assert.Equal(100, await IntegrationDb.ScalarAsync<int?>(cs, $"SELECT COUNT(*) FROM [dbo].[{Trg}] WHERE [Stamp] >= 900"));

            // Matched rows take the latest too, and a row with no stamp is never later than one with.
            await IntegrationDb.ExecuteAsync(cs, $"INSERT INTO [dbo].[{Src}] SELECT [Id], [Stamp] + 1000, DATEADD(day, 100, [Day]), [File], -1 FROM [dbo].[{Src}];");
            await IntegrationDb.ExecuteAsync(cs, $"INSERT INTO [dbo].[{Src}] SELECT DISTINCT [Id], NULL, NULL, [File], -2 FROM [dbo].[{Src}];");
            await RunAsync(flow);
            Assert.Equal(100, await IntegrationDb.ScalarAsync<int?>(cs, $"SELECT COUNT(*) FROM [dbo].[{Trg}] WHERE [Stamp] >= 1900 AND [V] = -1"));
        }
        finally
        {
            await ResetAsync(cs);
        }
    }

    [SkippableFact]
    public async Task A_landed_row_is_later_by_its_file_and_then_by_its_line()
    {
        var cs = IntegrationDb.Require();
        await ResetAsync(cs);
        await IntegrationDb.ExecuteAsync(cs, $"""
            CREATE TABLE [dbo].[{Src}] ([Id] int NOT NULL, [V] varchar(20) NULL, [FileDate_DW] varchar(255) NULL, [RowNumber_DW] bigint NULL);
            INSERT INTO [dbo].[{Src}] VALUES
              (1, 'new, line 2', '20260602000000', 2), (1, 'old, line 9', '20260601000000', 9), (1, 'new, line 10', '20260602000000', 10);
            """);
        try
        {
            await RunAsync(Flow());
            Assert.Equal("new, line 10", await IntegrationDb.ScalarAsync<string?>(cs, $"SELECT [V] FROM [dbo].[{Trg}]"));
        }
        finally
        {
            await ResetAsync(cs);
        }
    }

    [SkippableFact]
    public async Task Rows_nothing_orders_load_the_same_one_on_every_run()
    {
        var cs = IntegrationDb.Require();
        await SeedAsync(cs);
        try
        {
            await RunAsync(Flow());
            for (var i = 0; i < 3; i++)
            {
                // The same rows in another physical order: nothing changed, so nothing is rewritten.
                await IntegrationDb.ExecuteAsync(cs,
                    $"SELECT * INTO #s FROM [dbo].[{Src}]; TRUNCATE TABLE [dbo].[{Src}]; INSERT INTO [dbo].[{Src}] SELECT * FROM #s ORDER BY NEWID();");
                var again = await RunAsync(Flow());
                Assert.Equal((0L, 0L), (again.RowsInserted, again.RowsUpdated));
            }
        }
        finally
        {
            await ResetAsync(cs);
        }
    }

    [SkippableFact]
    public async Task A_history_opens_a_version_only_when_the_row_it_keeps_changed()
    {
        var cs = IntegrationDb.Require();
        await ResetAsync(cs);
        await IntegrationDb.ExecuteAsync(cs, $"""
            CREATE TABLE [dbo].[{Src}] ([Id] int NOT NULL, [FileDate_DW] varchar(255) NULL, [V] int NULL);
            INSERT INTO [dbo].[{Src}] VALUES (1, '20260602000000', 20), (1, '20260601000000', 10);
            """);
        try
        {
            var flow = Flow() with { Versioning = new VersioningPolicy { Scd2 = new Scd2Policy { Enabled = true } } };
            for (var i = 0; i < 3; i++)
            {
                await RunAsync(flow);
            }

            Assert.Equal(1, await IntegrationDb.RowCountAsync(cs, Trg));
            Assert.Equal(20, await IntegrationDb.ScalarAsync<int?>(cs, $"SELECT [V] FROM [dbo].[{Trg}] WHERE [IsCurrent_DW] = 1"));

            await IntegrationDb.ExecuteAsync(cs, $"INSERT INTO [dbo].[{Src}] VALUES (1, '20260603000000', 30);");
            await RunAsync(flow);
            await RunAsync(flow);
            Assert.Equal(2, await IntegrationDb.RowCountAsync(cs, Trg));
            Assert.Equal(30, await IntegrationDb.ScalarAsync<int?>(cs, $"SELECT [V] FROM [dbo].[{Trg}] WHERE [IsCurrent_DW] = 1"));
        }
        finally
        {
            await ResetAsync(cs);
        }
    }
}
