using System.Security.Claims;
using SqlFlow.Catalog;
using SqlFlow.ControlPlane.Security;
using Xunit;

namespace SqlFlow.ControlPlane.Tests;

/// <summary>
/// A session acts with its account as the account stands now: the scopes it was issued keep only those the account's
/// role grants, its role is the account's, and every other claim stays as issued. No database is touched; the API tests
/// in <see cref="IdentityApiTests"/> hold a live session to a demotion and a deactivation.
/// </summary>
public sealed class SessionAccountValidationTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    [Fact]
    public void A_demoted_account_keeps_only_the_scopes_its_new_role_grants()
    {
        var issued = Principal("admin", "read operate author admin node");

        var narrowed = SessionAccountValidation.Narrowed(issued, new ActiveAccount(UserId, "ana", "viewer", ["read"]));

        Assert.NotNull(narrowed);
        Assert.Equal(["read"], ControlPlaneScopes.Of(narrowed));
        Assert.Equal("viewer", narrowed.FindFirst("role")?.Value);
        Assert.Single(narrowed.FindAll("role"));
    }

    [Fact]
    public void A_promoted_account_gains_nothing_its_token_was_not_issued()
    {
        var issued = Principal("viewer", "read");

        var narrowed = SessionAccountValidation.Narrowed(
            issued, new ActiveAccount(UserId, "ana", "admin", ["read", "operate", "author", "admin", "node"]));

        Assert.NotNull(narrowed);
        Assert.Equal(["read"], ControlPlaneScopes.Of(narrowed));
        Assert.Equal("admin", narrowed.FindFirst("role")?.Value);
    }

    [Fact]
    public void A_role_that_grants_none_of_the_tokens_scopes_leaves_no_scope_claim()
    {
        var issued = Principal("operator", "operate author");

        var narrowed = SessionAccountValidation.Narrowed(issued, new ActiveAccount(UserId, "ana", "viewer", ["read"]));

        Assert.NotNull(narrowed);
        Assert.Null(narrowed.FindFirst(ControlPlaneScopes.ClaimType));
        Assert.Empty(ControlPlaneScopes.Of(narrowed));
    }

    [Fact]
    public void Every_other_claim_and_the_authentication_type_stay_as_issued()
    {
        var issued = Principal("admin", "read admin", ("auth_time", "1765000000"), ("token_use", "assistant"));

        var narrowed = SessionAccountValidation.Narrowed(issued, new ActiveAccount(UserId, "ana", "admin", ["read", "admin"]));

        Assert.NotNull(narrowed);
        Assert.Equal("ana", narrowed.FindFirst("sub")?.Value);
        Assert.Equal(UserId.ToString("D"), narrowed.FindFirst("uid")?.Value);
        Assert.Equal("1765000000", narrowed.FindFirst("auth_time")?.Value);
        Assert.Equal("assistant", narrowed.FindFirst("token_use")?.Value);
        Assert.Equal("AuthenticationTypes.Federation", narrowed.Identity?.AuthenticationType);
        Assert.True(narrowed.Identity?.IsAuthenticated);
    }

    [Fact]
    public void A_principal_without_a_claims_identity_is_not_rebuilt()
    {
        var anonymous = new ClaimsPrincipal();

        Assert.Null(SessionAccountValidation.Narrowed(anonymous, new ActiveAccount(UserId, "ana", "viewer", ["read"])));
    }

    private static ClaimsPrincipal Principal(string role, string scopes, params (string Type, string Value)[] extra)
    {
        var claims = new List<Claim>
        {
            new("sub", "ana"),
            new("uid", UserId.ToString("D")),
            new("role", role),
            new(ControlPlaneScopes.ClaimType, scopes),
        };
        claims.AddRange(extra.Select(c => new Claim(c.Type, c.Value)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "AuthenticationTypes.Federation"));
    }
}
