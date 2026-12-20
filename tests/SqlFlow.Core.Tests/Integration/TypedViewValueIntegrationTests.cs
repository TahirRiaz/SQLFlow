using Microsoft.Data.SqlClient;
using SqlFlow.Core.Connections;
using SqlFlow.Core.Ingestion;
using SqlFlow.Core.Model;
using SqlFlow.SqlServer;
using SqlFlow.SqlServer.Catalog;
using SqlFlow.SqlServer.Ingestion;
using SqlFlow.SqlServer.Schema;
using Xunit;

namespace SqlFlow.Tests.Integration;

/// <summary>
/// What the inferred view over a landing table gives back, against the real sink: the value that landed, or a warning that it
/// does not. A time written with an offset is not read as one without, and a column that landed with a type of its own is not
/// read through its text.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TypedViewValueIntegrationTests : IDisposable
{
    private const string Offset = "2026-06-01T12:00:00+05:00";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sqlflow_tview_" + Guid.NewGuid().ToString("N"));

    public TypedViewValueIntegrationTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task<(FlowResult Result, IReadOnlyList<string> Warnings)> LandAsync(
        string cs, string table, string type, string content, params ColumnTransform[] declared)
        => await LandAsync(cs, table, type, content, new TypeInferencePolicy { Enabled = true, Columns = declared });

    private async Task<(FlowResult Result, IReadOnlyList<string> Warnings)> LandAsync(
        string cs, string table, string type, string content, TypeInferencePolicy inference)
    {
        var path = Path.Combine(_dir, "data.csv");
        await File.WriteAllTextAsync(path, content);
        var events = new RecordingFlowEventSink();
        var result = await IntegrationDb.RealRunner().RunAsync(
            new FlowDefinition
            {
                Name = table,
                Source = new SourceSpec { Type = type, Location = path, Options = new Dictionary<string, string?>() },
                Target = new TargetSpec { Connection = cs, Schema = IntegrationDb.Schema, Table = table },
                Load = new LoadPolicy { Mode = LoadMode.TruncateLoad },
                Inference = inference,
            },
            null, null, null, null, events);
        Assert.True(result.Status == FlowStatus.Success, result.Error);
        return (result, events.Warnings("transform.view"));
    }

    private static Task<string?> TypeAsync(string cs, string table, string column)
        => IntegrationDb.ScalarAsync<string?>(cs, $"SELECT TYPE_NAME(system_type_id) FROM sys.columns WHERE object_id = OBJECT_ID('[dbo].[v_{table}]') AND name = '{column}';");

    private static Task<string?> FirstAsync(string cs, string table, string column)
        => IntegrationDb.ScalarAsync<string?>(cs, $"SELECT TOP (1) CONVERT(varchar(60), [{column}], 126) FROM [dbo].[v_{table}] ORDER BY [Id];");

    private static Task<string?> ValuesAsync(string cs, string table)
        => IntegrationDb.ScalarAsync<string?>(cs,
            $"SELECT STRING_AGG(ISNULL(CONVERT(varchar(60), [Value], CASE WHEN SQL_VARIANT_PROPERTY([Value], 'BaseType') = 'datetime2' THEN 126 ELSE 0 END), 'NULL'), ',') " +
            $"WITHIN GROUP (ORDER BY [Id]) FROM [dbo].[v_{table}];");

    private static async Task WithTableAsync(Func<string, string, Task> test)
    {
        var cs = IntegrationDb.Require();
        var table = "IT_TView_" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            await test(cs, table);
        }
        finally
        {
            await IntegrationDb.ExecuteAsync(cs, $"DROP VIEW IF EXISTS [dbo].[v_{table}];");
            await IntegrationDb.DropTableAsync(cs, table);
        }
    }

    [SkippableFact]
    public Task Times_at_an_offset_stay_text_in_a_new_view_which_says_so() => WithTableAsync(async (cs, table) =>
    {
        var (_, warnings) = await LandAsync(cs, table, "csv", $"Id,At\n1,{Offset}\n2,2026-06-01T12:00:00Z\n");

        Assert.Equal("varchar", await TypeAsync(cs, table, "At"));
        Assert.Equal(Offset, await FirstAsync(cs, table, "At"));
        Assert.StartsWith($"[dbo].[v_{table}].[At]: 1 landed value(s) carry an offset other than zero", Assert.Single(warnings), StringComparison.Ordinal);
    });

    [SkippableTheory]
    [InlineData("2026-06-01T12:00:00Z")]
    [InlineData("2026-06-01T12:00:00+00:00")]
    [InlineData("2026-06-01T12:00:00")]
    public Task Times_in_utc_or_without_an_offset_are_read_as_times(string written) => WithTableAsync(async (cs, table) =>
    {
        var (_, warnings) = await LandAsync(cs, table, "csv", $"Id,At\n1,{written}\n");

        Assert.Equal("datetime2", await TypeAsync(cs, table, "At"));
        Assert.Equal("2026-06-01T12:00:00", await FirstAsync(cs, table, "At"));
        Assert.Empty(warnings);
    });

    [SkippableFact]
    public Task A_view_that_reads_times_keeps_its_type_when_an_offset_arrives_and_says_what_it_drops() => WithTableAsync(async (cs, table) =>
    {
        await LandAsync(cs, table, "csv", "Id,At\n1,2026-06-01T12:00:00Z\n");
        Assert.Equal("datetime2", await TypeAsync(cs, table, "At"));

        var (_, warnings) = await LandAsync(cs, table, "csv", $"Id,At\n1,{Offset}\n");

        Assert.Equal("datetime2", await TypeAsync(cs, table, "At"));
        Assert.True(Assert.Single(warnings).Contains("the view goes on reading the column as datetime2", StringComparison.Ordinal), warnings[0]);

        // What the warning offers: the declared type reaches the view, the offset is back, and there is nothing left to say.
        var (declared, quiet) = await LandAsync(
            cs, table, "csv", $"Id,At\n1,{Offset}\n2,2026-06-01T12:00:00.1234567Z\n", new ColumnTransform { Name = "At", Type = "datetimeoffset" });
        Assert.Equal(TypeChangeStatus.Applied, Assert.Single(declared.TypeChanges, c => c.Column == "At").Status);
        Assert.Equal("datetimeoffset", await TypeAsync(cs, table, "At"));
        Assert.Equal(Offset, await FirstAsync(cs, table, "At"));
        Assert.Empty(quiet);
    });

    [SkippableFact]
    public Task The_expression_the_warning_offers_reads_the_time_in_utc() => WithTableAsync(async (cs, table) =>
    {
        var (_, warnings) = await LandAsync(cs, table, "csv", $"Id,At\n1,{Offset}\n", new ColumnTransform
        {
            Name = "At",
            Expression = "CONVERT(datetime2, SWITCHOFFSET(CONVERT(datetimeoffset, @ColName), 0))",
            Type = "datetime2",
        });

        Assert.Equal("datetime2", await TypeAsync(cs, table, "At"));
        Assert.Equal("2026-06-01T07:00:00", await FirstAsync(cs, table, "At"));
        Assert.Empty(warnings);
    });

    [SkippableFact]
    public Task Text_that_is_no_time_is_refused_as_datetimeoffset() => WithTableAsync(async (cs, table) =>
    {
        await LandAsync(cs, table, "csv", "Id,At\n1,NA\n");

        var (result, _) = await LandAsync(cs, table, "csv", $"Id,At\n1,{Offset}\n2,NA\n", new ColumnTransform { Name = "At", Type = "datetimeoffset" });

        var refused = Assert.Single(result.TypeChanges, c => c.Column == "At");
        Assert.Equal(TypeChangeStatus.Refused, refused.Status);
        Assert.Equal("NA", Assert.Single(refused.Sample).Value);
        Assert.Equal("varchar", await TypeAsync(cs, table, "At"));
    });

    [SkippableFact]
    public Task A_column_that_landed_as_datetimeoffset_is_read_as_one() => WithTableAsync(async (cs, table) =>
    {
        // DuckDB types the column itself. The view used to read it through a date style no datetimeoffset takes, so it failed.
        await LandAsync(cs, table, "duckdb", $"Id,At\n1,{Offset}\n");
        Assert.Equal("datetimeoffset", await IntegrationDb.ColumnTypeAsync(cs, table, "At"));
        Assert.Equal("datetimeoffset", await TypeAsync(cs, table, "At"));
        Assert.Equal("2026-06-01T07:00:00+00:00", await FirstAsync(cs, table, "At"));

        // A view left behind by an older run is put right by the next one, though its type is otherwise kept.
        await IntegrationDb.ExecuteAsync(cs, $"ALTER VIEW [dbo].[v_{table}] AS SELECT [Id], CONVERT(datetime2, [At], 121) AS [At] FROM [dbo].[{table}];");
        var (_, warnings) = await LandAsync(cs, table, "duckdb", $"Id,At\n1,{Offset}\n");
        Assert.Equal("datetimeoffset", await TypeAsync(cs, table, "At"));
        Assert.Empty(warnings);
    });

    [SkippableFact]
    public Task A_column_that_landed_as_float_is_read_whole_and_a_view_that_rounds_it_says_so() => WithTableAsync(async (cs, table) =>
    {
        const string content = "Id,Value\n1,0.123456789\n2,0.5\n";
        await LandAsync(cs, table, "duckdb", content);
        Assert.Equal("float", await IntegrationDb.ColumnTypeAsync(cs, table, "Value"));
        Assert.Equal("float", await TypeAsync(cs, table, "Value"));
        Assert.Equal(0.123456789, await IntegrationDb.ScalarAsync<double>(cs, $"SELECT MIN([Value]) FROM [dbo].[v_{table}];"));

        await IntegrationDb.ExecuteAsync(cs, $"ALTER VIEW [dbo].[v_{table}] AS SELECT [Id], CONVERT(decimal(9, 6), [Value]) AS [Value] FROM [dbo].[{table}];");
        var (_, warnings) = await LandAsync(cs, table, "duckdb", content);
        Assert.Equal("decimal", await TypeAsync(cs, table, "Value"));
        Assert.Contains("which rounds it", Assert.Single(warnings), StringComparison.Ordinal);
    });

    // A column as it lands, and as the view gives it back: every text as what it says, and a text that says nothing as NULL.
    [SkippableTheory]
    [InlineData("Y,N,y,no,TRUE,0", "bit", "1,0,1,0,1,0")] // none of the letters converts to bit by itself
    [InlineData("5,  ,7", "tinyint", "5,NULL,7")] // a blank converts to 0
    [InlineData("2026-01-02,  ,2026-03-04", "datetime2", "2026-01-02T00:00:00,NULL,2026-03-04T00:00:00")] // and to 1900-01-01
    [InlineData("1,  ,0", "bit", "1,NULL,0")]
    [InlineData("1.5e3,  ,2e0", "float", "1500,NULL,2")]
    [InlineData("5,-,7", "varchar", "5,-,7")] // a lone sign converts to 0
    [InlineData("6F9619FF-8B86-D011-B42D-00C04FC964FF_1,6F9619FF-8B86-D011-B42D-00C04FC964FF_2", "varchar",
        "6F9619FF-8B86-D011-B42D-00C04FC964FF_1,6F9619FF-8B86-D011-B42D-00C04FC964FF_2")] // what follows a uniqueidentifier is cut
    public Task Each_landed_text_is_read_as_what_it_says(string landed, string type, string read) => WithTableAsync(async (cs, table) =>
    {
        var rows = landed.Split(',').Select((value, i) => $"{i + 10},{value}");
        await LandAsync(cs, table, "csv", $"Id,Value\n{string.Join('\n', rows)}\n");

        Assert.Equal(type, await TypeAsync(cs, table, "Value"));
        Assert.Equal(read, await ValuesAsync(cs, table));
    });

    // The sink's locale has a decimal point, so a comma groups thousands where thousands are and nowhere else.
    [SkippableTheory]
    [InlineData("1,234.5|12|1,234,567", "decimal", "1234.5,12.0,1234567.0")]
    [InlineData("1 234|-12 345.5", "decimal", "1234.0,-12345.5")]
    [InlineData("1,5|2,25", "varchar", "1,5,2,25")] // not 15 and 225
    [InlineData("0,125|1,5", "varchar", "0,125,1,5")]
    [InlineData("1234,567", "varchar", "1234,567")]
    [InlineData("16 2|10 20", "varchar", "16 2,10 20")]
    [InlineData("1.234,56", "varchar", "1.234,56")]
    public Task A_separator_groups_thousands_only_where_thousands_are(string landed, string type, string read) => WithTableAsync(async (cs, table) =>
    {
        var rows = landed.Split('|').Select((value, i) => $"{i + 10},\"{value}\"");
        await LandAsync(cs, table, "csv", $"Id,Value\n{string.Join('\n', rows)}\n");

        Assert.Equal(type, await TypeAsync(cs, table, "Value"));
        Assert.Equal(read, await ValuesAsync(cs, table));
    });

    [SkippableFact]
    public Task A_decimal_comma_in_a_column_the_view_reads_as_a_number_is_not_read_as_another() => WithTableAsync(async (cs, table) =>
    {
        var lenient = new TypeInferencePolicy { Enabled = true, OnConvertError = ConvertErrorMode.SilentNull };
        await LandAsync(cs, table, "csv", "Id,Value\n10,2.5\n11,7.25\n", lenient);

        var (_, warnings) = await LandAsync(cs, table, "csv", "Id,Value\n10,2.5\n11,\"1,5\"\n", lenient);

        Assert.Equal("2.50,NULL", await ValuesAsync(cs, table));
        Assert.Contains("1 of 2 landed value(s) do not convert to decimal", Assert.Single(warnings), StringComparison.Ordinal);
    });

    [SkippableTheory]
    [InlineData("5,  ,7", "int", "5,NULL,7")]
    [InlineData("1.5,  ,2", "decimal(9,2)", "1.50,NULL,2.00")]
    [InlineData("2026-01-02,  ,2026-03-04", "datetime2(0)", "2026-01-02T00:00:00,NULL,2026-03-04T00:00:00")]
    [InlineData("Y,  ,no", "bit", "1,NULL,0")]
    public Task A_declared_type_reads_a_text_as_an_inferred_one_does(string landed, string type, string read) => WithTableAsync(async (cs, table) =>
    {
        var content = $"Id,Value\n{string.Join('\n', landed.Split(',').Select((value, i) => $"{i + 10},{value}"))}\n";
        var declared = new ColumnTransform { Name = "Value", Type = type };
        await LandAsync(cs, table, "csv", content, declared);
        Assert.Equal(read, await ValuesAsync(cs, table));

        // Declared over a view that has the column as text, the same values are no loss, so the type is taken.
        await IntegrationDb.ExecuteAsync(cs, $"ALTER VIEW [dbo].[v_{table}] AS SELECT [Id], [Value] FROM [dbo].[{table}];");
        var (result, _) = await LandAsync(cs, table, "csv", content, declared);
        Assert.Equal(TypeChangeStatus.Applied, Assert.Single(result.TypeChanges, c => c.Column == "Value").Status);
        Assert.Equal(read, await ValuesAsync(cs, table));
    });

    [SkippableFact]
    public Task A_view_that_reads_a_column_as_bit_reads_it_as_a_number_once_others_land() => WithTableAsync(async (cs, table) =>
    {
        await LandAsync(cs, table, "csv", "Id,Value\n10,1\n11,0\n");
        Assert.Equal("bit", await TypeAsync(cs, table, "Value"));

        await LandAsync(cs, table, "csv", "Id,Value\n10,1\n11,0\n12,2\n13,7\n");
        Assert.Equal("tinyint", await TypeAsync(cs, table, "Value"));
        Assert.Equal("1,0,2,7", await ValuesAsync(cs, table));
    });

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task The_target_behind_the_view_follows_a_bit_that_became_a_number(bool allowed) => WithTableAsync(async (cs, table) =>
    {
        var flowId = allowed ? 7413 : 7414;
        var target = table + "_arc";
        var flow = new IngestionFlow
        {
            FlowId = flowId,
            Source = new IngestionSource { Server = "sink", Table = new RelationalObject { Database = new SqlConnectionStringBuilder(cs).InitialCatalog, Schema = "dbo", Name = "v_" + table } },
            Target = new IngestionTarget { Server = "sink", Table = new RelationalObject { Database = new SqlConnectionStringBuilder(cs).InitialCatalog, Schema = "dbo", Name = target } },
            Load = new IngestionLoadPolicy { KeyColumns = ["Id"] },
            SchemaSync = new SchemaSyncPolicy { AllowTableRewrite = allowed },
        };
        try
        {
            // A column is rewritten by the rows' identity, so the target has one, as a target with a surrogate key does.
            await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{target}] ([RecId] int IDENTITY(1,1) NOT NULL PRIMARY KEY, [Id] tinyint NULL, [Value] bit NULL);");
            await LandAsync(cs, table, "csv", "Id,Value\n10,1\n11,0\n");
            var first = await RelationalIngestionHarness.BuildRunner().RunAsync(flow);
            Assert.True(first.Success, first.Error);
            Assert.Equal("bit", await IntegrationDb.ColumnTypeAsync(cs, target, "Value"));

            await LandAsync(cs, table, "csv", "Id,Value\n10,1\n11,2\n12,7\n");
            var second = await RelationalIngestionHarness.BuildRunner().RunAsync(flow);

            var change = Assert.Single(second.TypeChanges, c => c.Column == "Value");
            if (allowed)
            {
                Assert.True(second.Success, second.Error);
                Assert.Equal(TypeChangeStatus.Applied, change.Status);
                Assert.Equal("tinyint", await IntegrationDb.ColumnTypeAsync(cs, target, "Value"));
                Assert.Equal("1,2,7", await IntegrationDb.ScalarAsync<string>(cs, $"SELECT STRING_AGG(CONVERT(varchar(9), [Value]), ',') WITHIN GROUP (ORDER BY [Id]) FROM [dbo].[{target}];"));
            }
            else
            {
                // Stopped before it wrote a 2 as 1, and the run says which key lets the column grow.
                Assert.False(second.Success);
                Assert.Equal(TypeChangeStatus.Pending, change.Status);
                Assert.Equal(ColumnTypeChange.AllowTableRewrite, change.RequiresOptIn);
                Assert.Equal("1,0", await IntegrationDb.ScalarAsync<string>(cs, $"SELECT STRING_AGG(CONVERT(varchar(9), [Value]), ',') WITHIN GROUP (ORDER BY [Id]) FROM [dbo].[{target}];"));
            }
        }
        finally
        {
            await IntegrationDb.DropTableAsync(cs, target);
            await RelationalIngestionHarness.DropStagingAsync(cs, flowId);
        }
    });

    [SkippableTheory]
    [InlineData("5", "-", "- is not a number")]
    [InlineData("Y", "perhaps", "perhaps is neither true nor false")]
    [InlineData("6F9619FF-8B86-D011-B42D-00C04FC964FF", "6F9619FF-8B86-D011-B42D-00C04FC964FF_1", "uniqueidentifier")]
    public Task A_typed_column_stops_on_a_value_that_is_none_of_its_type(string first, string then, string error) => WithTableAsync(async (cs, table) =>
    {
        await LandAsync(cs, table, "csv", $"Id,Value\n10,{first}\n");
        var type = await TypeAsync(cs, table, "Value");

        await LandAsync(cs, table, "csv", $"Id,Value\n10,{first}\n11,{then}\n");
        Assert.Equal(type, await TypeAsync(cs, table, "Value"));
        var stopped = await Assert.ThrowsAsync<SqlException>(() => ValuesAsync(cs, table));
        Assert.Contains(error, stopped.Message, StringComparison.Ordinal);
    });

    [SkippableFact]
    public Task Values_a_lenient_view_reads_as_null_are_counted() => WithTableAsync(async (cs, table) =>
    {
        // silentNull is what a flow file's transform block means unless it says otherwise.
        var lenient = new TypeInferencePolicy { Enabled = true, OnConvertError = ConvertErrorMode.SilentNull };
        Assert.Empty((await LandAsync(cs, table, "csv", "Id,Value\n10,5\n11,7\n", lenient)).Warnings);

        var (_, warnings) = await LandAsync(cs, table, "csv", "Id,Value\n10,5\n11,-\n12,NA\n", lenient);

        Assert.Equal("5,NULL,NULL", await ValuesAsync(cs, table));
        Assert.StartsWith(
            $"[dbo].[v_{table}].[Value]: 2 of 3 landed value(s) do not convert to tinyint and read as NULL", Assert.Single(warnings), StringComparison.Ordinal);
    });

    [SkippableFact]
    public async Task The_view_over_an_ingestion_target_says_the_same()
    {
        var cs = IntegrationDb.Require();
        const int flowId = 7412;
        const string src = "_SfTvo_Src";
        const string trg = "_SfTvo_Trg";
        await IntegrationDb.ExecuteAsync(cs, $"DROP VIEW IF EXISTS [dbo].[v_{trg}];");
        await IntegrationDb.DropTableAsync(cs, src);
        await IntegrationDb.DropTableAsync(cs, trg);
        await RelationalIngestionHarness.DropStagingAsync(cs, flowId);
        await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{src}] ([Id] int NOT NULL, [At] varchar(50) NULL, [Kept] datetimeoffset(7) NULL, [Value] float NULL);");
        await IntegrationDb.ExecuteAsync(cs, $"INSERT INTO [dbo].[{src}] VALUES (1, '{Offset}', '{Offset}', 0.123456789);");
        try
        {
            var events = new RecordingRunEventSink();
            var runner = new IngestionFlowRunner(
                RelationalIngestionHarness.BuildResolver(), new SqlConnectionFactory(), new CompositeCatalogReaderFactory([new SqlServerCatalogReader()]),
                inference: IntegrationDb.RealInferenceService());
            var result = await runner.RunAsync(
                new IngestionFlow
                {
                    FlowId = flowId,
                    Source = new IngestionSource { Server = "sink", Table = new RelationalObject { Database = "db", Schema = "dbo", Name = src } },
                    Target = new IngestionTarget { Server = "sink", Table = new RelationalObject { Database = "db", Schema = "dbo", Name = trg } },
                    Load = new IngestionLoadPolicy { KeyColumns = ["Id"] },
                    Transform = new TypeInferencePolicy { Enabled = true },
                },
                new IngestionRunOptions { Events = events });

            Assert.True(result.Success, result.Error);
            Assert.Equal("varchar", await TypeAsync(cs, trg, "At"));
            Assert.Equal("datetimeoffset", await TypeAsync(cs, trg, "Kept"));
            Assert.Equal("float", await TypeAsync(cs, trg, "Value"));
            Assert.Equal(Offset, await FirstAsync(cs, trg, "Kept"));
            Assert.StartsWith($"[dbo].[v_{trg}].[At]: 1 landed value(s) carry an offset", Assert.Single(events.Warnings("transform.view")), StringComparison.Ordinal);
        }
        finally
        {
            await IntegrationDb.ExecuteAsync(cs, $"DROP VIEW IF EXISTS [dbo].[v_{trg}];");
            await IntegrationDb.DropTableAsync(cs, src);
            await IntegrationDb.DropTableAsync(cs, trg);
            await RelationalIngestionHarness.DropStagingAsync(cs, flowId);
        }
    }
}
