using System.Data.Common;
using Microsoft.Data.SqlClient;
using SqlFlow.Core.Abstractions;
using SqlFlow.Core.Model;

namespace SqlFlow.SqlServer;

/// <summary>Loads rows into the target using SqlBulkCopy - the fastest path into SQL Server.</summary>
public sealed class SqlBulkLoader : IBulkLoader
{
    public async Task<long> LoadAsync(string connectionString, TargetSpec target, DbDataReader data, LoadPolicy load, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(load);

        await using var connection = new SqlConnection(BulkTuning.ForBulk(connectionString));
        await connection.OpenAsync(ct).ConfigureAwait(false);

        var sourceColumns = new string[data.FieldCount];
        for (var i = 0; i < sourceColumns.Length; i++)
        {
            sourceColumns[i] = data.GetName(i);
        }

        var targetColumns = await ReadTargetColumnsAsync(connection, target, ct).ConfigureAwait(false);
        var destinations = MapColumns(sourceColumns, targetColumns.Select(c => c.Name).ToList(), target.QualifiedName);

        // The engine owns the reader it handed over and disposes it: the wrapper only stands in for it during the copy.
        var rows = OffsetPreservingDataReader.Wrap(
            data, destinations, targetColumns.ToDictionary(c => c.Name, c => c.Type, StringComparer.Ordinal), target.QualifiedName);

        var options = load.TableLock ? SqlBulkCopyOptions.TableLock : SqlBulkCopyOptions.Default;
        using var bulk = new SqlBulkCopy(connection, options, externalTransaction: null)
        {
            DestinationTableName = target.QualifiedName,
            BatchSize = load.BatchSize,
            BulkCopyTimeout = 0,
            EnableStreaming = true,
        };

        for (var i = 0; i < destinations.Count; i++)
        {
            bulk.ColumnMappings.Add(i, destinations[i]);
        }

        await bulk.WriteToServerAsync(rows, ct).ConfigureAwait(false);
        return bulk.RowsCopied64;
    }

    public async Task TruncateAsync(string connectionString, TargetSpec target, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        // TRUNCATE needs a schema-modification lock, so it queues behind every reader and writer on the table.
        // The wait is bounded by the server's lock timeout, never by a client clock.
        await using var command = new SqlCommand($"TRUNCATE TABLE {target.QualifiedName};", connection) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> HoldsRowsAsync(string connectionString, TargetSpec target, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = new SqlCommand(
            $"SELECT CASE WHEN EXISTS (SELECT 1 FROM {target.QualifiedName}) THEN 1 ELSE 0 END;", connection) { CommandTimeout = 0 };
        return (int)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))! == 1;
    }

    /// <summary>
    /// The target column each source column loads into, by source ordinal: the column spelled exactly as the source
    /// names it, otherwise the one column whose name differs from it only in case. The schema step
    /// (<see cref="Core.Engine.SchemaDiffer"/>) compares names ignoring case, as SQL Server's case-insensitive
    /// collations do, so it adds no column <c>NewValue</c> to a table holding <c>Newvalue</c>. SqlBulkCopy matches a
    /// destination name against the table's columns case-sensitively, whatever the collation, so the load names each
    /// column as the table spells it.
    /// </summary>
    /// <param name="sourceColumns">The source reader's field names, in ordinal order.</param>
    /// <param name="targetColumns">The target table's column names, as the table spells them.</param>
    /// <param name="targetName">The target's qualified name, for the error messages.</param>
    /// <exception cref="InvalidOperationException">The target shows no columns; a source column has no target column,
    /// or matches several that differ only in case and none exactly; or two source columns load into one target
    /// column.</exception>
    internal static IReadOnlyList<string> MapColumns(IReadOnlyList<string> sourceColumns, IReadOnlyList<string> targetColumns, string targetName)
    {
        ArgumentNullException.ThrowIfNull(sourceColumns);
        ArgumentNullException.ThrowIfNull(targetColumns);

        if (targetColumns.Count == 0)
        {
            throw new InvalidOperationException(
                $"Target {targetName} shows no columns to load into: the table does not exist, or the load's login cannot see its definition.");
        }

        var exact = new HashSet<string>(targetColumns, StringComparer.Ordinal);
        var ignoringCase = targetColumns.ToLookup(c => c, StringComparer.OrdinalIgnoreCase);
        var loadedFrom = new Dictionary<string, string>(StringComparer.Ordinal);
        var destinations = new string[sourceColumns.Count];
        for (var i = 0; i < sourceColumns.Count; i++)
        {
            var source = sourceColumns[i];
            var destination = exact.Contains(source) ? source : SingleIgnoringCase(source, ignoringCase[source].ToList(), targetName);
            if (!loadedFrom.TryAdd(destination, source))
            {
                throw new InvalidOperationException(
                    $"Source columns '{loadedFrom[destination]}' and '{source}' both load into column '{destination}' of target {targetName}: a source's column names must differ by more than case.");
            }

            destinations[i] = destination;
        }

        return destinations;
    }

    private static string SingleIgnoringCase(string source, List<string> candidates, string targetName) => candidates.Count switch
    {
        1 => candidates[0],
        0 => throw new InvalidOperationException($"Source column '{source}' has no column in target {targetName} to load into."),
        _ => throw new InvalidOperationException(
            $"Source column '{source}' matches {candidates.Count} columns of target {targetName} that differ only in case "
            + $"({string.Join(", ", candidates.Select(c => $"'{c}'"))}) and none exactly, so the load cannot tell which one it fills."),
    };

    /// <summary>The target table's column names, as the table spells them, and their types, in column order.</summary>
    private static async Task<IReadOnlyList<(string Name, string Type)>> ReadTargetColumnsAsync(SqlConnection connection, TargetSpec target, CancellationToken ct)
    {
        const string sql = "SELECT name, TYPE_NAME(system_type_id) FROM sys.columns WHERE object_id = OBJECT_ID(@table) ORDER BY column_id;";

        // A catalog read queues behind uncommitted DDL on the table, as the schema step's read does; the server
        // bounds the wait, never a client clock.
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@table", target.QualifiedName);

        var columns = new List<(string Name, string Type)>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            // A CLR type has no system type name of its own.
            columns.Add((reader.GetString(0), await reader.IsDBNullAsync(1, ct).ConfigureAwait(false) ? string.Empty : reader.GetString(1)));
        }

        return columns;
    }
}
