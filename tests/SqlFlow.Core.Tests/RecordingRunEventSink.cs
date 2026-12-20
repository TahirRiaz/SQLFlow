using SqlFlow.Core.Runs;

namespace SqlFlow.Tests;

/// <summary>Every event a run raises, with its level, as the run log keeps it.</summary>
internal sealed class RecordingRunEventSink : IRunEventSink
{
    public List<(RunLogLevel Level, string Step, string Message)> Events { get; } = [];

    public RunLogLevel Level => RunLogLevel.Trace;

    public void Log(RunLogLevel level, string stepName, string message) => Events.Add((level, stepName, message));

    /// <summary>The warnings one step raised, in order.</summary>
    public IReadOnlyList<string> Warnings(string step)
        => Events.Where(e => e.Level == RunLogLevel.Warning && e.Step == step).Select(e => e.Message).ToList();
}
