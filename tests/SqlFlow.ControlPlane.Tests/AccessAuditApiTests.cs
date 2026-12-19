using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SqlFlow.Catalog;
using SqlFlow.ControlPlane.Api;
using SqlFlow.ControlPlane.Maintenance;
using SqlFlow.ControlPlane.Security;
using Xunit;

namespace SqlFlow.ControlPlane.Tests;

/// <summary>
/// The access audit end to end: each sign-in, token, device, user and credential endpoint writes its event as it ends, the
/// admin-only route pages and filters them, a write the catalog cannot take never fails the request it audits, and the
/// automatic cleanup removes what is older than the configured retention. The database tests name their users, subjects
/// and actors with a marker of their own, read the audit through the API, and remove their rows by that marker.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AccessAuditApiTests
{
    private const string Password = "a-long-audit-password-1234";

    // ---- No database -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheAudit_IsReadByAnAdminOnly()
    {
        using var factory = new ControlPlaneAppFactory();
        using var client = factory.CreateClient();

        using var anonymous = await client.GetAsync(new Uri("/api/v1/access-audit", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var operatorToken = await BootstrapTokenAsync(client, ["read", "operate", "author"], null);
        using var forbidden = await SendAsync(client, operatorToken, HttpMethod.Get, "/api/v1/access-audit", null);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task ASignIn_GoesOn_WhenTheAuditCannotBeWritten()
    {
        // The factory's stand-in catalog refuses every connection: the token is issued all the same, and the log says what
        // the audit could not record.
        using var factory = new ControlPlaneAppFactory();
        using var client = factory.CreateClient();

        var token = await BootstrapTokenAsync(client, ["read"], "audit-outage");

        Assert.False(string.IsNullOrEmpty(token));
        Assert.Contains(factory.Logs, line => line.Contains("The access audit could not record signin.succeeded", StringComparison.Ordinal)
            && line.Contains("audit-outage", StringComparison.Ordinal));
    }

    // ---- Against the catalog ---------------------------------------------------------------------------------------

    [SkippableFact]
    public async Task EverySignIn_IsRecorded_WithWhyARefusedOneWasRefused()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var marker = Marker();
        var username = marker + "-viewer";
        var from = DateTime.UtcNow.AddMinutes(-1);

        try
        {
            await SeedUserAsync(cs, username, RoleNames.Viewer);
            using var factory = new ControlPlaneAppFactory().WithCatalog(cs).WithSetting("ControlPlane:Worker:Enabled", "false");
            using var client = factory.CreateClient();
            var admin = await BootstrapTokenAsync(client, ["read", "operate", "admin"], marker + "-admin");

            Assert.Equal(HttpStatusCode.OK, (await LoginAsync(client, username, Password)).StatusCode);
            for (var i = 0; i < LoginThrottle.MaxFailures; i++)
            {
                Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(client, username, "not-the-password-000")).StatusCode);
            }

            Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginAsync(client, username, Password)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(client, marker + "-nobody", Password)).StatusCode);

            var events = await ReadAsync(client, admin, $"actor={username}&from={Iso(from)}");
            Assert.Equal(1 + LoginThrottle.MaxFailures + 1, events.Total);
            Assert.Equal(AccessAuditActions.SignInLocked, events.Items[0].Action);
            Assert.Equal(AccessAuditActions.SignInSucceeded, events.Items[^1].Action);
            Assert.All(events.Items, e => Assert.Equal(AccessAuditMethods.Password, e.Method));
            Assert.All(events.Items, e => Assert.Equal(username, e.Subject));
            Assert.Contains("role viewer", events.Items[^1].Detail, StringComparison.Ordinal);
            Assert.Equal(AccessAuditOutcomes.Succeeded, events.Items[^1].Outcome);

            var failed = await ReadAsync(client, admin, $"actor={username}&action={AccessAuditActions.SignInFailed}&q=wrong%20password");
            Assert.Equal(LoginThrottle.MaxFailures, failed.Total);
            Assert.All(failed.Items, e => Assert.Equal(AccessAuditOutcomes.Failed, e.Outcome));

            var nobody = Assert.Single((await ReadAsync(client, admin, $"actor={marker}-nobody")).Items);
            Assert.Equal("no such account", nobody.Detail);

            // The bootstrap secret's own sign-in, and a wrong secret.
            var boot = Assert.Single((await ReadAsync(client, admin, $"actor={marker}-admin")).Items);
            Assert.Equal((AccessAuditActions.SignInSucceeded, AccessAuditMethods.Bootstrap), (boot.Action, boot.Method));
            Assert.Contains("admin", boot.Detail, StringComparison.Ordinal);
            using (var wrong = await client.PostAsJsonAsync(new Uri("/api/v1/auth/token", UriKind.Relative),
                new TokenRequest("not-the-bootstrap-secret-0123456789-xyz", marker + "-guess", ["read"])))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
            }

            var guess = Assert.Single((await ReadAsync(client, admin, $"actor={marker}-guess")).Items);
            Assert.Equal((AccessAuditActions.SignInFailed, "invalid bootstrap secret"), (guess.Action, guess.Detail));

            // A window that ends before it starts is refused.
            using var backwards = await SendAsync(client, admin, HttpMethod.Get, $"/api/v1/access-audit?from={Iso(from)}&to={Iso(from.AddMinutes(-1))}", null);
            Assert.Equal(HttpStatusCode.BadRequest, backwards.StatusCode);
        }
        finally
        {
            await CleanupAsync(cs, marker);
        }
    }

    [SkippableFact]
    public async Task APersonalAccessToken_CreatedAndRevoked_IsRecordedUnderItsId()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var marker = Marker();
        var username = marker + "-op";

        try
        {
            await SeedUserAsync(cs, username, RoleNames.Operator);
            using var factory = new ControlPlaneAppFactory().WithCatalog(cs).WithSetting("ControlPlane:Worker:Enabled", "false");
            using var client = factory.CreateClient();
            var admin = await BootstrapTokenAsync(client, ["read", "operate", "admin"], marker + "-admin");
            var session = await SessionAsync(client, username);

            using var created = await SendAsync(client, session, HttpMethod.Post, "/api/v1/me/tokens",
                new CreateAccessTokenRequest(marker + " laptop", ["read"], 30));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var token = (await created.Content.ReadFromJsonAsync<CreatedAccessTokenDto>())!.Token;

            using (var revoke = await SendAsync(client, session, HttpMethod.Delete, $"/api/v1/me/tokens/{token.Id}", null))
            {
                Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
            }

            using (var again = await SendAsync(client, session, HttpMethod.Delete, $"/api/v1/me/tokens/{token.Id}", null))
            {
                Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
            }

            var events = await ReadAsync(client, admin, $"subject={token.Id:D}");
            Assert.Equal(
                [
                    (AccessAuditActions.TokenRevoked, AccessAuditOutcomes.Failed),
                    (AccessAuditActions.TokenRevoked, AccessAuditOutcomes.Succeeded),
                    (AccessAuditActions.TokenCreated, AccessAuditOutcomes.Succeeded),
                ],
                events.Items.Select(e => (e.Action, e.Outcome)));
            Assert.All(events.Items, e => Assert.Equal((username, AccessAuditMethods.Session), (e.Actor, e.Method)));
            var minted = events.Items[^1].Detail!;
            Assert.Contains(marker + " laptop", minted, StringComparison.Ordinal);
            Assert.Contains(token.Prefix, minted, StringComparison.Ordinal);
            Assert.Contains("scopes read", minted, StringComparison.Ordinal);
            Assert.Contains("expires", minted, StringComparison.Ordinal);
        }
        finally
        {
            await CleanupAsync(cs, marker);
        }
    }

    [SkippableFact]
    public async Task EveryUserChange_IsRecorded_ByWhoMadeItAndHow()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var marker = Marker();
        var anchor = marker + "-anchor";
        var member = marker + "-member";
        var renamed = marker + "-renamed";
        var from = DateTime.UtcNow.AddMinutes(-1);

        try
        {
            // An anchor admin signs in and mints an admin token, so the user changed is never the last admin and the change
            // is made with a personal access token.
            await SeedUserAsync(cs, anchor, RoleNames.Admin);
            using var factory = new ControlPlaneAppFactory().WithCatalog(cs).WithSetting("ControlPlane:Worker:Enabled", "false");
            using var client = factory.CreateClient();
            var bootstrap = await BootstrapTokenAsync(client, ["read", "operate", "admin"], marker + "-boot");
            var session = await SessionAsync(client, anchor);
            using var minted = await SendAsync(client, session, HttpMethod.Post, "/api/v1/me/tokens",
                new CreateAccessTokenRequest(marker + " admin", ["read", "operate", "admin"], null));
            var pat = (await minted.Content.ReadFromJsonAsync<CreatedAccessTokenDto>())!.Secret;

            using var create = await SendAsync(client, bootstrap, HttpMethod.Post, "/api/v1/users",
                new CreateUserRequest(member, Password, RoleNames.Operator, null, null));
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            var id = (await create.Content.ReadFromJsonAsync<UserDto>())!.Id;

            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, pat, HttpMethod.Post, $"/api/v1/users/{id}/role", new SetRoleRequest(RoleNames.Admin))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, bootstrap, HttpMethod.Post, $"/api/v1/users/{id}/deactivate", null)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, bootstrap, HttpMethod.Post, $"/api/v1/users/{id}/activate", null)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, bootstrap, HttpMethod.Post, $"/api/v1/users/{id}/password", new SetPasswordRequest(Password + "-2"))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, bootstrap, HttpMethod.Post, $"/api/v1/users/{id}/profile",
                new UpdateUserProfileRequest(renamed, "member@example.test", null))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, bootstrap, HttpMethod.Delete, $"/api/v1/users/{id}", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, bootstrap, HttpMethod.Post, $"/api/v1/users/{id}/role", new SetRoleRequest(RoleNames.Viewer))).StatusCode);

            var events = (await ReadAsync(client, bootstrap, $"q={marker}-&from={Iso(from)}&pageSize=200")).Items
                .Where(e => e.Action.StartsWith("user.", StringComparison.Ordinal))
                .Reverse()
                .ToList();
            Assert.Equal(
                [
                    AccessAuditActions.UserCreated, AccessAuditActions.UserRoleChanged, AccessAuditActions.UserDeactivated,
                    AccessAuditActions.UserActivated, AccessAuditActions.UserPasswordSet, AccessAuditActions.UserProfileChanged,
                    AccessAuditActions.UserDeleted, AccessAuditActions.UserRoleChanged,
                ],
                events.Select(e => e.Action));

            var role = events[1];
            Assert.Equal((anchor, AccessAuditMethods.PersonalAccessToken, member), (role.Actor, role.Method, role.Subject));
            Assert.Equal("from operator to admin", role.Detail);
            Assert.Equal((marker + "-boot", AccessAuditMethods.Bootstrap), (events[0].Actor, events[0].Method));
            Assert.Equal($"username from {member} to {renamed}; email", events[5].Detail);
            Assert.Equal(renamed, events[6].Subject);
            Assert.Equal((AccessAuditOutcomes.Failed, "no such user", id.ToString("D")), (events[7].Outcome, events[7].Detail, events[7].Subject));
            Assert.All(events.Take(7), e => Assert.Equal(AccessAuditOutcomes.Succeeded, e.Outcome));
        }
        finally
        {
            await CleanupAsync(cs, marker);
        }
    }

    [SkippableFact]
    public async Task ADeviceSignIn_RecordsItsApproval_ItsToken_AndADenial()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var marker = Marker();
        var username = marker + "-dev";

        try
        {
            await SeedUserAsync(cs, username, RoleNames.Operator);
            using var factory = new ControlPlaneAppFactory().WithCatalog(cs).WithSetting("ControlPlane:Worker:Enabled", "false");
            using var client = factory.CreateClient();
            var admin = await BootstrapTokenAsync(client, ["read", "operate", "admin"], marker + "-admin");
            var session = await SessionAsync(client, username);

            var approved = await StartDeviceAsync(client);
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, session, HttpMethod.Post, "/api/v1/auth/device/approve",
                new DeviceApprovalRequest(approved.UserCode))).StatusCode);
            using (var poll = await client.PostAsJsonAsync(new Uri("/api/v1/auth/device/token", UriKind.Relative), new DeviceTokenRequest(approved.DeviceCode)))
            {
                Assert.Equal(HttpStatusCode.OK, poll.StatusCode);
            }

            var denied = await StartDeviceAsync(client);
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, session, HttpMethod.Post, "/api/v1/auth/device/deny",
                new DeviceApprovalRequest(denied.UserCode))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, session, HttpMethod.Post, "/api/v1/auth/device/approve",
                new DeviceApprovalRequest("NOPE-NOPE"))).StatusCode);

            var events = (await ReadAsync(client, admin, $"actor={username}")).Items.Reverse().ToList();
            Assert.Equal(
                [
                    (AccessAuditActions.SignInSucceeded, AccessAuditMethods.Password, AccessAuditOutcomes.Succeeded),
                    (AccessAuditActions.DeviceApproved, AccessAuditMethods.Session, AccessAuditOutcomes.Succeeded),
                    (AccessAuditActions.SignInSucceeded, AccessAuditMethods.Device, AccessAuditOutcomes.Succeeded),
                    (AccessAuditActions.DeviceDenied, AccessAuditMethods.Session, AccessAuditOutcomes.Succeeded),
                    (AccessAuditActions.DeviceApproved, AccessAuditMethods.Session, AccessAuditOutcomes.Failed),
                ],
                events.Select(e => (e.Action, e.Method, e.Outcome)));
            Assert.Equal("granted scopes read operate", events[1].Detail);
            Assert.Equal("scopes read operate", events[2].Detail);
            Assert.Equal("unknown or expired code", events[4].Detail);
        }
        finally
        {
            await CleanupAsync(cs, marker);
        }
    }

    [SkippableFact]
    public async Task AFirstSingleSignOn_RecordsTheUserItProvisioned_AndTheSignIn()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var marker = Marker();
        var username = marker + "-sso@example.test";
        var profile = new ExternalUserProfile(Guid.NewGuid().ToString("N"), username, "Audit SSO", username);
        var from = DateTime.UtcNow.AddMinutes(-1);

        try
        {
            using var factory = new ControlPlaneAppFactory()
                .WithCatalog(cs)
                .WithSetting("ControlPlane:Worker:Enabled", "false")
                .WithSetting("ControlPlane:AzureAd:Enabled", "true")
                .WithSetting("ControlPlane:AzureAd:AllowedTenantIds:0", "00000000-0000-0000-0000-000000000001")
                .WithSetting("ControlPlane:AzureAd:ClientId", "00000000-0000-0000-0000-000000000002")
                .WithServices(services => services.AddSingleton<IExternalTokenValidator>(
                    new FakeTokenValidator(token => token == marker ? profile : null)));
            using var client = factory.CreateClient();
            var admin = await BootstrapTokenAsync(client, ["read", "operate", "admin"], marker + "-admin");

            foreach (var token in new[] { marker, marker, "not-a-valid-token" })
            {
                using var exchange = await client.PostAsJsonAsync(new Uri("/api/v1/auth/exchange", UriKind.Relative), new ExchangeRequest(token));
                Assert.Equal(token == marker ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, exchange.StatusCode);
            }

            var events = (await ReadAsync(client, admin, $"actor={username}")).Items.Reverse().ToList();
            Assert.Equal(
                [AccessAuditActions.UserCreated, AccessAuditActions.SignInSucceeded, AccessAuditActions.SignInSucceeded],
                events.Select(e => e.Action));
            Assert.All(events, e => Assert.Equal(AccessAuditMethods.Entra, e.Method));
            Assert.Equal($"provisioned at the first single sign-on with role {RoleNames.Viewer}", events[0].Detail);

            var refused = await ReadAsync(client, admin, $"action={AccessAuditActions.SignInFailed}&q=did%20not%20validate&from={Iso(from)}");
            var invalid = Assert.Single(refused.Items);
            Assert.Null(invalid.Actor);
            await using var db = CatalogDatabase.Create(cs);
            await db.AccessAuditEvents.Where(e => e.Id == invalid.Id).ExecuteDeleteAsync();
        }
        finally
        {
            await CleanupAsync(cs, marker);
        }
    }

    [SkippableFact]
    public async Task TheAutomaticCleanup_RemovesWhatIsPastTheRetention_AndLogsIt()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var marker = Marker();
        var started = DateTime.UtcNow;

        try
        {
            await using (var db = CatalogDatabase.Create(cs))
            {
                foreach (var (when, detail) in new[] { (started.AddDays(-31), "past"), (started.AddDays(-29), "kept") })
                {
                    await AccessAuditStore.AppendAsync(db, new AccessAuditEntry(
                        AccessAuditActions.SignInSucceeded, AccessAuditOutcomes.Succeeded, marker, marker, AccessAuditMethods.Password, Detail: detail), when);
                }
            }

            // The pass is run by hand, with the reaper off so it does not run beside it.
            using var factory = new ControlPlaneAppFactory()
                .WithCatalog(cs)
                .WithSetting("ControlPlane:Worker:Enabled", "false")
                .WithSetting("ControlPlane:Maintenance:Enabled", "false")
                .WithSetting("ControlPlane:AccessAudit:RetentionDays", "30");
            using var client = factory.CreateClient();
            await factory.Services.GetRequiredService<MaintenanceRunner>().RunAutomaticAsync(CancellationToken.None);

            await using (var db = CatalogDatabase.Create(cs))
            {
                var left = await db.AccessAuditEvents.AsNoTracking().Where(e => e.Actor == marker).Select(e => e.Detail).ToListAsync();
                Assert.Equal("kept", Assert.Single(left));
                var logged = await db.MaintenanceCleanups.AsNoTracking()
                    .Where(c => c.AreaId == CatalogStorageContributor.AccessAuditArea && c.StartedUtc >= started.AddMinutes(-1))
                    .ToListAsync();
                var entry = Assert.Single(logged);
                Assert.Equal((CleanupTriggers.Automatic, "ControlPlane:AccessAudit:RetentionDays", 30), (entry.Trigger, entry.Actor, entry.Days));
                Assert.True(entry.Removed >= 1);
                Assert.Null(entry.Error);
                await db.MaintenanceCleanups.Where(c => c.Id == entry.Id).ExecuteDeleteAsync();
            }
        }
        finally
        {
            await CleanupAsync(cs, marker);
        }
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    private static string Marker() => "audit-api-" + Guid.NewGuid().ToString("N")[..10];

    private static string Iso(DateTime utc) => Uri.EscapeDataString(utc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));

    private static async Task<PagedResult<AccessAuditEventDto>> ReadAsync(HttpClient client, string token, string query)
    {
        using var response = await SendAsync(client, token, HttpMethod.Get, "/api/v1/access-audit?" + query, null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<PagedResult<AccessAuditEventDto>>())!;
    }

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string username, string password)
        => client.PostAsJsonAsync(new Uri("/api/v1/auth/login", UriKind.Relative), new LoginRequest(username, password));

    private static async Task<string> SessionAsync(HttpClient client, string username)
    {
        using var response = await LoginAsync(client, username, Password);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<SessionResponse>())!.AccessToken;
    }

    private static async Task<DeviceAuthorizationResponse> StartDeviceAsync(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync(new Uri("/api/v1/auth/device", UriKind.Relative), new DeviceAuthorizationRequest("audit-test", "read operate"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<DeviceAuthorizationResponse>())!;
    }

    private static async Task<string> BootstrapTokenAsync(HttpClient client, IReadOnlyList<string> scopes, string? subject)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri("/api/v1/auth/token", UriKind.Relative), new TokenRequest(ControlPlaneAppFactory.BootstrapSecret, subject, scopes));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<TokenResponse>())!.AccessToken;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string token, HttpMethod method, string path, object? body)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType());
        }

        return await client.SendAsync(request);
    }

    private static async Task SeedUserAsync(string cs, string username, string role)
    {
        await using var db = CatalogDatabase.Create(cs);
        var now = DateTime.UtcNow;
        await UserStore.EnsureRoleAsync(db, RoleNames.Admin, "read operate author admin", "Full control.", now);
        await UserStore.EnsureRoleAsync(db, RoleNames.Operator, "read operate author", "Operations.", now);
        await UserStore.EnsureRoleAsync(db, RoleNames.Viewer, "read", "Read-only.", now);
        var hash = new PasswordHasher<CatalogUser>().HashPassword(new CatalogUser { Username = username }, Password);
        var (status, _) = await UserStore.CreateLocalAsync(db, username, hash, role, null, null, now);
        Assert.Equal(UserCreateStatus.Created, status);
    }

    private static async Task CleanupAsync(string cs, string marker)
    {
        await using var db = CatalogDatabase.Create(cs);
        var users = await db.Users.AsNoTracking().Where(u => u.Username.StartsWith(marker)).Select(u => u.Id).ToListAsync();
        await db.AccessTokens.Where(t => users.Contains(t.UserId)).ExecuteDeleteAsync();
        await db.Users.Where(u => users.Contains(u.Id)).ExecuteDeleteAsync();
        var tokens = await db.AccessAuditEvents.AsNoTracking()
            .Where(e => e.Actor != null && e.Actor.StartsWith(marker) && e.Action == AccessAuditActions.TokenCreated)
            .Select(e => e.Subject)
            .ToListAsync();
        await db.AccessAuditEvents
            .Where(e => (e.Actor != null && e.Actor.StartsWith(marker)) || (e.Subject != null && (e.Subject.StartsWith(marker) || tokens.Contains(e.Subject))))
            .ExecuteDeleteAsync();
    }

    private sealed class FakeTokenValidator(Func<string, ExternalUserProfile?> validate) : IExternalTokenValidator
    {
        public Task<ExternalUserProfile?> ValidateAsync(string token, CancellationToken ct) => Task.FromResult(validate(token));
    }
}
