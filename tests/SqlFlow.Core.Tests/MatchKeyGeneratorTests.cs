using SqlFlow.Core;
using SqlFlow.Core.Ingestion;
using SqlFlow.SqlServer.Schema;
using Xunit;

namespace SqlFlow.Tests;

public sealed class MatchKeyGeneratorTests
{
    private static RelationalObject Target => new() { Database = "DW", Schema = "raw", Name = "Orders" };
    private static RelationalObject KeyTable => new() { Database = "DW", Schema = "raw", Name = "mkey_7_20240101_ab12cd34" };

    private static MatchKeyScriptOptions DefaultTagOptions(string[] keys) => new()
    {
        KeyColumns = keys,
        Action = MatchKeyAction.Tag,
        ActionThresholdPercent = 20,
        DeletedDateColumn = "DeletedDate_DW",
    };

    private static MatchKeyScriptOptions DeleteOptions(string[] keys) => new()
    {
        KeyColumns = keys,
        Action = MatchKeyAction.Delete,
        ActionThresholdPercent = 20,
    };

    [Fact]
    public void Generate_TagMode_ContainsTagUpdate_And_ResurrectUpdate()
    {
        var sql = MatchKeyGenerator.Generate(Target, KeyTable, DefaultTagOptions(["OrderId"]));

        Assert.Contains("UPDATE trg SET trg.[DeletedDate_DW] = SYSUTCDATETIME()", sql, StringComparison.Ordinal);
        Assert.Contains("UPDATE trg SET trg.[DeletedDate_DW] = NULL", sql, StringComparison.Ordinal);
        Assert.Contains("@Resurrected = @@ROWCOUNT", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("DELETE trg FROM", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_DeleteMode_ContainsHardDelete_And_NoResurrect()
    {
        var sql = MatchKeyGenerator.Generate(Target, KeyTable, DeleteOptions(["OrderId"]));

        Assert.Contains("DELETE trg FROM", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("@Resurrected = @@ROWCOUNT", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("DeletedDate_DW", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_NullSafeKeyEquality_InSql()
    {
        var sql = MatchKeyGenerator.Generate(Target, KeyTable, DefaultTagOptions(["OrderId", "Region"]));

        Assert.Contains("src.[OrderId] = trg.[OrderId] OR (src.[OrderId] IS NULL AND trg.[OrderId] IS NULL)", sql, StringComparison.Ordinal);
        Assert.Contains("src.[Region] = trg.[Region] OR (src.[Region] IS NULL AND trg.[Region] IS NULL)", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_ThresholdGuard_InSql()
    {
        var sql = MatchKeyGenerator.Generate(Target, KeyTable, DefaultTagOptions(["OrderId"]));

        Assert.Contains("@Candidates * 100.0 / @Total > 20", sql, StringComparison.Ordinal);
        Assert.Contains("SET @Breached = 1", sql, StringComparison.Ordinal);
        Assert.Contains("IF @Breached = 0 AND @Candidates > 0", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_RowStatusColumn_StampedOnTag_ResetOnResurrect()
    {
        var options = new MatchKeyScriptOptions
        {
            KeyColumns = ["OrderId"],
            Action = MatchKeyAction.Tag,
            ActionThresholdPercent = 20,
            DeletedDateColumn = "DeletedDate_DW",
            RowStatusColumn = "RowStatus_DW",
        };

        var sql = MatchKeyGenerator.Generate(Target, KeyTable, options);

        Assert.Contains("trg.[RowStatus_DW] = 'D'", sql, StringComparison.Ordinal);
        Assert.Contains("trg.[RowStatus_DW] = 'U'", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_UpdatedDateColumn_StampedOnResurrect_NotOnTag()
    {
        var options = DefaultTagOptions(["OrderId"]) with { UpdatedDateColumn = "UpdatedDate_DW", RowStatusColumn = "RowStatus_DW" };

        var sql = MatchKeyGenerator.Generate(Target, KeyTable, options);

        // Un-tagging writes the row, so it is stamped as the upsert stamps a row it updates; the tag's own moment is
        // DeletedDate_DW, and it leaves the update column where the load put it.
        Assert.Contains(
            "UPDATE trg SET trg.[DeletedDate_DW] = NULL, trg.[UpdatedDate_DW] = SYSUTCDATETIME(), trg.[RowStatus_DW] = 'U'", sql, StringComparison.Ordinal);
        Assert.Contains("UPDATE trg SET trg.[DeletedDate_DW] = SYSUTCDATETIME(), trg.[RowStatus_DW] = 'D' FROM", sql, StringComparison.Ordinal);
        Assert.Single(sql.Split("[UpdatedDate_DW]").Skip(1));
    }

    [Fact]
    public void Generate_NoUpdatedDateColumn_ResurrectStampsNothingElse()
    {
        var sql = MatchKeyGenerator.Generate(Target, KeyTable, DefaultTagOptions(["OrderId"]));

        Assert.Contains("UPDATE trg SET trg.[DeletedDate_DW] = NULL\n", sql.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.DoesNotContain("UpdatedDate_DW", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_IgnoreWindow_AddsDatePredicate_CandidateOnly()
    {
        var options = new MatchKeyScriptOptions
        {
            KeyColumns = ["OrderId"],
            Action = MatchKeyAction.Tag,
            ActionThresholdPercent = 20,
            DeletedDateColumn = "DeletedDate_DW",
            IgnoreDeletedRowsAfterMonths = 6,
            DateColumn = "OrderDate",
        };

        var sql = MatchKeyGenerator.Generate(Target, KeyTable, options);

        Assert.Contains("DATEADD(MONTH, -6", sql, StringComparison.Ordinal);
        Assert.Contains("[OrderDate]", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_TargetFilter_AppendedToPredicates()
    {
        var options = new MatchKeyScriptOptions
        {
            KeyColumns = ["OrderId"],
            Action = MatchKeyAction.Tag,
            ActionThresholdPercent = 20,
            DeletedDateColumn = "DeletedDate_DW",
            TargetFilter = "AND Region = 'NA'",
        };

        var sql = MatchKeyGenerator.Generate(Target, KeyTable, options);

        var count = System.Text.RegularExpressions.Regex.Count(sql, "AND Region = 'NA'");
        Assert.True(count >= 2, $"TargetFilter should appear in candidate count and in action statement; found {count}.");
    }

    [Fact]
    public void Generate_NoKeyColumns_Throws()
    {
        var options = new MatchKeyScriptOptions
        {
            KeyColumns = [],
            Action = MatchKeyAction.Tag,
            DeletedDateColumn = "DeletedDate_DW",
        };

        Assert.Throws<SqlFlowException>(() => MatchKeyGenerator.Generate(Target, KeyTable, options));
    }

    [Fact]
    public void Generate_TagModeWithoutDeletedDateColumn_Throws()
    {
        var options = new MatchKeyScriptOptions
        {
            KeyColumns = ["OrderId"],
            Action = MatchKeyAction.Tag,
            DeletedDateColumn = null,
        };

        var ex = Assert.Throws<SqlFlowException>(() => MatchKeyGenerator.Generate(Target, KeyTable, options));
        Assert.Contains("DeletedDate", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Generate_IgnoreWindowWithoutDateColumn_Throws()
    {
        var options = new MatchKeyScriptOptions
        {
            KeyColumns = ["OrderId"],
            Action = MatchKeyAction.Tag,
            DeletedDateColumn = "DeletedDate_DW",
            IgnoreDeletedRowsAfterMonths = 3,
            DateColumn = null,
        };

        var ex = Assert.Throws<SqlFlowException>(() => MatchKeyGenerator.Generate(Target, KeyTable, options));
        Assert.Contains("date column", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Generate_ThresholdOutOfRange_Throws()
    {
        var options = new MatchKeyScriptOptions
        {
            KeyColumns = ["OrderId"],
            Action = MatchKeyAction.Delete,
            ActionThresholdPercent = 101,
        };

        Assert.Throws<SqlFlowException>(() => MatchKeyGenerator.Generate(Target, KeyTable, options));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void Generate_ThresholdBoundaryValues_Valid(int threshold)
    {
        var options = new MatchKeyScriptOptions
        {
            KeyColumns = ["OrderId"],
            Action = MatchKeyAction.Delete,
            ActionThresholdPercent = threshold,
        };

        var sql = MatchKeyGenerator.Generate(Target, KeyTable, options);
        Assert.Contains($"100.0 / @Total > {threshold}", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_ThresholdNegative_Throws()
    {
        var options = new MatchKeyScriptOptions
        {
            KeyColumns = ["OrderId"],
            Action = MatchKeyAction.Delete,
            ActionThresholdPercent = -1,
        };

        Assert.Throws<SqlFlowException>(() => MatchKeyGenerator.Generate(Target, KeyTable, options));
    }

    [Fact]
    public void Generate_ThresholdIsStrictlyGreaterThan_NotGte()
    {
        // The guard is ">" not ">=": exactly N% affected is NOT a breach.
        // An operator reading this SQL should know equal-to-threshold is allowed through.
        var sql = MatchKeyGenerator.Generate(Target, KeyTable, DefaultTagOptions(["OrderId"]));
        Assert.Contains($"@Candidates * 100.0 / @Total > {20}", sql, StringComparison.Ordinal);
        Assert.DoesNotContain($"@Candidates * 100.0 / @Total >= {20}", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_TargetFilter_AppearsInResurrectClause_TagMode()
    {
        var options = new MatchKeyScriptOptions
        {
            KeyColumns = ["OrderId"],
            Action = MatchKeyAction.Tag,
            ActionThresholdPercent = 20,
            DeletedDateColumn = "DeletedDate_DW",
            TargetFilter = "AND Region = 'NA'",
        };

        var sql = MatchKeyGenerator.Generate(Target, KeyTable, options);

        // TargetFilter must appear in: candidate SELECT, tag UPDATE, and resurrect UPDATE.
        var count = System.Text.RegularExpressions.Regex.Count(sql, "AND Region = 'NA'");
        Assert.True(count >= 3, $"TargetFilter should appear in candidate SELECT, tag UPDATE, and resurrect UPDATE; found {count}.");
    }

    [Fact]
    public void Generate_DeleteMode_TargetFilter_AppendedToDelete()
    {
        var options = new MatchKeyScriptOptions
        {
            KeyColumns = ["OrderId"],
            Action = MatchKeyAction.Delete,
            ActionThresholdPercent = 20,
            TargetFilter = "AND Region = 'EU'",
        };

        var sql = MatchKeyGenerator.Generate(Target, KeyTable, options);

        Assert.Contains("DELETE trg FROM", sql, StringComparison.Ordinal);
        Assert.Contains("AND Region = 'EU'", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_ClosingSelectRow_HasAllCounterAliases()
    {
        var sql = MatchKeyGenerator.Generate(Target, KeyTable, DefaultTagOptions(["OrderId"]));

        Assert.Contains("TotalRows", sql, StringComparison.Ordinal);
        Assert.Contains("CandidateRows", sql, StringComparison.Ordinal);
        Assert.Contains("AffectedRows", sql, StringComparison.Ordinal);
        Assert.Contains("ResurrectedRows", sql, StringComparison.Ordinal);
        Assert.Contains("ThresholdBreached", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_SquareBracketInIdentifier_IsEscaped()
    {
        // The generator qualifies objects as [schema].[name] (2-part, SQL runs in the target DB context).
        // Bracket escaping is validated on both the table name and the key column name.
        var target = new RelationalObject { Database = "db", Schema = "ra]w", Name = "Or]ders" };
        var sql = MatchKeyGenerator.Generate(target, KeyTable, DefaultTagOptions(["Or]erId"]));

        Assert.Contains("[ra]]w]", sql, StringComparison.Ordinal);
        Assert.Contains("[Or]]ders]", sql, StringComparison.Ordinal);
        Assert.Contains("[Or]]erId]", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithholdsAnEmptySourceRead_UnlessTheFlowAllowsOne()
    {
        // A threshold of 100 says no share is too large; it does not say an empty read is to be trusted.
        var held = MatchKeyGenerator.Generate(Target, KeyTable, DefaultTagOptions(["OrderId"]) with { ActionThresholdPercent = 100 });
        Assert.Contains("IF @SourceEmpty = 1 AND @Candidates > 0", held, StringComparison.Ordinal);

        var allowed = MatchKeyGenerator.Generate(Target, KeyTable, DefaultTagOptions(["OrderId"]) with { ActionThresholdPercent = 100, AllowEmptySource = true });
        Assert.DoesNotContain("IF @SourceEmpty = 1", allowed, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_ReportsAnEmptySourceAndANoteAnEarlierRunLeft()
    {
        var sql = MatchKeyGenerator.Generate(Target, KeyTable, DefaultTagOptions(["OrderId"]));

        Assert.Contains("@SourceEmpty AS SourceEmpty", sql, StringComparison.Ordinal);
        Assert.Contains($"ep.name = N'{MatchKeyNote.PropertyName}'", sql, StringComparison.Ordinal);
        Assert.Contains("OBJECT_ID(N'[raw].[Orders]', N'U')", sql, StringComparison.Ordinal);
        Assert.Contains("AS NoteFound", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void WriteNote_AddsOrReplacesTheTablesNote_WithQuotesEscaped()
    {
        var note = new MatchKeyNote
        {
            Flow = "o'brien-ing",
            RunId = Guid.Parse("01a2628c-326a-7f17-8f66-d50cd05ec44a"),
            AtUtc = new DateTime(2026, 12, 11, 0, 25, 0, DateTimeKind.Utc),
            Action = "tag",
            Reason = MatchKeyWithheldReasons.Threshold,
            CandidateRows = 21,
            TotalRows = 25,
            ThresholdPercent = 20,
        };

        var quoted = new RelationalObject { Database = "DW", Schema = "raw", Name = "Or'ders" };
        var sql = MatchKeyGenerator.WriteNote(quoted, note);

        Assert.Contains("sys.sp_updateextendedproperty", sql, StringComparison.Ordinal);
        Assert.Contains("sys.sp_addextendedproperty", sql, StringComparison.Ordinal);
        Assert.Contains("@level0name = N'raw'", sql, StringComparison.Ordinal);
        Assert.Contains("@level1name = N'Or''ders'", sql, StringComparison.Ordinal);
        Assert.Contains("OBJECT_ID(N'[raw].[Or''ders]', N'U')", sql, StringComparison.Ordinal);
        // The note's JSON escapes a quote itself, so nothing in the value can end the literal it is written in.
        Assert.DoesNotContain("o'brien", sql, StringComparison.Ordinal);
        Assert.Contains("brien-ing", sql, StringComparison.Ordinal);
        Assert.Contains("sys.sp_dropextendedproperty", MatchKeyGenerator.ClearNote(quoted), StringComparison.Ordinal);
    }

    [Fact]
    public void ANote_ReadsBackAsWritten_AndRefusesTextItDidNotWrite()
    {
        var note = new MatchKeyNote
        {
            Flow = "templates-02-ing",
            RunId = Guid.Parse("01a2628c-326a-7f17-8f66-d50cd05ec44a"),
            AtUtc = new DateTime(2026, 12, 11, 0, 25, 0, DateTimeKind.Utc),
            Action = "tag",
            Reason = MatchKeyWithheldReasons.Threshold,
            CandidateRows = 21,
            TotalRows = 25,
            ThresholdPercent = 20,
        };

        Assert.True(MatchKeyNote.TryParse(note.ToJson(), out var read, out var problem), problem);
        Assert.Equal(note, read);
        Assert.Equal(
            "the key match of templates-02-ing run 01a2628c-326a-7f17-8f66-d50cd05ec44a at 2026-12-11 00:25 UTC withheld 21 of 25 marks (84%) above its 20% threshold",
            read!.Describe());

        Assert.False(MatchKeyNote.TryParse("not json", out var none, out var why));
        Assert.Null(none);
        Assert.Contains(MatchKeyNote.PropertyName, why, StringComparison.Ordinal);
        Assert.False(MatchKeyNote.TryParse("{\"flow\":\"x\"}", out _, out _));
    }

    [Fact]
    public void Generate_WeighsTheRowsItCouldStillMark_NotTheMarksOfEarlierRuns()
    {
        // In tag mode the share is of the unmarked rows within the filter and the ignore window: the population the candidates
        // are drawn from. Counting rows marked long ago would let a broken read of what is left through.
        var tag = MatchKeyGenerator.Generate(Target, KeyTable, DefaultTagOptions(["OrderId"]) with
        {
            TargetFilter = " AND trg.[Region] = N'north'",
            IgnoreDeletedRowsAfterMonths = 6,
            DateColumn = "ModifiedDate",
        });
        Assert.Contains(
            "SELECT @Total = COUNT_BIG(*) FROM [raw].[Orders] AS trg WHERE 1=1 AND trg.[DeletedDate_DW] IS NULL AND trg.[ModifiedDate] >= DATEADD(MONTH, -6, SYSUTCDATETIME()) AND trg.[Region] = N'north';",
            tag, StringComparison.Ordinal);

        // A key match that deletes leaves no marks: it weighs the rows within its filter.
        var delete = MatchKeyGenerator.Generate(Target, KeyTable, DeleteOptions(["OrderId"]) with { TargetFilter = " AND trg.[Region] = N'north'" });
        Assert.Contains("SELECT @Total = COUNT_BIG(*) FROM [raw].[Orders] AS trg WHERE 1=1 AND trg.[Region] = N'north';", delete, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_ABoundOnRows_WithholdsWhenMoreWouldBeMarked_WhateverTheirShare()
    {
        var bounded = MatchKeyGenerator.Generate(Target, KeyTable, DefaultTagOptions(["OrderId"]) with { ActionThresholdPercent = 100, ActionThresholdRows = 640 });
        Assert.Contains("IF @Candidates > 640", bounded, StringComparison.Ordinal);
        Assert.True(
            bounded.IndexOf("IF @Candidates > 640", StringComparison.Ordinal) < bounded.IndexOf("IF @Breached = 0 AND @Candidates > 0", StringComparison.Ordinal),
            "The bound must be weighed before the action runs.");

        var unbounded = MatchKeyGenerator.Generate(Target, KeyTable, DefaultTagOptions(["OrderId"]));
        Assert.DoesNotContain("IF @Candidates >", unbounded, StringComparison.Ordinal);

        var none = MatchKeyGenerator.Generate(Target, KeyTable, DefaultTagOptions(["OrderId"]) with { ActionThresholdRows = 0 });
        Assert.Contains("IF @Candidates > 0", none, StringComparison.Ordinal);

        var ex = Assert.Throws<SqlFlowException>(() =>
            MatchKeyGenerator.Generate(Target, KeyTable, DefaultTagOptions(["OrderId"]) with { ActionThresholdRows = -1 }));
        Assert.Contains("ActionThresholdRows must be 0 or more", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ANote_SaysTheRowsItsRunAllowed_WhenThatBoundHeldThem()
    {
        var note = new MatchKeyNote
        {
            Flow = "templates-02-ing",
            RunId = Guid.Parse("01a2628c-326a-7f17-8f66-d50cd05ec44a"),
            AtUtc = new DateTime(2026, 12, 11, 0, 25, 0, DateTimeKind.Utc),
            Action = "tag",
            Reason = MatchKeyWithheldReasons.Threshold,
            CandidateRows = 22,
            TotalRows = 24,
            ThresholdPercent = 100,
            ThresholdFromRun = true,
            ThresholdRows = 21,
        };

        Assert.True(MatchKeyNote.TryParse(note.ToJson(), out var read, out var problem), problem);
        Assert.Equal(note, read);
        Assert.EndsWith("withheld 22 of 24 marks (91.7%) above the 21 row(s) its run allowed", read!.Describe(), StringComparison.Ordinal);
        Assert.False(MatchKeyNote.TryParse(note.ToJson().Replace("\"thresholdRows\":21", "\"thresholdRows\":-1", StringComparison.Ordinal), out _, out _));
    }

    [Fact]
    public void ARunsKeyMatch_IsReadFromWhatItKept_OrNoneWhenItKeptNone()
    {
        var kept = """
            {"action":"tag","thresholdPercent":100,"flowThresholdPercent":20,"thresholdFromRun":true,"thresholdRows":640,
             "sourceKeys":160,"totalRows":800,"candidateRows":700,"affectedRows":0,"resurrectedRows":0,"withheld":"threshold"}
            """;
        var outcome = MatchKeyOutcome.FromJson(kept);
        Assert.NotNull(outcome);
        Assert.Equal(("tag", 100, 20, true, 640L), (outcome!.Action, outcome.ThresholdPercent, outcome.FlowThresholdPercent, outcome.ThresholdFromRun, outcome.ThresholdRows));
        Assert.Equal((800L, 700L, 0L, MatchKeyWithheldReasons.Threshold), (outcome.TotalRows, outcome.CandidateRows, outcome.AffectedRows, outcome.Withheld));
        Assert.Equal(87.5, outcome.CandidatePercent);

        Assert.Null(MatchKeyOutcome.FromJson(null));
        Assert.Null(MatchKeyOutcome.FromJson(" "));
        Assert.Contains("JSON Array", Assert.Throws<SqlFlowException>(() => MatchKeyOutcome.FromJson("[1]")).Message, StringComparison.Ordinal);
        Assert.Contains("JSON Null", Assert.Throws<SqlFlowException>(() => MatchKeyOutcome.FromJson("null")).Message, StringComparison.Ordinal);
        var ex = Assert.Throws<SqlFlowException>(() => MatchKeyOutcome.FromJson("""{"action":"tag"}"""));
        Assert.StartsWith("The run's key match outcome is not one this engine reads", ex.Message, StringComparison.Ordinal);
    }
}
