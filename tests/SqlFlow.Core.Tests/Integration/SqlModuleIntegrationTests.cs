using Microsoft.Data.SqlClient;
using SqlFlow.Core;
using SqlFlow.Core.Ingestion;
using SqlFlow.Core.Model;
using SqlFlow.Core.SqlModules;
using SqlFlow.Core.StoredProcedures;
using SqlFlow.SqlServer.SqlModules;
using SqlFlow.SqlServer.StoredProcedures;
using Xunit;

namespace SqlFlow.Tests.Integration;

/// <summary>
/// A flow's SQL modules (<c>sqlModules:</c>) against the real sink: the deployer creates a missing module, leaves one
/// the database already holds alone (no DDL, the object untouched), replaces another definition and keeps the one it
/// replaced in the trace, keeps a module's QUOTED_IDENTIFIER setting, and refuses an object of another type under the
/// module's name without dropping it; and the three kinds that read the list deploy their modules where their runs need
/// them (a file flow before its pre-process hook, an ingestion flow's procedure before the hook and its view over the
/// target once the target exists on the first run, a stored-procedure flow the procedure it then executes).
/// </summary>
[Trait("Category", "Integration")]
public sealed class SqlModuleIntegrationTests : IDisposable
{
    private static readonly SqlServerModuleDeployer Deployer = new();

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sqlflow_modules_it_" + Guid.NewGuid().ToString("N"));

    public SqlModuleIntegrationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static SqlModule Module(string text, string file = "sql/module.sql") => SqlModuleScript.Parse(text, file, file);

    private static SqlModuleFile Entry(SqlModule module) => new() { Path = module.File, Module = module };

    private static async Task<(SqlModuleDeployment Deployment, List<(string Step, string Sql)> Trace)> DeployAsync(
        string cs, SqlModule module, string? database = null)
    {
        var trace = new List<(string Step, string Sql)>();
        var deployment = Assert.Single(await Deployer.DeployAsync(cs, database, [module], (step, sql) => trace.Add((step, sql))));
        return (deployment, trace);
    }

    private static Task<DateTime?> ModifiedAsync(string cs, string name)
        => IntegrationDb.ScalarAsync<DateTime?>(cs, $"SELECT modify_date FROM sys.objects WHERE object_id = OBJECT_ID(N'{name}');");

    private static Task DropAsync(string cs, string kind, string name)
        => IntegrationDb.ExecuteAsync(cs, $"DROP {kind} IF EXISTS {name};");

    [SkippableFact]
    public async Task A_missing_module_is_created_an_unchanged_one_left_alone_and_a_changed_one_replaced()
    {
        var cs = IntegrationDb.Require();
        const string name = "[dbo].[_SfMod_Proc]";
        await DropAsync(cs, "PROCEDURE", name);
        try
        {
            var first = Module("CREATE PROCEDURE dbo._SfMod_Proc\nAS\n    SELECT 1 AS Answer;\n");
            var (created, createTrace) = await DeployAsync(cs, first);
            Assert.Equal(SqlModuleOutcome.Created, created.Outcome);
            Assert.Equal(
                new[] { SqlModuleDeployment.DeployStep, SqlModuleDeployment.DeployStep },
                createTrace.Select(t => t.Step));
            Assert.Equal(first.Definition, createTrace[^1].Sql);

            var modified = await ModifiedAsync(cs, name);
            await Task.Delay(20);
            var (unchanged, unchangedTrace) = await DeployAsync(cs, first);
            Assert.Equal(SqlModuleOutcome.Unchanged, unchanged.Outcome);
            Assert.Empty(unchangedTrace);
            Assert.Equal(modified, await ModifiedAsync(cs, name));

            var (replaced, replaceTrace) = await DeployAsync(cs, Module("CREATE PROCEDURE dbo._SfMod_Proc AS SELECT 2 AS Answer;"));
            Assert.Equal(SqlModuleOutcome.Replaced, replaced.Outcome);
            Assert.True(replaced.IsWarning);
            Assert.Equal(SqlModuleDeployment.ReplacedStep, replaceTrace[0].Step);
            Assert.Contains("SELECT 1 AS Answer;", replaceTrace[0].Sql, StringComparison.Ordinal);
            Assert.Contains("never executed", replaceTrace[0].Sql, StringComparison.Ordinal);
            Assert.Equal(2, await IntegrationDb.ScalarAsync<int?>(cs, "EXEC dbo._SfMod_Proc;"));
        }
        finally
        {
            await DropAsync(cs, "PROCEDURE", name);
        }
    }

    [SkippableFact]
    public async Task An_edit_made_outside_the_repository_is_replaced_and_kept_in_the_trace()
    {
        var cs = IntegrationDb.Require();
        const string name = "[dbo].[_SfMod_Edited]";
        await DropAsync(cs, "PROCEDURE", name);
        try
        {
            var module = Module("CREATE PROCEDURE dbo._SfMod_Edited AS SELECT 1 AS Answer;");
            Assert.Equal(SqlModuleOutcome.Created, (await DeployAsync(cs, module)).Deployment.Outcome);
            await IntegrationDb.ExecuteAsync(cs, "ALTER PROCEDURE dbo._SfMod_Edited AS SELECT 9 AS Answer; -- hot fix");

            var (replaced, trace) = await DeployAsync(cs, module);

            Assert.Equal(SqlModuleOutcome.Replaced, replaced.Outcome);
            Assert.Contains("SELECT 9 AS Answer; -- hot fix", trace[0].Sql, StringComparison.Ordinal);
            Assert.Equal(1, await IntegrationDb.ScalarAsync<int?>(cs, "EXEC dbo._SfMod_Edited;"));
        }
        finally
        {
            await DropAsync(cs, "PROCEDURE", name);
        }
    }

    [SkippableFact]
    public async Task A_module_created_by_hand_with_the_same_text_is_left_alone()
    {
        var cs = IntegrationDb.Require();
        const string name = "[dbo].[_SfMod_Hand]";
        await DropAsync(cs, "VIEW", name);
        try
        {
            await IntegrationDb.ExecuteAsync(cs, "-- made by hand in SSMS\r\nCREATE VIEW dbo._SfMod_Hand\r\nAS\r\nSELECT 1 AS a;\r\n");

            var (deployment, trace) = await DeployAsync(cs, Module("CREATE OR ALTER VIEW dbo._SfMod_Hand\nAS\nSELECT 1 AS a;"));

            Assert.Equal(SqlModuleOutcome.Unchanged, deployment.Outcome);
            Assert.Empty(trace);
        }
        finally
        {
            await DropAsync(cs, "VIEW", name);
        }
    }

    [SkippableFact]
    public async Task A_module_written_with_quoted_identifier_off_is_created_so_and_then_matches()
    {
        var cs = IntegrationDb.Require();
        const string name = "[dbo].[_SfMod_Quoted]";
        await DropAsync(cs, "PROCEDURE", name);
        try
        {
            var module = Module("SET QUOTED_IDENTIFIER OFF\nGO\nCREATE PROCEDURE dbo._SfMod_Quoted AS SELECT \"a string\" AS Word;\n");

            var (created, trace) = await DeployAsync(cs, module);

            Assert.Equal(SqlModuleOutcome.Created, created.Outcome);
            Assert.Equal("SET QUOTED_IDENTIFIER OFF; SET ANSI_NULLS ON;", trace[0].Sql);
            Assert.Equal(false, await IntegrationDb.ScalarAsync<bool?>(cs, $"SELECT uses_quoted_identifier FROM sys.sql_modules WHERE object_id = OBJECT_ID(N'{name}');"));
            Assert.Equal("a string", await IntegrationDb.ScalarAsync<string?>(cs, "EXEC dbo._SfMod_Quoted;"));
            Assert.Equal(SqlModuleOutcome.Unchanged, (await DeployAsync(cs, module)).Deployment.Outcome);
        }
        finally
        {
            await DropAsync(cs, "PROCEDURE", name);
        }
    }

    [SkippableFact]
    public async Task An_object_of_another_type_under_the_name_is_refused_and_never_dropped()
    {
        var cs = IntegrationDb.Require();
        const string table = "_SfMod_Clash";
        await IntegrationDb.DropTableAsync(cs, table);
        try
        {
            await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{table}] (Id int NOT NULL);");

            var ex = await Assert.ThrowsAsync<SqlFlowException>(() => DeployAsync(cs, Module($"CREATE VIEW dbo.{table} AS SELECT 1 AS a")));

            Assert.Contains("already holds a table of that name", ex.Message, StringComparison.Ordinal);
            Assert.True(await IntegrationDb.TableExistsAsync(cs, table));
        }
        finally
        {
            await IntegrationDb.DropTableAsync(cs, table);
        }
    }

    [SkippableFact]
    public async Task A_module_goes_to_the_database_it_is_given_whatever_database_the_connection_opens()
    {
        var cs = IntegrationDb.Require();
        var database = new SqlConnectionStringBuilder(cs).InitialCatalog;
        var master = new SqlConnectionStringBuilder(cs) { InitialCatalog = "master" }.ConnectionString;
        const string name = "[dbo].[_SfMod_Elsewhere]";
        await DropAsync(cs, "PROCEDURE", name);
        try
        {
            var (deployment, _) = await DeployAsync(master, Module("CREATE PROCEDURE dbo._SfMod_Elsewhere AS SELECT 1 AS a;"), database);

            Assert.Equal(SqlModuleOutcome.Created, deployment.Outcome);
            Assert.Equal(1, await IntegrationDb.ScalarAsync<int?>(cs, $"SELECT COUNT(*) FROM sys.procedures WHERE object_id = OBJECT_ID(N'{name}');"));
        }
        finally
        {
            await DropAsync(cs, "PROCEDURE", name);
        }
    }

    [SkippableFact]
    public async Task A_file_flow_deploys_its_modules_before_its_pre_process_hook_calls_them()
    {
        var cs = IntegrationDb.Require();
        const string target = "_SfModFile_Trg";
        const string audit = "_SfModFile_Audit";
        await IntegrationDb.DropTableAsync(cs, target);
        await IntegrationDb.DropTableAsync(cs, audit);
        await DropAsync(cs, "PROCEDURE", "[dbo].[_SfModFile_Pre]");
        await DropAsync(cs, "VIEW", "[dbo].[_SfModFile_V]");
        try
        {
            await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{audit}] (Phase nvarchar(10) NOT NULL);");
            var csv = Path.Combine(_dir, "orders.csv");
            await File.WriteAllTextAsync(csv, "OrderId,Customer\n1,Acme\n2,Globex\n");
            var flow = new FlowDefinition
            {
                Name = target,
                Source = new SourceSpec { Type = "csv", Location = csv, Options = new Dictionary<string, string?>() },
                Target = new TargetSpec { Connection = cs, Schema = IntegrationDb.Schema, Table = target },
                SqlModules =
                [
                    Entry(Module($"CREATE PROCEDURE dbo._SfModFile_Pre AS INSERT INTO dbo.{audit} (Phase) VALUES ('pre');", "sql/pre.sql")),
                    Entry(Module($"CREATE VIEW dbo._SfModFile_V AS SELECT OrderId FROM dbo.{target};", "sql/view.sql")),
                ],
                PreProcess = ["EXEC dbo._SfModFile_Pre"],
            };

            var result = await IntegrationDb.RealRunner().RunAsync(flow);

            Assert.Equal(FlowStatus.Success, result.Status);
            Assert.Equal(1L, await IntegrationDb.RowCountAsync(cs, audit));
            Assert.Equal(2, await IntegrationDb.ScalarAsync<int?>(cs, "SELECT COUNT(*) FROM dbo._SfModFile_V;"));
            var steps = result.SqlTrace.Select(t => t.Step).ToList();
            Assert.True(steps.LastIndexOf(SqlModuleDeployment.DeployStep) < steps.IndexOf("target.preprocess"));
        }
        finally
        {
            await DropAsync(cs, "VIEW", "[dbo].[_SfModFile_V]");
            await DropAsync(cs, "PROCEDURE", "[dbo].[_SfModFile_Pre]");
            await IntegrationDb.DropTableAsync(cs, target);
            await IntegrationDb.DropTableAsync(cs, audit);
        }
    }

    [SkippableFact]
    public async Task An_ingestion_flow_deploys_its_procedure_before_the_hook_and_its_view_once_the_target_exists()
    {
        const int flowId = 9160;
        var cs = IntegrationDb.Require();
        const string src = "_SfModIng_Src";
        const string trg = "_SfModIng_Trg";
        const string audit = "_SfModIng_Audit";
        await CleanIngestionAsync(cs, src, trg, audit, flowId);
        try
        {
            await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{src}] ([Id] int NOT NULL, [Val] nvarchar(20) NULL);");
            await IntegrationDb.ExecuteAsync(cs, $"INSERT INTO [dbo].[{src}] VALUES (1,'a'),(2,'b');");
            await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{audit}] ([Phase] nvarchar(10) NOT NULL);");
            var flow = new IngestionFlow
            {
                FlowId = flowId,
                Source = new IngestionSource { Server = "sink", Table = new RelationalObject { Database = "db", Schema = "dbo", Name = src } },
                Target = new IngestionTarget { Server = "sink", Table = new RelationalObject { Database = "db", Schema = "dbo", Name = trg } },
                Load = new IngestionLoadPolicy { KeyColumns = ["Id"] },
                Process = new ProcessPolicy { PreProcessOnTarget = "EXEC [dbo].[_SfModIng_Pre]" },
                SqlModules =
                [
                    Entry(Module($"CREATE PROCEDURE dbo._SfModIng_Pre AS INSERT INTO dbo.{audit} (Phase) VALUES ('pre');", "sql/pre.sql")),
                    Entry(Module($"CREATE VIEW dbo._SfModIng_V AS SELECT Id, Val FROM dbo.{trg};", "sql/view.sql")),
                ],
            };

            // The first run: the target does not exist until the run's schema sync creates it.
            var result = await RelationalIngestionHarness.BuildRunner().RunAsync(flow);

            Assert.True(result.Success, result.Error);
            Assert.Equal(1L, await IntegrationDb.RowCountAsync(cs, audit));
            Assert.Equal(2, await IntegrationDb.ScalarAsync<int?>(cs, "SELECT COUNT(*) FROM dbo._SfModIng_V;"));
            var deploys = result.SqlTrace
                .Select((t, i) => (t.Step, t.Sql, i))
                .Where(t => t.Step == SqlModuleDeployment.DeployStep && t.Sql.StartsWith("CREATE OR ALTER", StringComparison.Ordinal))
                .ToList();
            var hook = result.SqlTrace.ToList().FindIndex(t => t.Step == "target.preprocess");
            Assert.Equal(2, deploys.Count);
            Assert.Contains("_SfModIng_Pre", deploys[0].Sql, StringComparison.Ordinal);
            Assert.True(deploys[0].i < hook);
            Assert.Contains("_SfModIng_V", deploys[1].Sql, StringComparison.Ordinal);
            Assert.True(deploys[1].i > hook);

            // A second run finds both as the files define them and deploys nothing.
            var again = await RelationalIngestionHarness.BuildRunner().RunAsync(flow);
            Assert.True(again.Success, again.Error);
            Assert.DoesNotContain(again.SqlTrace, t => t.Step == SqlModuleDeployment.DeployStep);
        }
        finally
        {
            await CleanIngestionAsync(cs, src, trg, audit, flowId);
        }
    }

    [SkippableFact]
    public async Task A_stored_procedure_flow_deploys_the_procedure_it_then_executes()
    {
        var cs = IntegrationDb.Require();
        var database = await IntegrationDb.ScalarAsync<string?>(cs, "SELECT DB_NAME();");
        const string marker = "_SfModSp_Marker";
        await IntegrationDb.DropTableAsync(cs, marker);
        await DropAsync(cs, "PROCEDURE", "[dbo].[_SfModSp_Run]");
        try
        {
            await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{marker}] (Id int NOT NULL);");
            var runner = new StoredProcedureFlowRunner(RelationalIngestionHarness.BuildResolver());
            var flow = new StoredProcedureFlow
            {
                FlowId = 51,
                SysAlias = "sp-modules",
                Server = "sink",
                Procedure = new RelationalObject { Database = database!, Schema = "dbo", Name = "_SfModSp_Run" },
                SqlModules = [Entry(Module($"CREATE PROCEDURE dbo._SfModSp_Run AS INSERT INTO dbo.{marker} (Id) VALUES (1);", "sql/run.sql"))],
            };

            var result = await runner.RunAsync(flow);

            Assert.True(result.Success, result.Error);
            Assert.Equal(1L, await IntegrationDb.RowCountAsync(cs, marker));
            Assert.Contains(result.SqlTrace, t => t.Step == SqlModuleDeployment.DeployStep);
        }
        finally
        {
            await DropAsync(cs, "PROCEDURE", "[dbo].[_SfModSp_Run]");
            await IntegrationDb.DropTableAsync(cs, marker);
        }
    }

    private static async Task CleanIngestionAsync(string cs, string src, string trg, string audit, int flowId)
    {
        await IntegrationDb.ExecuteAsync(cs, "DROP VIEW IF EXISTS [dbo].[_SfModIng_V];");
        await IntegrationDb.ExecuteAsync(cs, "DROP PROCEDURE IF EXISTS [dbo].[_SfModIng_Pre];");
        await IntegrationDb.DropTableAsync(cs, src);
        await IntegrationDb.DropTableAsync(cs, trg);
        await IntegrationDb.DropTableAsync(cs, audit);
        await RelationalIngestionHarness.DropStagingAsync(cs, flowId);
    }
}
