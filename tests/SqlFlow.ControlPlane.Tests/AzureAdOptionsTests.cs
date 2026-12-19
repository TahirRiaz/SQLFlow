using System.Text.Json;
using Microsoft.Extensions.Configuration;
using SqlFlow.ControlPlane.Configuration;
using SqlFlow.ControlPlane.Security;
using Xunit;

namespace SqlFlow.ControlPlane.Tests;

/// <summary>
/// Entra single sign-on turns on automatically once at least one allowed tenant id and a client id are configured:
/// supplying the credentials is the whole switch, with no separate flag to remember, and an explicit
/// <c>Enabled</c> either requires SSO (fail fast when a credential is missing) or forces it off as a kill switch.
/// Local username/password sign-in is unaffected either way; these cases pin the additive Microsoft option's gate.
/// </summary>
public sealed class AzureAdOptionsTests
{
    private const string TenantA = "00000000-0000-0000-0000-000000000001";
    private const string TenantB = "00000000-0000-0000-0000-000000000003";
    private const string Client = "00000000-0000-0000-0000-000000000002";

    [Fact]
    public void CredentialsPresent_AutoEnables()
    {
        var options = new AzureAdOptions { AllowedTenantIds = [TenantA], ClientId = Client };
        Assert.True(options.HasCredentials);
        Assert.True(options.IsEnabled);
        options.Validate();
    }

    [Fact]
    public void MultipleAllowedTenants_AutoEnables()
    {
        var options = new AzureAdOptions { AllowedTenantIds = [TenantA, TenantB], ClientId = Client };
        Assert.True(options.HasCredentials);
        Assert.True(options.IsEnabled);
        options.Validate();
    }

    [Fact]
    public void NoCredentials_StaysOff_AndDoesNotThrow()
    {
        var options = new AzureAdOptions();
        Assert.False(options.HasCredentials);
        Assert.False(options.IsEnabled);
        options.Validate();
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "   ")]
    public void OnlyOneCredential_StaysOff(bool includeTenant, string? clientId)
    {
        var options = new AzureAdOptions
        {
            AllowedTenantIds = includeTenant ? [TenantA] : [],
            ClientId = clientId,
        };
        Assert.False(options.IsEnabled);
        options.Validate();
    }

    [Fact]
    public void ExplicitFalse_ForcesOff_EvenWithCredentials()
    {
        var options = new AzureAdOptions { Enabled = false, AllowedTenantIds = [TenantA], ClientId = Client };
        Assert.True(options.HasCredentials);
        Assert.False(options.IsEnabled);
        options.Validate();
    }

    [Fact]
    public void ExplicitTrue_WithoutCredentials_IsAStartupError()
    {
        var options = new AzureAdOptions { Enabled = true };
        var error = Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Contains("AllowedTenantIds", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplicitTrue_WithCredentials_Enables()
    {
        var options = new AzureAdOptions { Enabled = true, AllowedTenantIds = [TenantA], ClientId = Client };
        Assert.True(options.IsEnabled);
        options.Validate();
    }

    [Fact]
    public void Enabled_WithBlankAllowedTenantEntry_IsAStartupError()
    {
        var options = new AzureAdOptions { Enabled = true, AllowedTenantIds = [TenantA, "  "], ClientId = Client };
        var error = Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Contains("AllowedTenantIds", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Enabled_WithBlankDefaultRole_IsAStartupError()
    {
        var options = new AzureAdOptions { AllowedTenantIds = [TenantA], ClientId = Client, DefaultRole = "  " };
        var error = Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Contains("DefaultRole", error.Message, StringComparison.Ordinal);
    }

    /// <summary>One allowed tenant pins the authority to it, which is what keeps B2B GUEST sign-in working: an
    /// external address resolves as a guest of THIS tenant rather than as a member of its own home tenant, where
    /// the app is unknown. Sending a single-tenant estate to the shared endpoint would silently break every
    /// external consultant's sign-in.</summary>
    [Fact]
    public void ResolveAuthority_WithOneTenant_PinsToThatTenant()
    {
        var options = new AzureAdOptions { AllowedTenantIds = [TenantA], ClientId = Client };
        Assert.Equal($"https://login.microsoftonline.com/{TenantA}/v2.0", options.ResolveAuthority());
    }

    [Fact]
    public void ResolveAuthority_WithSeveralTenants_UsesTheOrganizationsEndpoint()
    {
        var options = new AzureAdOptions { AllowedTenantIds = [TenantA, TenantB], ClientId = Client };
        Assert.Equal("https://login.microsoftonline.com/organizations/v2.0", options.ResolveAuthority());
    }

    [Fact]
    public void ResolveAuthority_IgnoresBlankEntriesWhenDecidingToPin()
    {
        var options = new AzureAdOptions { AllowedTenantIds = [TenantA, "  "], ClientId = Client };
        Assert.Equal($"https://login.microsoftonline.com/{TenantA}/v2.0", options.ResolveAuthority());
    }

    [Fact]
    public void ResolveAuthority_HonoursOverride_AndTrimsTrailingSlash()
    {
        var options = new AzureAdOptions
        {
            AllowedTenantIds = [TenantA, TenantB],
            ClientId = Client,
            Authority = "https://login.microsoftonline.us/",
        };
        Assert.Equal("https://login.microsoftonline.us/organizations/v2.0", options.ResolveAuthority());
    }

    [Fact]
    public void ResolveAuthority_HonoursOverride_WhenPinnedToOneTenant()
    {
        var options = new AzureAdOptions
        {
            AllowedTenantIds = [TenantA],
            ClientId = Client,
            Authority = "https://login.microsoftonline.us/",
        };
        Assert.Equal($"https://login.microsoftonline.us/{TenantA}/v2.0", options.ResolveAuthority());
    }

    [Fact]
    public void TenantAuthority_BuildsTheConcretePerTenantEndpoint()
    {
        var options = new AzureAdOptions { AllowedTenantIds = [TenantA], ClientId = Client };
        Assert.Equal($"https://login.microsoftonline.com/{TenantA}/v2.0", options.TenantAuthority(TenantA));
    }

    [Theory]
    [InlineData(new[] { "SqlFlow.Operator" }, "operator")]
    [InlineData(new[] { "SqlFlow.Viewer", "SqlFlow.Admin", "SqlFlow.Operator" }, "admin")]
    [InlineData(new[] { "sqlflow.operator", "Unrelated.Role" }, "operator")]
    [InlineData(new[] { "Unrelated.Role" }, "viewer")]
    [InlineData(new string[0], "viewer")]
    public void AnEntraUsersRole_IsTheHighestMappedAppRole_OrTheDefault(string[] appRoles, string expected)
    {
        Assert.Equal(expected, new AzureAdOptions().RoleFor(appRoles));
    }

    [Fact]
    public void TheRoleMapping_TakesConfiguredEntries_BesideTheDefaults_AndRefusesARoleThatIsNotBuiltIn()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureAd:AllowedTenantIds:0"] = TenantA,
            ["AzureAd:ClientId"] = Client,
            ["AzureAd:RoleMapping:Estate.Operators"] = "operator",
            ["AzureAd:DefaultRole"] = "viewer",
        }).Build();
        var options = configuration.GetSection("AzureAd").Get<AzureAdOptions>()!;

        options.Validate();
        Assert.Equal("operator", options.RoleFor(["Estate.Operators"]));
        Assert.Equal("admin", options.RoleFor([AzureAdOptions.AppRoleAdmin, "Estate.Operators"]));

        options.RoleMapping["Estate.Owners"] = "owner";
        var refused = Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Contains("RoleMapping:Estate.Owners", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheAppRoles_AreReadFromTheRolesClaim_HoweverTheTokenHandlerShapedIt()
    {
        using var array = JsonDocument.Parse("""["SqlFlow.Admin", "", "SqlFlow.Viewer"]""");
        Assert.Equal(["SqlFlow.Operator"], EntraTokenValidator.StringsClaim(new Dictionary<string, object> { ["roles"] = "SqlFlow.Operator" }, "roles"));
        Assert.Equal(["SqlFlow.Admin", "SqlFlow.Viewer"], EntraTokenValidator.StringsClaim(
            new Dictionary<string, object> { ["roles"] = new List<object> { "SqlFlow.Admin", "SqlFlow.Viewer", "SqlFlow.Admin" } }, "roles"));
        Assert.Equal(["SqlFlow.Admin", "SqlFlow.Viewer"], EntraTokenValidator.StringsClaim(
            new Dictionary<string, object> { ["roles"] = array.RootElement.Clone() }, "roles"));
        Assert.Empty(EntraTokenValidator.StringsClaim(new Dictionary<string, object>(), "roles"));
    }

    [Fact]
    public void PasswordSignIn_IsBreakGlassWhileEntraIsOn_EveryAccountsOtherwise_UnlessTheSettingSays()
    {
        var entra = new AzureAdOptions { AllowedTenantIds = [TenantA], ClientId = Client };
        Assert.Equal(LocalSignInModes.BreakGlass, new ControlPlaneOptions { AzureAd = entra }.LocalSignInMode);
        Assert.Equal(LocalSignInModes.All, new ControlPlaneOptions().LocalSignInMode);
        Assert.Equal(LocalSignInModes.All, new ControlPlaneOptions { AzureAd = entra, Auth = new AuthOptions { LocalSignIn = "ALL" } }.LocalSignInMode);
        Assert.True(new ControlPlaneOptions { Auth = new AuthOptions { LocalSignIn = "breakglass" } }.PasswordSignInIsBreakGlass);

        var refused = Assert.Throws<InvalidOperationException>(new AuthOptions { LocalSignIn = "everyone" }.Validate);
        Assert.Contains("ControlPlane:Auth:LocalSignIn", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("admin", "Admin", true)]
    [InlineData("admin", " admin ", true)]
    [InlineData("admin", "operator", false)]
    [InlineData(null, "admin", false)]
    public void TheBreakGlassAccount_IsTheInitialAdmin_WhateverTheCasing(string? configured, string username, bool expected)
    {
        var options = new ControlPlaneOptions { Bootstrap = new BootstrapOptions { AdminUsername = configured } };
        Assert.Equal(expected, options.IsBreakGlassAccount(username));
    }

    [Fact]
    public void TenantAuthority_HonoursOverride()
    {
        var options = new AzureAdOptions
        {
            AllowedTenantIds = [TenantA],
            ClientId = Client,
            Authority = "https://login.microsoftonline.us",
        };
        Assert.Equal($"https://login.microsoftonline.us/{TenantA}/v2.0", options.TenantAuthority(TenantA));
    }
}
