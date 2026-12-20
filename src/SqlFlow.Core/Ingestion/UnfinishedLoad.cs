using System.Text.Json;

namespace SqlFlow.Core.Ingestion;

/// <summary>
/// What a load that commits in pieces keeps beside its target while it is under way, so that a run after one that stopped part
/// way reads again everything that one read.
/// <para>
/// An incremental flow reads past the highest value its target holds. A load that commits batch by batch and stops half way
/// leaves the target holding some of what it read, and the highest of those values says nothing about the lower ones that never
/// arrived: the next run would read past them and report success. So the load writes this record before its first commit (where
/// its own read began) and removes it after its last. A run that finds one reads from there too. The record is written ahead,
/// so a node that dies leaves it as surely as a load that fails.
/// </para>
/// </summary>
public sealed record UnfinishedLoad
{
    /// <summary>The work-table prefix the record is kept under (<see cref="StagingConventions.WorkTable"/>).</summary>
    public const string TablePrefix = "resume";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The run that began the load.</summary>
    public required Guid RunId { get; init; }

    /// <summary>When it began, UTC.</summary>
    public required DateTime AtUtc { get; init; }

    /// <summary>The watermark columns the read was bounded by. A flow that declares others since cannot tell what the bound
    /// would mean on them, so it reads everything.</summary>
    public required IReadOnlyList<string> Columns { get; init; }

    /// <summary>The bound of that read, in the terms of the runner that wrote it; empty when it read everything.</summary>
    public IReadOnlyDictionary<string, string> Bound { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Whether the bound is one on <paramref name="columns"/>, the watermark columns a flow declares now.</summary>
    public bool IsOn(IEnumerable<string> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        return Columns.SequenceEqual(columns, StringComparer.OrdinalIgnoreCase);
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>Reads a record. One that is not what this engine writes (edited by hand, or cut short) still says that a load
    /// did not finish, so it reads as one that read everything: too much is read again rather than too little.</summary>
    public static UnfinishedLoad Parse(string? json)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(json) && JsonSerializer.Deserialize<UnfinishedLoad>(json, JsonOptions) is { Columns: not null, Bound: not null } read)
            {
                return read;
            }
        }
        catch (JsonException)
        {
            // Answered below, with the reading that loses nothing.
        }

        return new UnfinishedLoad { RunId = Guid.Empty, AtUtc = DateTime.MinValue, Columns = [] };
    }

    /// <summary>The run and the time, for the run log.</summary>
    public string Describe()
        => RunId == Guid.Empty
            ? "an earlier run's load did not finish"
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"the load of run {RunId} ({AtUtc:yyyy-MM-dd HH:mm} UTC) did not finish");
}
