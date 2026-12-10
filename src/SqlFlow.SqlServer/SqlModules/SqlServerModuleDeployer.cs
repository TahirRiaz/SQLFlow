using System.Data;
using Microsoft.Data.SqlClient;
using SqlFlow.Core;
using SqlFlow.Core.Abstractions;
using SqlFlow.Core.SqlModules;

namespace SqlFlow.SqlServer.SqlModules;

/// <summary>
/// Keeps a flow's SQL modules on SQL Server. For each module it reads what the database holds under the module's name
/// (<c>sys.objects</c> and <c>sys.sql_modules</c>) and compares it with the file: the same definition under the same
/// <c>QUOTED_IDENTIFIER</c> and <c>ANSI_NULLS</c> settings is left alone (no DDL, no schema lock, no plan
/// recompiled); a missing object is created; another definition is replaced with <c>CREATE OR ALTER</c>, which keeps the
/// object's permissions, and the definition it replaced goes to the run's trace first. An object of another type under
/// the module's name is refused: <c>CREATE OR ALTER</c> cannot change an object's type, and a deploy never drops one.
/// The database is the state compared, so nothing is stored beside the module, and an edit made outside the repository
/// is found and replaced like any other difference.
/// </summary>
public sealed class SqlServerModuleDeployer : ISqlModuleDeployer
{
    private const string StateQuery = """
        SELECT RTRIM(o.type), m.definition, m.uses_ansi_nulls, m.uses_quoted_identifier
        FROM sys.objects AS o
        LEFT JOIN sys.sql_modules AS m ON m.object_id = o.object_id
        WHERE o.object_id = OBJECT_ID(@name);
        """;

    /// <inheritdoc/>
    public async Task<IReadOnlyList<SqlModuleDeployment>> DeployAsync(
        string connectionString, string? database, IReadOnlyList<SqlModule> modules, Action<string, string> trace,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(modules);
        ArgumentNullException.ThrowIfNull(trace);
        if (modules.Count == 0)
        {
            return [];
        }

        // A session of its own, never pooled: each deploy sets QUOTED_IDENTIFIER and ANSI_NULLS as its module was written,
        // and no later user of a pooled connection may inherit them.
        var builder = new SqlConnectionStringBuilder(connectionString) { Pooling = false };
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(database) && !string.Equals(connection.Database, database, StringComparison.OrdinalIgnoreCase))
        {
            await connection.ChangeDatabaseAsync(database, ct).ConfigureAwait(false);
        }

        var deployments = new List<SqlModuleDeployment>(modules.Count);
        foreach (var module in modules)
        {
            var current = await ReadStateAsync(connection, module, ct).ConfigureAwait(false);
            SqlModuleOutcome outcome;
            if (current is null)
            {
                outcome = SqlModuleOutcome.Created;
            }
            else if (!string.Equals(current.Type, module.ObjectType, StringComparison.Ordinal))
            {
                throw new SqlFlowException(
                    $"{module.File} defines {module.KindWord} {module.QualifiedName}, but database [{connection.Database}] already holds " +
                    $"{DescribeType(current.Type)} of that name. CREATE OR ALTER cannot change an object's type, and a deploy never drops " +
                    "one: drop or rename the existing object, or give the module another name.");
            }
            else if (Matches(current, module))
            {
                deployments.Add(new SqlModuleDeployment { Module = module, Outcome = SqlModuleOutcome.Unchanged });
                continue;
            }
            else
            {
                trace(SqlModuleDeployment.ReplacedStep, Replaced(module, connection.Database, current.Definition));
                outcome = SqlModuleOutcome.Replaced;
            }

            var settings = $"SET QUOTED_IDENTIFIER {OnOff(module.QuotedIdentifier)}; SET ANSI_NULLS {OnOff(module.AnsiNulls)};";
            trace(SqlModuleDeployment.DeployStep, settings);
            await ExecuteAsync(connection, settings, ct).ConfigureAwait(false);
            trace(SqlModuleDeployment.DeployStep, module.Definition);
            await ExecuteAsync(connection, module.Definition, ct).ConfigureAwait(false);
            deployments.Add(new SqlModuleDeployment { Module = module, Outcome = outcome });
        }

        return deployments;
    }

    private sealed record ModuleState(string Type, string? Definition, bool? UsesAnsiNulls, bool? UsesQuotedIdentifier);

    private static async Task<ModuleState?> ReadStateAsync(SqlConnection connection, SqlModule module, CancellationToken ct)
    {
        await using var command = new SqlCommand(StateQuery, connection) { CommandTimeout = 0 };
        command.Parameters.Add(new SqlParameter("@name", SqlDbType.NVarChar, 600) { Value = module.QualifiedName });
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return new ModuleState(
            reader.GetString(0),
            await reader.IsDBNullAsync(1, ct).ConfigureAwait(false) ? null : reader.GetString(1),
            await reader.IsDBNullAsync(2, ct).ConfigureAwait(false) ? null : reader.GetBoolean(2),
            await reader.IsDBNullAsync(3, ct).ConfigureAwait(false) ? null : reader.GetBoolean(3));
    }

    /// <summary>The database holds the module as the file defines it: the same text from the object keyword on, and the
    /// same two settings. A definition the login cannot read (encrypted, or not visible to it) never matches.</summary>
    private static bool Matches(ModuleState current, SqlModule module)
        => current.Definition is not null
           && current.UsesQuotedIdentifier == module.QuotedIdentifier
           && current.UsesAnsiNulls == module.AnsiNulls
           && string.Equals(
               SqlModuleScript.BodyOf(current.Definition, current.UsesQuotedIdentifier ?? true), module.Body, StringComparison.Ordinal);

    private static string Replaced(SqlModule module, string database, string? definition)
        => $"-- The definition {module.QualifiedName} held in [{database}] before this run replaced it with {module.File}.\n"
           + "-- Kept for the record; never executed.\n"
           + (definition ?? "-- (not readable: the module is encrypted, or this login cannot see its definition)");

    private static async Task ExecuteAsync(SqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new SqlCommand(sql, connection) { CommandType = CommandType.Text, CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string OnOff(bool on) => on ? "ON" : "OFF";

    /// <summary>An object type, as a phrase for a refusal.</summary>
    private static string DescribeType(string type) => type switch
    {
        "U" => "a table",
        "V" => "a view",
        "P" => "a procedure",
        "FN" => "a scalar function",
        "IF" => "an inline table-valued function",
        "TF" => "a multi-statement table-valued function",
        "SN" => "a synonym",
        "TR" => "a trigger",
        "PC" or "FS" or "FT" or "AF" => "a CLR module",
        "SO" => "a sequence",
        _ => $"an object of type {type}",
    };
}
