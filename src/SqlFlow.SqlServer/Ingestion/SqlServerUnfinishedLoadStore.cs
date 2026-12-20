using Microsoft.Data.SqlClient;
using SqlFlow.Core.Abstractions;
using SqlFlow.Core.Ingestion;
using SqlFlow.SqlServer.Schema;

namespace SqlFlow.SqlServer.Ingestion;

/// <summary>
/// The record of a load under way, as a one-row table of its own in the engine's work schema, there only while the load is (or
/// after one stopped). It is not a property of the target: changing one takes a schema lock on the table, which every load
/// would then hold its readers up for.
/// </summary>
public sealed class SqlServerUnfinishedLoadStore : IUnfinishedLoadStore
{
    public async Task<UnfinishedLoad?> ReadAsync(string connectionString, RelationalObject workTable, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workTable);
        var table = Qualify(workTable);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = new SqlCommand(
            $"IF OBJECT_ID(@table, N'U') IS NOT NULL SELECT [Load] FROM {table};", connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@table", table);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (reader.FieldCount == 0)
        {
            return null;
        }

        // The table is only ever there with its row, so one without (emptied by hand) still says that a load began.
        return UnfinishedLoad.Parse(await reader.ReadAsync(ct).ConfigureAwait(false) && !await reader.IsDBNullAsync(0, ct).ConfigureAwait(false)
            ? reader.GetString(0)
            : null);
    }

    public async Task WriteAsync(string connectionString, RelationalObject workTable, UnfinishedLoad load, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workTable);
        ArgumentNullException.ThrowIfNull(load);
        var table = Qualify(workTable);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using (var schema = new SqlCommand(SchemaStatements.Ensure(workTable.Schema), connection) { CommandTimeout = 0 })
        {
            await schema.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var command = new SqlCommand(
            $"""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            IF OBJECT_ID(@table, N'U') IS NULL CREATE TABLE {table} ([Load] nvarchar(max) NOT NULL);
            DELETE FROM {table};
            INSERT INTO {table} ([Load]) VALUES (@load);
            COMMIT TRANSACTION;
            """, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@table", table);
        command.Parameters.AddWithValue("@load", load.ToJson());
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task ClearAsync(string connectionString, RelationalObject workTable, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workTable);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = new SqlCommand($"DROP TABLE IF EXISTS {Qualify(workTable)};", connection) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string Qualify(RelationalObject table) => $"[{Escape(table.Schema)}].[{Escape(table.Name)}]";

    private static string Escape(string identifier) => identifier.Replace("]", "]]", StringComparison.Ordinal);
}
