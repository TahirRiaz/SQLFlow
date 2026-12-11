using SqlFlow.Core.Ingestion;
using SqlFlow.Core.Runs;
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

    private static IngestionRunOptions Options(RecordingSink sink, int? threshold = null) => new()
    {
        Events = sink,
        Parameters = threshold is null ? RunParameters.None : new RunParameters { MatchKeysThresholdPercent = threshold },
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

            // 21 more leave, 3 stay: 21 of 25 (84%) is above 20%, so the key match withholds its action. The run still
            // succeeds, says so as a warning, keeps what it withheld in its result, and leaves the note on the table.
            await IntegrationDb.ExecuteAsync(cs, $"DELETE FROM [dbo].[{src}] WHERE [Id] > 3;");
            var held = new RecordingSink();
            var withheld = await runner.RunAsync(flow, Options(held));
            Assert.True(withheld.Success, withheld.Error);
            Assert.Equal(0, withheld.RowsDeleted);
            var outcome = Assert.IsType<MatchKeyOutcome>(withheld.MatchKeys);
            Assert.Equal(MatchKeyWithheldReasons.Threshold, outcome.Withheld);
            Assert.Equal((21L, 25L, 0L, 20, false), (outcome.CandidateRows, outcome.TotalRows, outcome.AffectedRows, outcome.ThresholdPercent, outcome.ThresholdFromRun));
            var warning = Assert.Single(held.Warnings("matchkeys"));
            Assert.Contains("21 of 25 target row(s) (84%)", warning, StringComparison.Ordinal);
            Assert.Contains("matchKeysThresholdPercent", warning, StringComparison.Ordinal);
            Assert.Equal(1, await TaggedAsync(cs, trg));

            var note = await NoteAsync(cs, trg);
            Assert.NotNull(note);
            Assert.Equal(("templates-ing", withheld.RunId, 21L, 25L, 20), (note!.Flow, note.RunId, note.CandidateRows, note.TotalRows, note.ThresholdPercent));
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
