using Microsoft.Data.SqlClient;
using SqlFlow.Core.Ingestion;
using SqlFlow.Core.Runs;
using SqlFlow.SqlServer.Schema;
using Xunit;

namespace SqlFlow.Tests.Integration;

/// <summary>
/// A key match that withholds its action, and a run that gives the key match a threshold of its own, against the real
/// sink: a withheld action is a run warning, the run's result says what it withheld, and the target carries a note
/// (<see cref="MatchKeyNote"/>) until a key match acts; a run's own threshold applies to that run alone, and still withholds
/// the action when the source's keys read none.
/// </summary>
[Trait("Category", "Integration")]
public sealed class MatchKeyThresholdIntegrationTests
{
    private const int FlowId = 89;

    /// <summary>Every event a run raises, with its level, as the run log keeps it.</summary>
    private sealed class RecordingSink : IRunEventSink
    {
        public List<(RunLogLevel Level, string Step, string Message)> Events { get; } = [];

        public RunLogLevel Level => RunLogLevel.Trace;

        public void Log(RunLogLevel level, string stepName, string message) => Events.Add((level, stepName, message));

        public IReadOnlyList<string> Warnings(string step)
            => Events.Where(e => e.Level == RunLogLevel.Warning && e.Step == step).Select(e => e.Message).ToList();
    }

    private static IngestionFlow BuildFlow(string src, string trg, bool matchKeys = true) => new()
    {
        FlowId = FlowId,
        SysAlias = "templates-ing",
        Source = new IngestionSource { Server = "sink", Table = new RelationalObject { Database = "db", Schema = "dbo", Name = src } },
        Target = new IngestionTarget { Server = "sink", Table = new RelationalObject { Database = "db", Schema = "dbo", Name = trg } },
        Load = new IngestionLoadPolicy { KeyColumns = ["Id"], MatchKeysInSourceAndTarget = matchKeys },
        MatchKeys = new MatchKeyPolicy { Action = MatchKeyAction.Tag, ActionThresholdPercent = 20 },
        SystemColumns = new SystemColumnsPolicy { InsertedDate = true, UpdatedDate = true, DeletedDate = true },
    };

    private static IngestionRunOptions Options(RecordingSink sink, int? threshold = null, long? rows = null) => new()
    {
        Events = sink,
        Parameters = threshold is null && rows is null
            ? RunParameters.None
            : new RunParameters { MatchKeysThresholdPercent = threshold, MatchKeysThresholdRows = rows },
    };

    [SkippableFact]
    public async Task A_withheld_key_match_is_a_warning_and_leaves_a_note_until_a_run_given_its_own_threshold_marks_them()
    {
        var cs = IntegrationDb.Require();
        const string src = "_SfMKT_Src";
        const string trg = "_SfMKT_Trg";
        await ResetAsync(cs, src, trg);
        await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{src}] ([Id] int NOT NULL, [Name] nvarchar(50) NULL);");
        await IntegrationDb.ExecuteAsync(cs,
            $"INSERT INTO [dbo].[{src}] SELECT TOP (25) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), N'template' FROM sys.all_objects;");

        try
        {
            var runner = RelationalIngestionHarness.BuildRunner();
            var flow = BuildFlow(src, trg);
            var load = await runner.RunAsync(flow, Options(new RecordingSink()));
            Assert.True(load.Success, load.Error);
            Assert.Equal(25, await IntegrationDb.RowCountAsync(cs, trg));

            // One template leaves: 1 of 25 (4%) is within the flow's 20%, so it is marked.
            await IntegrationDb.ExecuteAsync(cs, $"DELETE FROM [dbo].[{src}] WHERE [Id] = 25;");
            var one = await runner.RunAsync(flow, Options(new RecordingSink()));
            Assert.True(one.Success, one.Error);
            Assert.Equal(1, one.RowsDeleted);

            // 21 more leave, 3 stay: 21 of the 24 rows not marked yet (87.5%) is above 20%, so the key match withholds its
            // action. The run still succeeds, says so as a warning, keeps what it withheld in its result, and leaves the note on
            // the table. The row marked before is not weighed: its share is of the rows the key match could still mark.
            await IntegrationDb.ExecuteAsync(cs, $"DELETE FROM [dbo].[{src}] WHERE [Id] > 3;");
            var held = new RecordingSink();
            var withheld = await runner.RunAsync(flow, Options(held));
            Assert.True(withheld.Success, withheld.Error);
            Assert.Equal(0, withheld.RowsDeleted);
            var outcome = Assert.IsType<MatchKeyOutcome>(withheld.MatchKeys);
            Assert.Equal(MatchKeyWithheldReasons.Threshold, outcome.Withheld);
            Assert.Equal((21L, 24L, 0L, 20, false), (outcome.CandidateRows, outcome.TotalRows, outcome.AffectedRows, outcome.ThresholdPercent, outcome.ThresholdFromRun));
            var warning = Assert.Single(held.Warnings("matchkeys"));
            Assert.Contains("21 of 24 target row(s) (87.5%)", warning, StringComparison.Ordinal);
            Assert.Contains("approve them on this run's page (Approve)", warning, StringComparison.Ordinal);
            Assert.Equal(1, await TaggedAsync(cs, trg));

            var note = await NoteAsync(cs, trg);
            Assert.NotNull(note);
            Assert.Equal(("templates-ing", withheld.RunId, 21L, 24L, 20), (note!.Flow, note.RunId, note.CandidateRows, note.TotalRows, note.ThresholdPercent));
            Assert.Equal(MatchKeyWithheldReasons.Threshold, note.Reason);
            Assert.False(note.ThresholdFromRun);

            // The same run given its own threshold of 100 marks all 21, raises no warning, and takes the note off.
            var lifted = new RecordingSink();
            var given = await runner.RunAsync(flow, Options(lifted, threshold: 100));
            Assert.True(given.Success, given.Error);
            Assert.Equal(21, given.RowsDeleted);
            Assert.Equal((100, 20, true, (string?)null), (given.MatchKeys!.ThresholdPercent, given.MatchKeys.FlowThresholdPercent, given.MatchKeys.ThresholdFromRun, given.MatchKeys.Withheld));
            Assert.Empty(lifted.Warnings("matchkeys"));
            Assert.Contains(lifted.Events, e => e.Step == "matchkeys" && e.Message.Contains("this run's own threshold: 100%", StringComparison.Ordinal));
            Assert.Equal(22, await TaggedAsync(cs, trg));
            Assert.Null(await NoteAsync(cs, trg));

            // The next run, given nothing, is held to the flow's 20% again: the 21 come back, then leave again, and are withheld.
            var after = await runner.RunAsync(flow, Options(new RecordingSink()));
            Assert.Equal((20, false), (after.MatchKeys!.ThresholdPercent, after.MatchKeys.ThresholdFromRun));
            await IntegrationDb.ExecuteAsync(cs,
                $"INSERT INTO [dbo].[{src}] SELECT TOP (21) 3 + ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), N'template' FROM sys.all_objects;");
            var back = await runner.RunAsync(flow, Options(new RecordingSink()));
            Assert.Equal(21, back.MatchKeys!.ResurrectedRows);
            await IntegrationDb.ExecuteAsync(cs, $"DELETE FROM [dbo].[{src}] WHERE [Id] > 3;");
            var again = new RecordingSink();
            var heldAgain = await runner.RunAsync(flow, Options(again));
            Assert.Equal(MatchKeyWithheldReasons.Threshold, heldAgain.MatchKeys!.Withheld);
            Assert.Single(again.Warnings("matchkeys"));
            Assert.Equal(heldAgain.RunId, (await NoteAsync(cs, trg))!.RunId);
        }
        finally
        {
            await ResetAsync(cs, src, trg);
        }
    }

    [SkippableFact]
    public async Task An_approval_lets_through_exactly_the_rows_it_was_shown_and_holds_them_all_again_when_the_source_lost_more()
    {
        var cs = IntegrationDb.Require();
        const string src = "_SfMKT_ApproveSrc";
        const string trg = "_SfMKT_ApproveTrg";
        await ResetAsync(cs, src, trg);
        await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{src}] ([Id] int NOT NULL, [Name] nvarchar(50) NULL);");
        await IntegrationDb.ExecuteAsync(cs,
            $"INSERT INTO [dbo].[{src}] SELECT TOP (25) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), N'template' FROM sys.all_objects;");

        try
        {
            var runner = RelationalIngestionHarness.BuildRunner();
            var flow = BuildFlow(src, trg);
            Assert.True((await runner.RunAsync(flow, Options(new RecordingSink()))).Success);

            // 20 of 25 leave: withheld at the flow's 20%, and a person is shown 20 rows.
            await IntegrationDb.ExecuteAsync(cs, $"DELETE FROM [dbo].[{src}] WHERE [Id] > 5;");
            var shown = await runner.RunAsync(flow, Options(new RecordingSink()));
            Assert.Equal((MatchKeyWithheldReasons.Threshold, 20L), (shown.MatchKeys!.Withheld, shown.MatchKeys.CandidateRows));

            // One more leaves before the approval runs: 21 would be marked, more than the 20 approved, so it marks none and says why.
            await IntegrationDb.ExecuteAsync(cs, $"DELETE FROM [dbo].[{src}] WHERE [Id] = 5;");
            var more = new RecordingSink();
            var approval = await runner.RunAsync(flow, Options(more, threshold: 100, rows: 20));
            Assert.True(approval.Success, approval.Error);
            Assert.Equal(0, approval.RowsDeleted);
            Assert.Equal((MatchKeyWithheldReasons.Threshold, 21L, 20L, true), (approval.MatchKeys!.Withheld, approval.MatchKeys.CandidateRows, approval.MatchKeys.ThresholdRows, approval.MatchKeys.ThresholdFromRun));
            var warning = Assert.Single(more.Warnings("matchkeys"));
            Assert.Contains("above the 20 row(s) this run allowed", warning, StringComparison.Ordinal);
            Assert.Contains("the source has lost more since", warning, StringComparison.Ordinal);
            Assert.Contains(more.Events, e => e.Step == "matchkeys" && e.Message.Contains("at most 20 row(s), whatever their share", StringComparison.Ordinal));
            Assert.Equal(0, await TaggedAsync(cs, trg));
            var note = await NoteAsync(cs, trg);
            Assert.Equal((approval.RunId, 21L, 20L), (note!.RunId, note.CandidateRows, note.ThresholdRows));
            Assert.EndsWith("above the 20 row(s) its run allowed", note.Describe(), StringComparison.Ordinal);

            // Approving the 21 now shown marks exactly those and takes the note off.
            var marked = await runner.RunAsync(flow, Options(new RecordingSink(), threshold: 100, rows: 21));
            Assert.Equal((21, (string?)null), (marked.RowsDeleted, marked.MatchKeys!.Withheld));
            Assert.Equal(21, await TaggedAsync(cs, trg));
            Assert.Null(await NoteAsync(cs, trg));

            // What is left is now the whole: 4 rows. A read that loses 3 of them loses 3 of the 4 left (75%), not 3 of 25, so
            // the flow's 20% withholds it: the marks of the earlier removal never dilute the share.
            await IntegrationDb.ExecuteAsync(cs, $"DELETE FROM [dbo].[{src}];");
            await IntegrationDb.ExecuteAsync(cs, $"INSERT INTO [dbo].[{src}] VALUES (1, N'template');");
            var broken = await runner.RunAsync(flow, Options(new RecordingSink()));
            Assert.Equal((MatchKeyWithheldReasons.Threshold, 3L, 4L), (broken.MatchKeys!.Withheld, broken.MatchKeys.CandidateRows, broken.MatchKeys.TotalRows));
            Assert.Equal(21, await TaggedAsync(cs, trg));

            // A run given only a bound on rows still refuses a source read that landed no key.
            await IntegrationDb.ExecuteAsync(cs, $"DELETE FROM [dbo].[{src}];");
            var empty = await runner.RunAsync(flow, Options(new RecordingSink(), rows: 100));
            Assert.Equal(MatchKeyWithheldReasons.EmptySource, empty.MatchKeys!.Withheld);
            Assert.Equal(21, await TaggedAsync(cs, trg));
        }
        finally
        {
            await ResetAsync(cs, src, trg);
        }
    }

    [SkippableFact]
    public async Task A_run_given_its_own_threshold_still_withholds_a_source_read_that_landed_no_key()
    {
        var cs = IntegrationDb.Require();
        const string src = "_SfMKT_EmptySrc";
        const string trg = "_SfMKT_EmptyTrg";
        await ResetAsync(cs, src, trg);
        await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{src}] ([Id] int NOT NULL, [Name] nvarchar(50) NULL);");
        await IntegrationDb.ExecuteAsync(cs, $"INSERT INTO [dbo].[{src}] VALUES (1,'Ann'),(2,'Bob'),(3,'Cy');");

        try
        {
            var runner = RelationalIngestionHarness.BuildRunner();
            var flow = BuildFlow(src, trg);
            Assert.True((await runner.RunAsync(flow, Options(new RecordingSink()))).Success);

            await IntegrationDb.ExecuteAsync(cs, $"DELETE FROM [dbo].[{src}];");
            var sink = new RecordingSink();
            var run = await runner.RunAsync(flow, Options(sink, threshold: 100));

            Assert.True(run.Success, run.Error);
            Assert.Equal(0, run.RowsDeleted);
            Assert.Equal((MatchKeyWithheldReasons.EmptySource, 0L, 3L), (run.MatchKeys!.Withheld, run.MatchKeys.SourceKeys, run.MatchKeys.CandidateRows));
            Assert.Contains("landed no key", Assert.Single(sink.Warnings("matchkeys")), StringComparison.Ordinal);
            Assert.Equal(0, await TaggedAsync(cs, trg));
            var note = await NoteAsync(cs, trg);
            Assert.Equal((MatchKeyWithheldReasons.EmptySource, true), (note!.Reason, note.ThresholdFromRun));
        }
        finally
        {
            await ResetAsync(cs, src, trg);
        }
    }

    [SkippableTheory]
    [InlineData(MatchKeyAction.Tag)]
    [InlineData(MatchKeyAction.Delete)]
    public async Task A_documents_threshold_of_100_still_withholds_an_empty_source_read_unless_the_flow_allows_one(MatchKeyAction action)
    {
        var cs = IntegrationDb.Require();
        const string src = "_SfMKT_HundredSrc";
        const string trg = "_SfMKT_HundredTrg";
        await ResetAsync(cs, src, trg);
        await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{src}] ([Id] int NOT NULL, [Name] nvarchar(50) NULL);");
        await IntegrationDb.ExecuteAsync(cs, $"INSERT INTO [dbo].[{src}] VALUES (1,'Ann'),(2,'Bob'),(3,'Cy');");

        try
        {
            var runner = RelationalIngestionHarness.BuildRunner();
            var flow = BuildFlow(src, trg) with { MatchKeys = new MatchKeyPolicy { Action = action, ActionThresholdPercent = 100 } };
            Assert.True((await runner.RunAsync(flow, Options(new RecordingSink()))).Success);

            // Two of three leave: 67%, which 100 lets through.
            await IntegrationDb.ExecuteAsync(cs, $"DELETE FROM [dbo].[{src}] WHERE [Id] > 1;");
            var most = await runner.RunAsync(flow, Options(new RecordingSink()));
            Assert.Equal((2, (string?)null), (most.RowsDeleted, most.MatchKeys!.Withheld));

            // The last one leaves too, so the read lands no key: held, whatever the share allowed.
            await IntegrationDb.ExecuteAsync(cs, $"DELETE FROM [dbo].[{src}];");
            var sink = new RecordingSink();
            var held = await runner.RunAsync(flow, Options(sink));
            Assert.True(held.Success, held.Error);
            Assert.Equal((0, MatchKeyWithheldReasons.EmptySource), (held.RowsDeleted, held.MatchKeys!.Withheld));
            Assert.Contains("matchKeys.allowEmptySource: true", Assert.Single(sink.Warnings("matchkeys")), StringComparison.Ordinal);
            Assert.Equal(MatchKeyWithheldReasons.EmptySource, (await NoteAsync(cs, trg))!.Reason);

            // The flow says its source may be empty, so the same read marks it and takes the note off.
            var allowed = await runner.RunAsync(flow with { MatchKeys = flow.MatchKeys with { AllowEmptySource = true } }, Options(new RecordingSink()));
            Assert.Equal((1, (string?)null), (allowed.RowsDeleted, allowed.MatchKeys!.Withheld));
            Assert.Null(await NoteAsync(cs, trg));
        }
        finally
        {
            await ResetAsync(cs, src, trg);
        }
    }

    [SkippableTheory]
    [InlineData(20, null, true)]
    [InlineData(100, 5L, true)]
    [InlineData(100, null, false)]
    public async Task Rows_another_writer_adds_while_the_key_match_acts_are_held_to_the_same_bounds(int percent, long? rows, bool held)
    {
        var cs = IntegrationDb.Require();
        const string trg = "_SfMKT_RaceTrg";
        const string keys = "_SfMKT_RaceKeys";
        await ResetAsync(cs, keys, trg);
        await IntegrationDb.ExecuteAsync(cs, $"""
            CREATE TABLE [dbo].[{trg}] ([Id] int NOT NULL PRIMARY KEY);
            CREATE TABLE [dbo].[{keys}] ([Id] int NOT NULL);
            INSERT INTO [dbo].[{trg}] SELECT TOP (100) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) FROM sys.all_objects;
            INSERT INTO [dbo].[{keys}] SELECT [Id] FROM [dbo].[{trg}] WHERE [Id] <> 50;
            """);

        try
        {
            // One row of 100 has left the source. A writer holds an update lock on the first row, which the count reads past
            // and the DELETE waits for; meanwhile 100 rows of another source arrive.
            var script = MatchKeyGenerator.Generate(
                new RelationalObject { Database = "db", Schema = "dbo", Name = trg },
                new RelationalObject { Database = "db", Schema = "dbo", Name = keys },
                new MatchKeyScriptOptions { KeyColumns = ["Id"], Action = MatchKeyAction.Delete, ActionThresholdPercent = percent, ActionThresholdRows = rows });
            await using var writer = new SqlConnection(cs);
            await writer.OpenAsync();
            await using var hold = (SqlTransaction)await writer.BeginTransactionAsync();
            await using (var lockFirst = new SqlCommand($"SELECT [Id] FROM [dbo].[{trg}] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = 1;", writer, hold))
            {
                await lockFirst.ExecuteScalarAsync();
            }

            await using var matcher = new SqlConnection(cs);
            await matcher.OpenAsync();
            await using var act = new SqlCommand(script, matcher);
            var acting = act.ExecuteReaderAsync();
            var waiting = $"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = {matcher.ServerProcessId} AND blocking_session_id = {writer.ServerProcessId}";
            for (var i = 0; i < 200 && await IntegrationDb.ScalarAsync<int?>(cs, waiting) != 1; i++)
            {
                await Task.Delay(50);
            }

            await IntegrationDb.ExecuteAsync(cs,
                $"INSERT INTO [dbo].[{trg}] SELECT TOP (100) 1000 + CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) FROM sys.all_objects;");
            await hold.CommitAsync();

            await using var counters = await acting;
            Assert.True(await counters.ReadAsync());
            Assert.Equal(
                (200L, 101L, held ? 0L : 101L, held),
                (counters.GetInt64(0), counters.GetInt64(1), counters.GetInt64(2), counters.GetBoolean(4)));
            await counters.DisposeAsync();
            Assert.Equal(held ? 200 : 99, await IntegrationDb.RowCountAsync(cs, trg));
        }
        finally
        {
            await ResetAsync(cs, keys, trg);
        }
    }

    [SkippableFact]
    public async Task A_threshold_for_a_flow_that_runs_no_key_match_is_refused_before_any_data_work()
    {
        var cs = IntegrationDb.Require();
        const string src = "_SfMKT_NoneSrc";
        const string trg = "_SfMKT_NoneTrg";
        await ResetAsync(cs, src, trg);
        await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{src}] ([Id] int NOT NULL, [Name] nvarchar(50) NULL);");
        await IntegrationDb.ExecuteAsync(cs, $"INSERT INTO [dbo].[{src}] VALUES (1,'Ann');");

        try
        {
            var run = await RelationalIngestionHarness.BuildRunner().RunAsync(BuildFlow(src, trg, matchKeys: false), Options(new RecordingSink(), threshold: 50));

            Assert.False(run.Success);
            Assert.Contains("runs no key match", run.Error, StringComparison.Ordinal);
            Assert.False(await IntegrationDb.TableExistsAsync(cs, trg));
        }
        finally
        {
            await ResetAsync(cs, src, trg);
        }
    }

    private static Task<int?> TaggedAsync(string cs, string trg)
        => IntegrationDb.ScalarAsync<int?>(cs, $"SELECT COUNT(*) FROM [dbo].[{trg}] WHERE [DeletedDate_DW] IS NOT NULL");

    private static async Task<MatchKeyNote?> NoteAsync(string cs, string trg)
    {
        var json = await IntegrationDb.ScalarAsync<string>(cs,
            "SELECT CAST(ep.value AS nvarchar(4000)) FROM sys.extended_properties AS ep " +
            $"WHERE ep.class = 1 AND ep.minor_id = 0 AND ep.name = N'{MatchKeyNote.PropertyName}' AND ep.major_id = OBJECT_ID(N'[dbo].[{trg}]', N'U')");
        if (json is null)
        {
            return null;
        }

        Assert.True(MatchKeyNote.TryParse(json, out var note, out var problem), problem);
        return note;
    }

    private static async Task ResetAsync(string cs, string src, string trg)
    {
        await IntegrationDb.DropTableAsync(cs, src);
        await IntegrationDb.DropTableAsync(cs, trg);
        await IntegrationDb.ExecuteAsync(cs,
            "DECLARE @sql nvarchar(max) = N''; " +
            "SELECT @sql += 'DROP TABLE [raw].[' + t.name + '];' FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id " +
            $"WHERE s.name = 'raw' AND (t.name LIKE 'mkey[_]%[_]{FlowId}' OR t.name LIKE 'dbo[_][_]SfMKT[_]%'); " +
            "IF LEN(@sql) > 0 EXEC sys.sp_executesql @sql;");
    }
}
