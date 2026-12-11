using Microsoft.EntityFrameworkCore;
using SqlFlow.Core.Secrets;

namespace SqlFlow.Catalog;

/// <summary>One event to record in the access audit, before it is cut to the columns and redacted
/// (<see cref="AccessAuditStore.AppendAsync"/>).</summary>
/// <param name="Action">What happened (<see cref="AccessAuditActions"/>).</param>
/// <param name="Outcome">How it ended (<see cref="AccessAuditOutcomes"/>).</param>
/// <param name="Actor">Who did it; null when nobody can be named.</param>
/// <param name="Subject">What it acted on; null when nothing nameable.</param>
/// <param name="Method">How the actor proved who they are (<see cref="AccessAuditMethods"/>).</param>
/// <param name="ClientIp">The address the request came from; null for an event with no request.</param>
/// <param name="UserAgent">The request's user agent; null for an event with no request.</param>
/// <param name="Detail">A short description, never a secret: it is redacted before it is stored all the same.</param>
public sealed record AccessAuditEntry(
    string Action,
    string Outcome,
    string? Actor,
    string? Subject,
    string? Method,
    string? ClientIp = null,
    string? UserAgent = null,
    string? Detail = null);

/// <summary>What a reader of the access audit asks for. Every part is optional and they narrow together.</summary>
/// <param name="FromUtc">Events at or after this instant.</param>
/// <param name="ToUtc">Events before this instant.</param>
/// <param name="Actor">Events this actor did (exact, without regard to case).</param>
/// <param name="Subject">Events on this subject (exact, without regard to case).</param>
/// <param name="Action">Events of this action code.</param>
/// <param name="Outcome">Events with this outcome.</param>
/// <param name="Search">Events whose action, actor, subject, method, address, user agent or detail holds this text.</param>
public sealed record AccessAuditQuery(
    DateTime? FromUtc = null,
    DateTime? ToUtc = null,
    string? Actor = null,
    string? Subject = null,
    string? Action = null,
    string? Outcome = null,
    string? Search = null);

/// <summary>
/// The access audit in the catalog (<see cref="CatalogAccessAuditEvent"/>): appends one event, pages them newest first under
/// a filter, and removes the ones older than the retention. Stateless like the other catalog stores; the control plane's
/// writer decides that a failed write never fails the request it audits.
/// </summary>
public static class AccessAuditStore
{
    /// <summary>The widest action code.</summary>
    public const int MaxActionLength = 64;

    /// <summary>The widest outcome.</summary>
    public const int MaxOutcomeLength = 16;

    /// <summary>The widest actor: a username, which the user table bounds the same.</summary>
    public const int MaxActorLength = 256;

    /// <summary>The widest subject.</summary>
    public const int MaxSubjectLength = 256;

    /// <summary>The widest method.</summary>
    public const int MaxMethodLength = 32;

    /// <summary>The widest address: an IPv6 address with a zone fits with room to spare.</summary>
    public const int MaxClientIpLength = 64;

    /// <summary>The longest user agent kept; a longer one is cut.</summary>
    public const int MaxUserAgentLength = 512;

    /// <summary>The longest detail kept; a longer one is cut.</summary>
    public const int MaxDetailLength = 1000;

    /// <summary>The longest search text read; a longer one is cut before it reaches the query.</summary>
    public const int MaxSearchLength = 200;

    /// <summary>How many events one retention delete removes: small enough to hold no long lock on a table every sign-in
    /// writes to, and a year's backlog is still a few round-trips.</summary>
    public const int RetentionBatchSize = 5000;

    /// <summary>
    /// Records one event that happened at <paramref name="occurredUtc"/> and answers its id. Every text is trimmed, its
    /// control characters made spaces and cut to its column; the actor, the subject and the detail are redacted on the way
    /// in, so a credential quoted by mistake (a connection string's password, a GitHub token in an error) is never stored.
    /// The row is detached once saved, so the caller's context is left as it was.
    /// </summary>
    public static async Task<long> AppendAsync(
        CatalogDbContext catalog, AccessAuditEntry entry, DateTime occurredUtc, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Action);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Outcome);

        var row = new CatalogAccessAuditEvent
        {
            OccurredUtc = occurredUtc,
            Action = Cap(Clean(entry.Action), MaxActionLength)!,
            Outcome = Cap(Clean(entry.Outcome), MaxOutcomeLength)!,
            Actor = Cap(Redacted(Clean(entry.Actor)), MaxActorLength),
            Subject = Cap(Redacted(Clean(entry.Subject)), MaxSubjectLength),
            Method = Cap(Clean(entry.Method), MaxMethodLength),
            ClientIp = Cap(Clean(entry.ClientIp), MaxClientIpLength),
            UserAgent = Cap(Clean(entry.UserAgent), MaxUserAgentLength),
            Detail = Cap(Redacted(Clean(entry.Detail)), MaxDetailLength),
        };
        catalog.AccessAuditEvents.Add(row);
        try
        {
            await catalog.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            catalog.Entry(row).State = EntityState.Detached;
        }

        return row.Id;
    }

    /// <summary>
    /// One page of the events <paramref name="query"/> asks for, newest first, with how many match in all.
    /// <paramref name="page"/> counts from 1. Comparisons follow the catalog's collation, so a name matches without regard
    /// to case.
    /// </summary>
    public static async Task<(IReadOnlyList<CatalogAccessAuditEvent> Items, long Total)> ListAsync(
        CatalogDbContext catalog, AccessAuditQuery query, int page, int pageSize, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);

        var events = catalog.AccessAuditEvents.AsNoTracking();
        if (query.FromUtc is { } from)
        {
            events = events.Where(e => e.OccurredUtc >= from);
        }

        if (query.ToUtc is { } to)
        {
            events = events.Where(e => e.OccurredUtc < to);
        }

        if (Clean(query.Actor) is { } actor)
        {
            events = events.Where(e => e.Actor == actor);
        }

        if (Clean(query.Subject) is { } subject)
        {
            events = events.Where(e => e.Subject == subject);
        }

        if (Clean(query.Action) is { } action)
        {
            events = events.Where(e => e.Action == action);
        }

        if (Clean(query.Outcome) is { } outcome)
        {
            events = events.Where(e => e.Outcome == outcome);
        }

        if (Cap(Clean(query.Search), MaxSearchLength) is { } term)
        {
            events = events.Where(e =>
                e.Action.Contains(term)
                || (e.Actor != null && e.Actor.Contains(term))
                || (e.Subject != null && e.Subject.Contains(term))
                || (e.Method != null && e.Method.Contains(term))
                || (e.ClientIp != null && e.ClientIp.Contains(term))
                || (e.UserAgent != null && e.UserAgent.Contains(term))
                || (e.Detail != null && e.Detail.Contains(term)));
        }

        var total = await events.LongCountAsync(ct).ConfigureAwait(false);
        var offset = (long)(page - 1) * pageSize;
        if (offset >= total)
        {
            return ([], total);
        }

        var items = await events
            .OrderByDescending(e => e.OccurredUtc).ThenByDescending(e => e.Id)
            .Skip((int)offset)
            .Take(pageSize)
            .ToListAsync(ct).ConfigureAwait(false);
        return (items, total);
    }

    /// <summary>
    /// Removes every event that happened before <paramref name="olderThanUtc"/>, <see cref="RetentionBatchSize"/> at a
    /// time, each delete its own short statement on the time index, and answers how many went. Safe to interrupt and to
    /// repeat, and two control planes removing at once remove each event once.
    /// </summary>
    public static async Task<long> RemoveOlderThanAsync(CatalogDbContext catalog, DateTime olderThanUtc, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        long removed = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var deleted = await catalog.Database.ExecuteSqlAsync(
                $"""
                 DELETE TOP ({RetentionBatchSize}) FROM [catalog].[AccessAuditEvent]
                 WHERE [OccurredUtc] < {olderThanUtc}
                 """,
                ct).ConfigureAwait(false);
            removed += deleted;
            if (deleted < RetentionBatchSize)
            {
                return removed;
            }
        }
    }

    /// <summary>The text trimmed, with each control character (a line break among them) made a space; null when nothing
    /// is left.</summary>
    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Any(char.IsControl)
            ? string.Create(trimmed.Length, trimmed, static (span, text) =>
            {
                for (var i = 0; i < text.Length; i++)
                {
                    span[i] = char.IsControl(text[i]) ? ' ' : text[i];
                }
            })
            : trimmed;
    }

    private static string? Redacted(string? value) => value is null ? null : SecretHygiene.RedactedMessage(value);

    private static string? Cap(string? value, int max) => value is null || value.Length <= max ? value : value[..max];
}
