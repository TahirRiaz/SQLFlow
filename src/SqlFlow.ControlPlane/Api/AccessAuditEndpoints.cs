using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using SqlFlow.Catalog;

namespace SqlFlow.ControlPlane.Api;

/// <summary>
/// The access audit, read: every sign-in, token, device approval, user change and configured credential the control plane
/// recorded (<see cref="AccessAuditStore"/>), newest first, a page at a time. Mapped under the <c>admin</c> scope, since it
/// says who signed in from where and who changed whose access.
/// </summary>
public static class AccessAuditEndpoints
{
    public static RouteGroupBuilder MapAccessAuditEndpoints(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);

        group.MapGet("/access-audit", ListAsync).WithTags("Access audit").WithName("ListAccessAuditEvents");

        return group;
    }

    /// <summary>
    /// One page of events, newest first. <paramref name="from"/> and <paramref name="to"/> bound the time (from inclusive,
    /// to exclusive; an instant without an offset is UTC); <paramref name="actor"/>, <paramref name="subject"/>,
    /// <paramref name="action"/> and <paramref name="outcome"/> match exactly, without regard to case; <paramref name="q"/>
    /// finds the text in any of the action, actor, subject, method, address, user agent or detail. 400 when the window ends
    /// before it starts.
    /// </summary>
    private static async Task<Results<Ok<PagedResult<AccessAuditEventDto>>, ProblemHttpResult>> ListAsync(
        CatalogDbContext catalog, int? page, int? pageSize, DateTime? from, DateTime? to, string? actor, string? subject,
        string? action, string? outcome, string? q, CancellationToken ct)
    {
        var fromUtc = Utc(from);
        var toUtc = Utc(to);
        if (fromUtc is { } start && toUtc is { } end && end <= start)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid time window",
                detail: "The window's end (to) must come after its start (from).");
        }

        var (p, size) = PageRequest.Normalize(page, pageSize);
        var (items, total) = await AccessAuditStore.ListAsync(
            catalog, new AccessAuditQuery(fromUtc, toUtc, actor, subject, action, outcome, q), p, size, ct).ConfigureAwait(false);
        return TypedResults.Ok(new PagedResult<AccessAuditEventDto>(items.Select(ToDto).ToList(), p, size, total));
    }

    /// <summary>An instant as UTC: one with an offset is converted, one without is read as UTC already.</summary>
    private static DateTime? Utc(DateTime? value) => value switch
    {
        null => null,
        { Kind: DateTimeKind.Local } local => local.ToUniversalTime(),
        { Kind: DateTimeKind.Unspecified } unspecified => DateTime.SpecifyKind(unspecified, DateTimeKind.Utc),
        { } utc => utc,
    };

    private static AccessAuditEventDto ToDto(CatalogAccessAuditEvent e) => new(
        e.Id, e.OccurredUtc, e.Action, e.Outcome, e.Actor, e.Subject, e.Method, e.ClientIp, e.UserAgent, e.Detail);
}

/// <summary>One access audit event as the admin surface lists it.</summary>
public sealed record AccessAuditEventDto(
    long Id, DateTime OccurredUtc, string Action, string Outcome, string? Actor, string? Subject, string? Method, string? ClientIp,
    string? UserAgent, string? Detail);
