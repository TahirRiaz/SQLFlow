using Microsoft.Data.SqlClient;
using SqlFlow.Core.Ingestion;
using SqlFlow.SqlServer.Schema;
using Xunit;

namespace SqlFlow.Tests.Integration;

/// <summary>What depends on one table, read from the real sink while another table is being changed: the read asks about its
/// own table only, so it neither waits for the other nor is chosen as the victim of a deadlock with it.</summary>
[Trait("Category", "Integration")]
public sealed class TableDependencyReaderIntegrationTests
{
    [SkippableFact]
    public async Task A_table_is_read_while_another_one_that_a_view_reads_is_being_changed()
    {
        var cs = IntegrationDb.Require();
        const string asked = "_SfDep_Asked";
        const string changing = "_SfDep_Changing";
        await DropAsync(cs, asked, changing);
        foreach (var table in new[] { asked, changing })
        {
            await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{table}] ([Id] int NOT NULL CONSTRAINT [CK{table}] CHECK ([Id] > 0));");
            await IntegrationDb.ExecuteAsync(cs, $"CREATE VIEW [dbo].[v{table}] AS SELECT [Id] FROM [dbo].[{table}];");
        }

        try
        {
            await using var changer = new SqlConnection(cs);
            await changer.OpenAsync();
            await using var transaction = (SqlTransaction)await changer.BeginTransactionAsync();
            await using (var alter = new SqlCommand($"ALTER TABLE [dbo].[{changing}] ADD [Added] int NULL;", changer, transaction))
            {
                await alter.ExecuteNonQueryAsync();
            }

            await using var reader = new SqlConnection(cs);
            await reader.OpenAsync();
            await using (var patience = new SqlCommand("SET LOCK_TIMEOUT 10000;", reader))
            {
                await patience.ExecuteNonQueryAsync();
            }

            var found = await TableDependencyReader.ReadAsync(reader, new RelationalObject { Database = "db", Schema = "dbo", Name = asked }, default);

            Assert.Equal([$"[dbo].[v{asked}]"], found.DependentViews);
            Assert.Equal(ColumnReferenceKind.CheckConstraint, Assert.Single(found.ReferencesTo("Id")).Kind);
            await transaction.RollbackAsync();
        }
        finally
        {
            await DropAsync(cs, asked, changing);
        }
    }

    private static async Task DropAsync(string cs, params string[] tables)
    {
        foreach (var table in tables)
        {
            await IntegrationDb.ExecuteAsync(cs, $"DROP VIEW IF EXISTS [dbo].[v{table}];");
            await IntegrationDb.DropTableAsync(cs, table);
        }
    }
}
