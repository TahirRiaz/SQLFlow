namespace SqlFlow.Core.Ingestion;

/// <summary>
/// The naming conventions of the engine's own work objects, shared by the runners that create them and by the
/// features that must recognize them as engine-owned rather than user-authored. Keeping the schema name here
/// (rather than only on the runner that creates it) is what lets the source-control scripter skip staging
/// without taking a dependency on the SQL Server runner or restating the literal.
/// </summary>
public static class StagingConventions
{
    /// <summary>The schema hosting every flow's canonical staging and match-key work tables
    /// (<c>[raw].[&lt;targetSchema&gt;_&lt;targetTable&gt;_&lt;flowId&gt;]</c>). Its contents are rebuilt by each run and
    /// dropped on success, so they are transient by design and never part of a database's tracked definition.</summary>
    public const string SchemaName = "raw";

    private const int MaxIdentifierLength = 128;

    /// <summary>
    /// The canonical work table of a flow: the target it feeds plus the flow's id, e.g. <c>arc_Orders_279975153</c> (one
    /// table per flow, rebuilt by every run, so executions never accumulate per-run copies and the owner is readable off the
    /// name). <paramref name="prefix"/> tells a flow's other work tables from its staging table beside them (<c>mkey</c>, the
    /// key match's keys; <see cref="UnfinishedLoad.TablePrefix"/>, the record of a load under way). Characters outside
    /// A-Z/a-z/0-9/_ fold to '_' so any bracketed target identifier yields a plain name, and the traceable middle is trimmed
    /// when the composed name would exceed the 128-character identifier cap; the flow-id suffix is what guarantees
    /// uniqueness, so it is never trimmed.
    /// </summary>
    public static RelationalObject WorkTable(string? prefix, string database, string targetSchema, string targetTable, string flowId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetTable);
        ArgumentException.ThrowIfNullOrWhiteSpace(flowId);
        var lead = string.IsNullOrEmpty(prefix) ? string.Empty : prefix + "_";
        var middle = new string($"{targetSchema}_{targetTable}".Select(c => char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_').ToArray());
        var suffix = "_" + flowId;
        var budget = MaxIdentifierLength - lead.Length - suffix.Length;
        if (middle.Length > budget)
        {
            middle = middle[..budget];
        }

        return new RelationalObject { Database = database, Schema = SchemaName, Name = $"{lead}{middle}{suffix}" };
    }
}
