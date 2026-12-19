using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using SqlFlow.Dispatch.Protocol;

namespace SqlFlow.ControlPlane.Security;

/// <summary>
/// The credential the control plane itself issues to a worker it starts (<see cref="TokenIssuer.IssueNodeCredential"/>),
/// and the fences around it. It carries the node scope alone, which no policy but the node protocol's accepts; it is also
/// marked with <see cref="ClaimType"/>, so it is refused everywhere but the node protocol with an answer that says why
/// (<see cref="NodeCredentialMiddleware"/>), and it is bound to the node it was issued for (<see cref="NodeClaimType"/>):
/// the node header and every node name in a node protocol request must be that node's (<see cref="BindingFilter"/>). A
/// credential that lives in one worker's environment can poll for that worker's work and report it, and nothing else.
/// </summary>
public static class NodeCredential
{
    /// <summary>The claim that marks a token's use; shared with the assistant's delegated tokens.</summary>
    public const string ClaimType = AssistantDelegation.ClaimType;

    /// <summary>The <see cref="ClaimType"/> value a worker's issued credential carries.</summary>
    public const string ClaimValue = "node";

    /// <summary>The claim naming the one node a worker's credential is for.</summary>
    public const string NodeClaimType = "node_name";

    /// <summary>The subject of a worker's credential, before the node's name.</summary>
    public const string SubjectPrefix = "managed-worker:";

    /// <summary>The problem title a refused call answers with.</summary>
    public const string DeniedTitle = "Not available to a worker's credential";

    /// <summary>Whether <paramref name="user"/> authenticated with a credential issued to a worker.</summary>
    public static bool IsNodeCredential(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return user.HasClaim(ClaimType, ClaimValue);
    }

    /// <summary>
    /// Whether <paramref name="user"/> carries the node scope and no other: the fleet's node token (the personal access
    /// token <c>Bootstrap:NodeTokenReference</c> names, owned by the initial admin but capped to <c>node</c>), a node-only
    /// token an admin minted, or a bootstrap token that asked for <c>node</c> alone. Such a token is fleet traffic and
    /// reaches the node protocol only (<see cref="NodeCredentialMiddleware"/>). Unlike a worker's issued credential it is
    /// bound to no node, since one fleet token serves every node; a token mixing <c>node</c> with other scopes is a
    /// person's or a tool's and is not fenced.
    /// </summary>
    public static bool CarriesNodeScopeAlone(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var scopes = ControlPlaneScopes.Of(user);
        return scopes.Count == 1 && string.Equals(scopes[0], NodeProtocol.Scope, StringComparison.Ordinal);
    }

    /// <summary>The node a worker's credential is bound to, or null for any other principal. A worker's credential with no
    /// node claim is bound to no node at all, so it matches none.</summary>
    public static string? BoundNode(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return IsNodeCredential(user) ? user.FindFirst(NodeClaimType)?.Value ?? string.Empty : null;
    }

    /// <summary>On the node protocol's routes: refuses a worker's credential when a request names any other node than the
    /// one it was issued for. Every other principal passes straight through.</summary>
    public static async ValueTask<object?> BindingFilter(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        if (BoundNode(context.HttpContext.User) is { } bound)
        {
            foreach (var argument in context.Arguments)
            {
                var named = argument switch
                {
                    NodePollRequest request => request.Node,
                    RunContextRequest request => request.Node,
                    RunTraceBatch batch => batch.Node,
                    FanOutRequest request => request.Node,
                    FanOutFence fence => fence.Node,
                    RunOutcomeRequest request => request.Node,
                    TaskOutcomeRequest request => request.Node,
                    _ => null,
                };
                if (named is not null && !string.Equals(named, bound, StringComparison.Ordinal))
                {
                    return Denied("A worker's credential speaks for the node it was issued for only.");
                }
            }
        }

        return await next(context).ConfigureAwait(false);
    }

    internal static IResult Denied(string detail)
        => Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: DeniedTitle, detail: detail);
}

/// <summary>Refuses a worker's issued credential, and any token carrying the node scope alone, on every route outside the
/// node protocol (<c>/api/v1/node</c>), and a worker's issued credential on the node protocol when its node header names any
/// other node than the one it was issued for. Runs before authorization, once authentication has resolved the principal,
/// so the refusal says why rather than naming a missing scope; every other request passes straight through.</summary>
public sealed class NodeCredentialMiddleware
{
    /// <summary>The problem title a refused call answers with.</summary>
    public const string DeniedTitle = NodeCredential.DeniedTitle;

    private static readonly PathString NodeRoutes = new(NodeProtocol.RoutePrefix);

    private readonly RequestDelegate _next;

    public NodeCredentialMiddleware(RequestDelegate next)
        => _next = next ?? throw new ArgumentNullException(nameof(next));

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        string? refusal = null;
        var onNodeRoutes = context.Request.Path.StartsWithSegments(NodeRoutes);
        if (NodeCredential.BoundNode(context.User) is { } bound)
        {
            if (!onNodeRoutes)
            {
                refusal = "A credential the control plane issued to a worker it started speaks the node protocol only.";
            }
            else if (!string.Equals(context.Request.Headers[NodeProtocol.NodeHeader].ToString(), bound, StringComparison.Ordinal))
            {
                refusal = "A worker's credential speaks for the node it was issued for only.";
            }
        }
        else if (!onNodeRoutes && NodeCredential.CarriesNodeScopeAlone(context.User))
        {
            refusal = $"A token carrying the node scope alone, such as the fleet's node token, speaks the node protocol ({NodeProtocol.RoutePrefix}) only. "
                + "Sign in, or use a personal access token with the read, operate or author scope, for anything else.";
        }

        if (refusal is not null)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await NodeCredential.Denied(refusal).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        await _next(context).ConfigureAwait(false);
    }
}
