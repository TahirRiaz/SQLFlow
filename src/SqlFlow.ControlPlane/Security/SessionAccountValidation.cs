using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using SqlFlow.Catalog;

namespace SqlFlow.ControlPlane.Security;

/// <summary>
/// Holds a session token to the account behind it on every request, as <see cref="PersonalAccessTokenHandler"/> holds a
/// personal access token. A token that carries a user id (a sign-in session, a device grant, an assistant run's
/// delegation) is refused once its account is removed, deactivated or left with a role that does not exist, and its
/// scopes narrow to those the account's role grants now, so a demotion or a deactivation applies at the account's next
/// request rather than at its session's next renewal, up to <c>AccessTokenMinutes</c> later. The token's role becomes the
/// account's current one. A token with no user (the bootstrap token, a worker's or an external trigger's credential) is
/// taken as it was issued.
/// </summary>
public static class SessionAccountValidation
{
    /// <summary>Why a session whose account no longer acts is refused; the same words whatever the reason, as for a
    /// personal access token.</summary>
    public const string Refusal = "The account behind this session is no longer active.";

    private const string UserIdClaim = "uid";
    private const string RoleClaim = "role";

    /// <summary>The <c>OnTokenValidated</c> event of the session token's JWT bearer scheme.</summary>
    public static async Task ApplyAsync(TokenValidatedContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Principal is not { } principal
            || !Guid.TryParse(principal.FindFirst(UserIdClaim)?.Value, out var userId))
        {
            return;
        }

        var accounts = context.HttpContext.RequestServices.GetRequiredService<ISessionAccountCheck>();
        if (await accounts.ActingAsAsync(principal, userId, context.HttpContext.RequestAborted).ConfigureAwait(false)
            is not { } acting)
        {
            context.Fail(Refusal);
            return;
        }

        context.Principal = acting;
    }

    /// <summary>
    /// <paramref name="principal"/> as <paramref name="account"/> lets it act now: every claim kept but its role, which
    /// becomes the account's, and its scopes, which keep only those the account's role grants. Null when the principal
    /// has no claims identity to rebuild.
    /// </summary>
    public static ClaimsPrincipal? Narrowed(ClaimsPrincipal principal, ActiveAccount account)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(account);
        if (principal.Identity is not ClaimsIdentity identity)
        {
            return null;
        }

        var scopes = ControlPlaneScopes.Of(principal)
            .Where(scope => account.RoleScopes.Contains(scope, StringComparer.Ordinal))
            .ToArray();
        var claims = identity.Claims
            .Where(claim => claim.Type is not (ControlPlaneScopes.ClaimType or RoleClaim))
            .Select(claim => new Claim(claim.Type, claim.Value, claim.ValueType, claim.Issuer, claim.OriginalIssuer))
            .ToList();
        claims.Add(new Claim(RoleClaim, account.Role));
        if (scopes.Length > 0)
        {
            claims.Add(new Claim(ControlPlaneScopes.ClaimType, string.Join(' ', scopes)));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(
            claims, identity.AuthenticationType, identity.NameClaimType, identity.RoleClaimType));
    }
}

/// <summary>
/// What a user-backed session acts as now (<see cref="SessionAccountValidation"/>): the session narrowed to its account as
/// the account stands, or null when the account no longer acts. The control plane reads the catalog
/// (<see cref="CatalogSessionAccountCheck"/>); a host with no catalog to read registers another in its place.
/// </summary>
public interface ISessionAccountCheck
{
    /// <summary><paramref name="session"/>, which names the account <paramref name="userId"/>, as that account lets it act
    /// now, or null when the account is removed, deactivated or left with a role that does not exist.</summary>
    Task<ClaimsPrincipal?> ActingAsAsync(ClaimsPrincipal session, Guid userId, CancellationToken ct);
}

/// <summary>The control plane's <see cref="ISessionAccountCheck"/>: the account as the catalog holds it
/// (<see cref="UserStore.FindActiveAccountAsync"/>), the session narrowed to it (<see cref="SessionAccountValidation.Narrowed"/>).</summary>
public sealed class CatalogSessionAccountCheck(CatalogDbContext catalog) : ISessionAccountCheck
{
    /// <inheritdoc />
    public async Task<ClaimsPrincipal?> ActingAsAsync(ClaimsPrincipal session, Guid userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        var account = await UserStore.FindActiveAccountAsync(catalog, userId, ct).ConfigureAwait(false);
        return account is null ? null : SessionAccountValidation.Narrowed(session, account);
    }
}
