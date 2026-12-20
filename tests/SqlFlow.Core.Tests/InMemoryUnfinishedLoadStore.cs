using System.Collections.Concurrent;
using SqlFlow.Core.Abstractions;
using SqlFlow.Core.Ingestion;

namespace SqlFlow.Tests;

/// <summary>The records of loads under way, held in memory for a runner that has no database.</summary>
internal sealed class InMemoryUnfinishedLoadStore : IUnfinishedLoadStore
{
    private readonly ConcurrentDictionary<string, UnfinishedLoad> _loads = new(StringComparer.Ordinal);

    public Task<UnfinishedLoad?> ReadAsync(string connectionString, RelationalObject workTable, CancellationToken ct = default)
        => Task.FromResult(_loads.GetValueOrDefault(workTable.Name));

    public Task WriteAsync(string connectionString, RelationalObject workTable, UnfinishedLoad load, CancellationToken ct = default)
    {
        _loads[workTable.Name] = load;
        return Task.CompletedTask;
    }

    public Task ClearAsync(string connectionString, RelationalObject workTable, CancellationToken ct = default)
    {
        _loads.TryRemove(workTable.Name, out _);
        return Task.CompletedTask;
    }
}
