using Microsoft.EntityFrameworkCore;
using SqlFlow.Catalog;
using Xunit;

namespace SqlFlow.ControlPlane.Tests;

/// <summary>
/// The access audit's store (<see cref="AccessAuditStore"/>) against the real catalog database, which every migration has
/// been applied to: an event is cleaned, cut to its columns and redacted on the way in; a page is newest first under any of
/// the filters; and the retention removes only what is older than its cut-off. Each test's events carry a marker of its own
/// in the actor or the subject, and are removed by it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AccessAuditStoreTests
{
    [SkippableFact]
    public async Task Append_CleansCutsAndRedacts_AndLeavesTheContextAsItWas()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var marker = Marker();
        await using var db = CatalogDatabase.Create(cs);

        try
        {
            var when = DateTime.UtcNow;
            var id = await AccessAuditStore.AppendAsync(db, new AccessAuditEntry(
                AccessAuditActions.SignInFailed, AccessAuditOutcomes.Failed, $"  {marker}\r\nsecond line ", marker,
                AccessAuditMethods.Password, "203.0.113.7", new string('u', 600),
                $"Server=db;Password=hunter2;Database=x {new string('d', 1200)}"), when);

            Assert.Empty(db.ChangeTracker.Entries());
            var row = await db.AccessAuditEvents.AsNoTracking().SingleAsync(e => e.Id == id);
            Assert.Equal(AccessAuditActions.SignInFailed, row.Action);
            Assert.Equal(AccessAuditOutcomes.Failed, row.Outcome);
            Assert.Equal($"{marker}  second line", row.Actor);
            Assert.Equal("203.0.113.7", row.ClientIp);
            Assert.Equal(AccessAuditStore.MaxUserAgentLength, row.UserAgent!.Length);
            Assert.Equal(AccessAuditStore.MaxDetailLength, row.Detail!.Length);
            Assert.DoesNotContain("hunter2", row.Detail, StringComparison.Ordinal);
            Assert.Contains("[redacted]", row.Detail, StringComparison.Ordinal);
            Assert.Equal(when, row.OccurredUtc, TimeSpan.FromMilliseconds(1));

            // Blank texts are stored as nothing, not as whitespace.
            var blank = await AccessAuditStore.AppendAsync(db, new AccessAuditEntry(
                AccessAuditActions.TokenRevoked, AccessAuditOutcomes.Succeeded, "  ", marker, " ", Detail: "\t"), when);
            var stored = await db.AccessAuditEvents.AsNoTracking().SingleAsync(e => e.Id == blank);
            Assert.Null(stored.Actor);
            Assert.Null(stored.Method);
            Assert.Null(stored.Detail);
            Assert.Null(stored.ClientIp);
            Assert.Null(stored.UserAgent);

            await Assert.ThrowsAsync<ArgumentException>(() => AccessAuditStore.AppendAsync(
                db, new AccessAuditEntry(" ", AccessAuditOutcomes.Failed, marker, marker, null), when));
        }
        finally
        {
            await RemoveAsync(db, marker);
        }
    }

    [SkippableFact]
    public async Task List_PagesNewestFirst_UnderEveryFilter()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var marker = Marker();
        var alice = marker + "-alice";
        var bob = marker + "-bob";
        await using var db = CatalogDatabase.Create(cs);
        var start = new DateTime(2001, 3, 1, 9, 0, 0, DateTimeKind.Utc);

        try
        {
            await Append(db, start, AccessAuditActions.SignInSucceeded, AccessAuditOutcomes.Succeeded, alice, alice, "role viewer");
            await Append(db, start.AddMinutes(1), AccessAuditActions.SignInFailed, AccessAuditOutcomes.Failed, bob, bob, "wrong password");
            await Append(db, start.AddMinutes(2), AccessAuditActions.UserRoleChanged, AccessAuditOutcomes.Succeeded, alice, bob, "from viewer to admin");
            await Append(db, start.AddMinutes(3), AccessAuditActions.TokenCreated, AccessAuditOutcomes.Succeeded, bob, "token-1", "'laptop' (sqlf_abcdefg)");

            var window = new AccessAuditQuery(FromUtc: start, ToUtc: start.AddHours(1));
            var (all, total) = await AccessAuditStore.ListAsync(db, window, 1, 50);
            Assert.Equal(4, total);
            Assert.Equal(
                [AccessAuditActions.TokenCreated, AccessAuditActions.UserRoleChanged, AccessAuditActions.SignInFailed, AccessAuditActions.SignInSucceeded],
                all.Select(e => e.Action));

            // Pages of two, newest first; a page past the end is empty, with the total still counted.
            var (second, secondTotal) = await AccessAuditStore.ListAsync(db, window, 2, 2);
            Assert.Equal(4, secondTotal);
            Assert.Equal([AccessAuditActions.SignInFailed, AccessAuditActions.SignInSucceeded], second.Select(e => e.Action));
            var (past, pastTotal) = await AccessAuditStore.ListAsync(db, window, 3, 2);
            Assert.Empty(past);
            Assert.Equal(4, pastTotal);

            // The window's end is exclusive, its start inclusive.
            Assert.Equal(2, (await AccessAuditStore.ListAsync(db, window with { ToUtc = start.AddMinutes(2) }, 1, 50)).Total);
            Assert.Equal(1, (await AccessAuditStore.ListAsync(db, window with { FromUtc = start.AddMinutes(3) }, 1, 50)).Total);

            // Actor and subject match exactly, without regard to case; action and outcome exactly.
            Assert.Equal(2, (await AccessAuditStore.ListAsync(db, window with { Actor = alice.ToUpperInvariant() }, 1, 50)).Total);
            Assert.Equal(2, (await AccessAuditStore.ListAsync(db, window with { Subject = bob }, 1, 50)).Total);
            Assert.Equal(1, (await AccessAuditStore.ListAsync(db, window with { Action = AccessAuditActions.SignInFailed }, 1, 50)).Total);
            Assert.Equal(3, (await AccessAuditStore.ListAsync(db, window with { Outcome = AccessAuditOutcomes.Succeeded }, 1, 50)).Total);

            // The search finds a value any column shows, anywhere in it.
            Assert.Equal(1, (await AccessAuditStore.ListAsync(db, window with { Search = "to admin" }, 1, 50)).Total);
            Assert.Equal(1, (await AccessAuditStore.ListAsync(db, window with { Search = "sqlf_abc" }, 1, 50)).Total);
            Assert.Equal(1, (await AccessAuditStore.ListAsync(db, window with { Search = "token.created" }, 1, 50)).Total);
            Assert.Equal(4, (await AccessAuditStore.ListAsync(db, window with { Search = marker }, 1, 50)).Total);
            Assert.Equal(2, (await AccessAuditStore.ListAsync(db, window with { Search = "203.0.113" }, 1, 50)).Total);
            // A wildcard is a character like any other.
            Assert.Equal(0, (await AccessAuditStore.ListAsync(db, window with { Search = "%" }, 1, 50)).Total);
        }
        finally
        {
            await RemoveAsync(db, marker);
        }
    }

    [SkippableFact]
    public async Task RemoveOlderThan_TakesOnlyWhatIsPastTheCutOff()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var marker = Marker();
        await using var db = CatalogDatabase.Create(cs);
        var cutOff = new DateTime(1990, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        try
        {
            await Append(db, cutOff.AddDays(-2), AccessAuditActions.SignInSucceeded, AccessAuditOutcomes.Succeeded, marker, marker, "old");
            await Append(db, cutOff.AddTicks(-1), AccessAuditActions.SignInSucceeded, AccessAuditOutcomes.Succeeded, marker, marker, "just old");
            await Append(db, cutOff, AccessAuditActions.SignInSucceeded, AccessAuditOutcomes.Succeeded, marker, marker, "kept");

            Assert.True(await AccessAuditStore.RemoveOlderThanAsync(db, cutOff) >= 2);
            var left = await db.AccessAuditEvents.AsNoTracking().Where(e => e.Actor == marker).Select(e => e.Detail).ToListAsync();
            Assert.Equal("kept", Assert.Single(left));

            // Removing again removes nothing of this test's.
            await AccessAuditStore.RemoveOlderThanAsync(db, cutOff);
            Assert.Equal(1, await db.AccessAuditEvents.AsNoTracking().CountAsync(e => e.Actor == marker));
        }
        finally
        {
            await RemoveAsync(db, marker);
        }
    }

    private static string Marker() => "audit-store-" + Guid.NewGuid().ToString("N")[..12];

    private static Task<long> Append(CatalogDbContext db, DateTime when, string action, string outcome, string actor, string subject, string detail)
        => AccessAuditStore.AppendAsync(db, new AccessAuditEntry(
            action, outcome, actor, subject, AccessAuditMethods.Session, action.StartsWith("signin", StringComparison.Ordinal) ? "203.0.113.9" : null,
            "test-agent", detail), when);

    private static Task<int> RemoveAsync(CatalogDbContext db, string marker)
        => db.AccessAuditEvents
            .Where(e => (e.Actor != null && e.Actor.StartsWith(marker)) || (e.Subject != null && e.Subject.StartsWith(marker)))
            .ExecuteDeleteAsync();
}
