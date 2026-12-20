using SqlFlow.Core;
using SqlFlow.Core.Ingestion;

namespace SqlFlow.SqlServer.Schema;

/// <summary>Settings for the key-match (deleted-row detection) script. Column names are TARGET names.</summary>
public sealed record MatchKeyScriptOptions
{
    /// <summary>The match keys, as target column names.</summary>
    public required IReadOnlyList<string> KeyColumns { get; init; }

    public MatchKeyAction Action { get; init; } = MatchKeyAction.Tag;

    /// <summary>Skip the action (and report the breach) when more than this percentage of the rows the pass weighs would be
    /// affected: the target's rows within <see cref="TargetFilter"/>, and in tag mode only those not marked deleted yet and
    /// within the ignore window, so rows marked long ago never dilute the share.</summary>
    public int ActionThresholdPercent { get; init; } = 20;

    /// <summary>Skip the action (and report the breach) when more than this many rows would be affected, whatever their share;
    /// null for no bound. A run given it lets through at most what a person was shown (an approval of a withheld key match).</summary>
    public long? ActionThresholdRows { get; init; }

    /// <summary>Tag mode only: tag a row only when its <see cref="DateColumn"/> is within this many months.</summary>
    public int? IgnoreDeletedRowsAfterMonths { get; init; }

    /// <summary>The target date column for the ignore window.</summary>
    public string? DateColumn { get; init; }

    /// <summary>A predicate bounding which target rows the pass may touch (raw-append contract: begins with
    /// <c>" AND "</c>), or null.</summary>
    public string? TargetFilter { get; init; }

    /// <summary>The soft-delete stamp column (DeletedDate_DW). Required for Tag mode.</summary>
    public string? DeletedDateColumn { get; init; }

    /// <summary>The column stamped whenever a row is written (UpdatedDate_DW): a resurrected row is written, so it is
    /// stamped as the upsert stamps a row it updates. A tag leaves it as it is (the tag's moment is the soft-delete
    /// column's). Null to skip.</summary>
    public string? UpdatedDateColumn { get; init; }

    /// <summary>The row-status column (RowStatus_DW), stamped 'D' on tag and reset 'U' on resurrect; null to skip.</summary>
    public string? RowStatusColumn { get; init; }

    /// <summary>Let the action through, as far as the threshold does, when the source key table holds no key. Off, such a
    /// read withholds the action whatever the threshold allows, because it is more often a broken read than a source that
    /// removed everything: a threshold of 100 says no share is too large, not that an empty read is to be trusted.</summary>
    public bool AllowEmptySource { get; init; }
}

/// <summary>The counters the key-match script reports as its single result row.</summary>
public sealed record MatchKeyCounters
{
    /// <summary>The rows the pass weighed before the action: the target's rows within its filter, and in tag mode only those not
    /// marked deleted yet and within the ignore window. The share of them the candidates are is what the threshold holds.</summary>
    public long TotalRows { get; init; }

    /// <summary>Target rows whose keys are missing from the source key set (within the filters/window).</summary>
    public long CandidateRows { get; init; }

    /// <summary>Rows actually tagged or deleted (0 when the threshold was breached).</summary>
    public long AffectedRows { get; init; }

    /// <summary>Tag mode: previously tagged rows whose keys reappeared in the source, now un-tagged.</summary>
    public long ResurrectedRows { get; init; }

    /// <summary>True when the action was skipped: the candidate percentage exceeded the threshold, or the source key table
    /// was empty and <see cref="MatchKeyScriptOptions.AllowEmptySource"/> is off.</summary>
    public bool ThresholdBreached { get; init; }

    /// <summary>True when the source key table held no key.</summary>
    public bool SourceEmpty { get; init; }

    /// <summary>True when the target carried the note an earlier key match left when it withheld its action
    /// (<see cref="MatchKeyNote.PropertyName"/>), as the script found it.</summary>
    public bool NoteFound { get; init; }
}

/// <summary>
/// Generates the key-match (deleted-row detection) script: the target is anti-joined against the flow's
/// canonical key table holding the full distinct SOURCE key set (rebuilt per run by the ingestion runner),
/// and a target row whose key vanished from the source is
/// tagged (DeletedDate_DW, plus RowStatus_DW 'D') or hard-deleted, per the flow's policy. The comparison is
/// NULL-safe (a NULL key matches a NULL key, as the legacy string comparison did). Improvements over the
/// legacy client-side engine, deliberate: the comparison happens in SQL (no stream-misalignment false
/// positives), the action threshold is actually enforced and a breach is reported (legacy carried the column
/// but hardcoded 20 and skipped silently), and a tagged row whose key REAPPEARS in the source is un-tagged
/// (legacy never cleared DeletedDate_DW) and stamped UpdatedDate_DW, so a reader windowing on the update column
/// meets the row again. One script, one result row of counters, which also says whether the source key table was empty and
/// whether the target carries the note an earlier key match left when it withheld its action; <see cref="WriteNote"/> and
/// <see cref="ClearNote"/> keep that note (<see cref="MatchKeyNote"/>). Pure text generation.
/// </summary>
public static class MatchKeyGenerator
{
    public static string Generate(RelationalObject target, RelationalObject keyTable, MatchKeyScriptOptions options)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(keyTable);
        ArgumentNullException.ThrowIfNull(options);

        if (options.KeyColumns.Count == 0)
        {
            throw new SqlFlowException("The key-match pass requires at least one key column.");
        }

        if (options.ActionThresholdPercent is < 0 or > 100)
        {
            throw new SqlFlowException($"ActionThresholdPercent must be 0 to 100, got {options.ActionThresholdPercent}.");
        }

        if (options.ActionThresholdRows is < 0)
        {
            throw new SqlFlowException($"ActionThresholdRows must be 0 or more, got {options.ActionThresholdRows}.");
        }

        if (options.Action == MatchKeyAction.Tag && string.IsNullOrWhiteSpace(options.DeletedDateColumn))
        {
            throw new SqlFlowException("Tag mode requires the DeletedDate column (enable the DeletedDate_DW system column).");
        }

        if (options.IgnoreDeletedRowsAfterMonths is not null && string.IsNullOrWhiteSpace(options.DateColumn))
        {
            throw new SqlFlowException("IgnoreDeletedRowsAfterMonths requires a date column.");
        }

        var trg = Qualify(target);
        var keys = Qualify(keyTable);
        var missing = $"NOT EXISTS (SELECT 1 FROM {keys} AS src WHERE {NullSafeKeyEquality(options.KeyColumns)})";
        var targetFilter = string.IsNullOrWhiteSpace(options.TargetFilter) ? string.Empty : " " + options.TargetFilter.Trim();

        string candidatePredicates;
        string actionStatement;
        if (options.Action == MatchKeyAction.Delete)
        {
            candidatePredicates = string.Empty;
            actionStatement = $"DELETE trg FROM {trg} AS trg WHERE {missing}{targetFilter};";
        }
        else
        {
            var deleted = Escape(options.DeletedDateColumn!);
            var window = options.IgnoreDeletedRowsAfterMonths is { } months
                ? $" AND trg.[{Escape(options.DateColumn!)}] >= DATEADD(MONTH, -{months}, SYSUTCDATETIME())"
                : string.Empty;
            candidatePredicates = $" AND trg.[{deleted}] IS NULL{window}";

            var stamps = $"trg.[{deleted}] = SYSUTCDATETIME()";
            if (!string.IsNullOrWhiteSpace(options.RowStatusColumn))
            {
                stamps += $", trg.[{Escape(options.RowStatusColumn!)}] = 'D'";
            }

            actionStatement =
                $"UPDATE trg SET {stamps} FROM {trg} AS trg WHERE {missing}{candidatePredicates}{targetFilter};";
        }

        // Tag mode also reconciles resurrections: a tagged row whose key is back in the source is un-tagged,
        // independent of the threshold (un-deleting is always safe). Un-tagging changes the row, so it is stamped
        // updated: a reader windowing on the update column would otherwise never meet the row again, and would go
        // on treating it as deleted.
        var resurrect = string.Empty;
        if (options.Action == MatchKeyAction.Tag)
        {
            var deleted = Escape(options.DeletedDateColumn!);
            var resurrectStamps = $"trg.[{deleted}] = NULL";
            if (!string.IsNullOrWhiteSpace(options.UpdatedDateColumn))
            {
                resurrectStamps += $", trg.[{Escape(options.UpdatedDateColumn!)}] = SYSUTCDATETIME()";
            }

            if (!string.IsNullOrWhiteSpace(options.RowStatusColumn))
            {
                resurrectStamps += $", trg.[{Escape(options.RowStatusColumn!)}] = 'U'";
            }

            resurrect = $"""

                UPDATE trg SET {resurrectStamps}
                FROM {trg} AS trg
                WHERE trg.[{deleted}] IS NOT NULL
                  AND EXISTS (SELECT 1 FROM {keys} AS src WHERE {NullSafeKeyEquality(options.KeyColumns)}){targetFilter};
                SET @Resurrected = @@ROWCOUNT;
                """;
        }

        // The action is withheld when the source read no key at all, unless the flow says its source may be empty.
        var emptySource = options.AllowEmptySource
            ? string.Empty
            : """

                IF @SourceEmpty = 1 AND @Candidates > 0
                    SET @Breached = 1;
                """;

        // A run given a bound on rows withholds the action when more would be marked or deleted, whatever their share.
        var aboveRows = options.ActionThresholdRows is { } rows
            ? $"@Candidates > {rows.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            : null;
        var rowBound = aboveRows is null
            ? string.Empty
            : $"""

                IF {aboveRows}
                    SET @Breached = 1;
                """;
        var aboveShare = $"@Candidates * 100.0 / @Total > {options.ActionThresholdPercent}";

        // The share is of the rows the pass weighs, the population its candidates are drawn from: within the target filter,
        // and in tag mode not marked yet and within the ignore window. A table whose earlier marks were counted would let a
        // broken read of what is left through: after 80 of 100 rows are marked, losing the other 20 is all of the live rows,
        // not 20% of the table.
        //
        // The rows are counted before the action and read again by it, and another writer may add rows in between (a second
        // flow loading the same table). So the action runs in a transaction, and when it touched more rows than were
        // counted, the larger count is held to the same bounds: above them it is rolled back, and withheld as if it had
        // been counted so.
        return $"""
            SET NOCOUNT ON;
            SET XACT_ABORT ON;
            DECLARE @Total bigint = 0, @Candidates bigint = 0, @Affected bigint = 0, @Resurrected bigint = 0, @Breached bit = 0;
            SELECT @Total = COUNT_BIG(*) FROM {trg} AS trg WHERE 1=1{candidatePredicates}{targetFilter};
            SELECT @Candidates = COUNT_BIG(*) FROM {trg} AS trg WHERE {missing}{candidatePredicates}{targetFilter};
            DECLARE @SourceEmpty bit = CASE WHEN EXISTS (SELECT 1 FROM {keys}) THEN 0 ELSE 1 END;
            IF @Total > 0 AND {aboveShare}
                SET @Breached = 1;{rowBound}{emptySource}
            IF @Breached = 0 AND @Candidates > 0
            BEGIN
                BEGIN TRANSACTION;
                {actionStatement}
                SET @Affected = @@ROWCOUNT;
                IF @Affected > @Candidates
                BEGIN
                    SET @Total = @Total + @Affected - @Candidates;
                    SET @Candidates = @Affected;
                    IF {aboveShare}{(aboveRows is null ? string.Empty : $" OR {aboveRows}")}
                    BEGIN
                        ROLLBACK TRANSACTION;
                        SET @Affected = 0;
                        SET @Breached = 1;
                    END;
                END;
                IF @@TRANCOUNT > 0
                    COMMIT TRANSACTION;
            END;
            {resurrect}
            SELECT @Total AS TotalRows, @Candidates AS CandidateRows, @Affected AS AffectedRows, @Resurrected AS ResurrectedRows, @Breached AS ThresholdBreached,
                   @SourceEmpty AS SourceEmpty,
                   CAST(CASE WHEN EXISTS ({NoteLookup(target)}) THEN 1 ELSE 0 END AS bit) AS NoteFound;
            """;
    }

    /// <summary>
    /// The statement that leaves <paramref name="note"/> on <paramref name="target"/> as its extended property
    /// <see cref="MatchKeyNote.PropertyName"/>, replacing a note an earlier run left. Changing an extended property needs ALTER
    /// on the table.
    /// </summary>
    public static string WriteNote(RelationalObject target, MatchKeyNote note)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(note);
        var value = Literal(note.ToJson());
        return $"""
            IF EXISTS ({NoteLookup(target)})
                EXEC sys.sp_updateextendedproperty @name = N'{MatchKeyNote.PropertyName}', @value = N'{value}',
                     @level0type = N'SCHEMA', @level0name = N'{Literal(target.Schema)}', @level1type = N'TABLE', @level1name = N'{Literal(target.Name)}';
            ELSE
                EXEC sys.sp_addextendedproperty @name = N'{MatchKeyNote.PropertyName}', @value = N'{value}',
                     @level0type = N'SCHEMA', @level0name = N'{Literal(target.Schema)}', @level1type = N'TABLE', @level1name = N'{Literal(target.Name)}';
            """;
    }

    /// <summary>The statement that takes the note off <paramref name="target"/>, when it carries one.</summary>
    public static string ClearNote(RelationalObject target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return $"""
            IF EXISTS ({NoteLookup(target)})
                EXEC sys.sp_dropextendedproperty @name = N'{MatchKeyNote.PropertyName}',
                     @level0type = N'SCHEMA', @level0name = N'{Literal(target.Schema)}', @level1type = N'TABLE', @level1name = N'{Literal(target.Name)}';
            """;
    }

    /// <summary>The note's extended property on the target table, as a subquery.</summary>
    private static string NoteLookup(RelationalObject target)
        => $"SELECT 1 FROM sys.extended_properties AS ep WHERE ep.class = 1 AND ep.minor_id = 0 AND ep.name = N'{MatchKeyNote.PropertyName}' "
           + $"AND ep.major_id = OBJECT_ID(N'{Literal(Qualify(target))}', N'U')";

    private static string Literal(string text) => text.Replace("'", "''", StringComparison.Ordinal);

    // NULL-safe key equality: a NULL key matches a NULL key (the legacy string comparison treated NULLs as
    // equal), so a NULL-keyed target row is never reported missing against a NULL-keyed source row.
    private static string NullSafeKeyEquality(IReadOnlyList<string> keys)
        => string.Join(" AND ", keys.Select(k =>
            $"(src.[{Escape(k)}] = trg.[{Escape(k)}] OR (src.[{Escape(k)}] IS NULL AND trg.[{Escape(k)}] IS NULL))"));

    private static string Qualify(RelationalObject relationalObject)
        => $"[{Escape(relationalObject.Schema)}].[{Escape(relationalObject.Name)}]";

    private static string Escape(string identifier) => identifier.Replace("]", "]]", StringComparison.Ordinal);
}
