using SqlFlow.Core.Abstractions;
using SqlFlow.Core.Model;

namespace SqlFlow.Tests;

/// <summary>Every event a file flow's run raises, as a host receives them.</summary>
internal sealed class RecordingFlowEventSink : IFlowEventSink
{
    public List<FlowEvent> Events { get; } = [];

    public void Publish(FlowEvent flowEvent) => Events.Add(flowEvent);

    /// <summary>The warnings one stage raised, in order.</summary>
    public IReadOnlyList<string> Warnings(string stage)
        => Events.Where(e => e.Level == FlowEventLevel.Warning && e.Stage == stage).Select(e => e.Message).ToList();
}
