using SqlFlow.Core.Ingestion;

namespace SqlFlow.Core.Abstractions;

/// <summary>Keeps the record of a load under way (<see cref="UnfinishedLoad"/>) in the database it loads into, one per flow:
/// the target database is the state, so no other store can disagree with it.</summary>
public interface IUnfinishedLoadStore
{
    /// <summary>The record an earlier load left in <paramref name="workTable"/>, or null when none did.</summary>
    Task<UnfinishedLoad?> ReadAsync(string connectionString, RelationalObject workTable, CancellationToken ct = default);

    /// <summary>Keeps <paramref name="load"/>, replacing the record that is there.</summary>
    Task WriteAsync(string connectionString, RelationalObject workTable, UnfinishedLoad load, CancellationToken ct = default);

    /// <summary>Removes the record, when there is one.</summary>
    Task ClearAsync(string connectionString, RelationalObject workTable, CancellationToken ct = default);
}
