using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;

namespace SqlFlow.ControlPlane.Security;

/// <summary>The scopes a principal carries: the space-delimited <c>scope</c> claim every issued credential shares (a session,
/// a device token, a personal access token after its cap meets its owner's role, a bootstrap token).</summary>
public static class ControlPlaneScopes
{
    /// <summary>The claim the scopes travel in.</summary>
    public const string ClaimType = "scope";

    /// <summary>The distinct scopes <paramref name="user"/> carries, in the order the claim names them; none for a
    /// principal without the claim (an external trigger's credential, an anonymous caller).</summary>
    public static IReadOnlyList<string> Of(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return (user.FindFirst(ClaimType)?.Value ?? string.Empty)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Whether <paramref name="user"/> carries <paramref name="scope"/>.</summary>
    public static bool Has(ClaimsPrincipal user, string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        return Of(user).Contains(scope, StringComparer.Ordinal);
    }
}

/// <summary>
/// An authorization requirement met by a principal that carries <see cref="Scope"/>, and, where
/// <see cref="AdmitsTriggerCredential"/> is set, also by an external trigger's credential (which carries no scope and is
/// held to the routes opened to it by <see cref="ExternalTriggerCredentialMiddleware"/>). Every policy of the control plane's
/// API is built from one, so a refusal names the scope it wanted (<see cref="ScopeDeniedResultHandler"/>).
/// </summary>
public sealed class ScopeRequirement : IAuthorizationRequirement
{
    public ScopeRequirement(string scope, bool admitsTriggerCredential = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        Scope = scope;
        AdmitsTriggerCredential = admitsTriggerCredential;
    }

    /// <summary>The scope the requirement asks for.</summary>
    public string Scope { get; }

    /// <summary>Whether an external trigger's credential meets the requirement without the scope.</summary>
    public bool AdmitsTriggerCredential { get; }
}

/// <summary>Meets a <see cref="ScopeRequirement"/> for a principal carrying its scope, or for an external trigger's
/// credential where the requirement admits one.</summary>
public sealed class ScopeRequirementHandler : AuthorizationHandler<ScopeRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ScopeRequirement requirement)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(requirement);
        if (ControlPlaneScopes.Has(context.User, requirement.Scope)
            || (requirement.AdmitsTriggerCredential && ExternalTriggerCredential.IsTriggerCredential(context.User)))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// Answers a signed-in caller refused for a missing scope with a problem that names the scope the route needs and the ones
/// the credential carries, so a person (or the CLI, which shows the detail) can tell a role that is too small from a
/// route that does not exist. Every other authorization outcome is the framework's own.
/// </summary>
public sealed class ScopeDeniedResultHandler : IAuthorizationMiddlewareResultHandler
{
    /// <summary>The problem title a refusal for a missing scope answers with.</summary>
    public const string DeniedTitle = "Scope required";

    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(
        RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(authorizeResult);
        if (authorizeResult.Forbidden
            && authorizeResult.AuthorizationFailure?.FailedRequirements.OfType<ScopeRequirement>().FirstOrDefault() is { } missing)
        {
            var carried = ControlPlaneScopes.Of(context.User);
            var carries = carried.Count == 0 ? "no scope" : $"the scope{(carried.Count == 1 ? string.Empty : "s")} {string.Join(", ", carried)}";
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: DeniedTitle,
                detail: $"This needs the '{missing.Scope}' scope, and the credential carries {carries}. An account's role grants "
                    + "its scopes; ask an administrator for a role that holds this one.")
                .ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        await _default.HandleAsync(next, context, policy, authorizeResult).ConfigureAwait(false);
    }
}
