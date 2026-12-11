using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SqlFlow.Catalog;
using SqlFlow.ControlPlane.Api;
using SqlFlow.ControlPlane.Configuration;
using SqlFlow.ControlPlane.Security;
using Xunit;

namespace SqlFlow.ControlPlane.Tests;

/// <summary>
/// A personal access token lives at most as long as the control plane allows (<c>ControlPlane:Auth:MaxTokenDays</c>, a
/// year by default): a longer expiry is refused, an omitted one is given the longest allowed, and only where the setting
/// is 0 may a token never expire. The sign-in providers say the limit, so the token form offers only what is accepted.
/// The database tests name their users with a marker of their own and remove their rows by it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AccessTokenLifetimeApiTests
{
    private const string Password = "a-long-lifetime-password-1234";

    [Fact]
    public async Task TheProviders_SayTheLongestATokenLives()
    {
        using (var factory = new ControlPlaneAppFactory())
        using (var client = factory.CreateClient())
        {
            Assert.Equal(AuthOptions.DefaultMaxTokenDays, (await ProvidersAsync(client)).MaxTokenDays);
        }

        using (var factory = new ControlPlaneAppFactory().WithSetting("ControlPlane:Auth:MaxTokenDays", "0"))
        using (var client = factory.CreateClient())
        {
            Assert.Equal(0, (await ProvidersAsync(client)).MaxTokenDays);
        }
    }

    [SkippableFact]
    public async Task ATokenLivesAtMostAYear_AndOneAskedForWithNoExpiryIsGivenTheYear()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var marker = Marker();

        try
        {
            await SeedUserAsync(cs, marker + "-ana");
            using var factory = new ControlPlaneAppFactory().WithCatalog(cs).WithSetting("ControlPlane:Worker:Enabled", "false");
            using var client = factory.CreateClient();
            var session = await SessionAsync(client, marker + "-ana");

            var before = DateTime.UtcNow;
            var omitted = await CreateAsync(client, session, null);
            Assert.Equal(HttpStatusCode.Created, omitted.Status);
            Assert.NotNull(omitted.Token!.ExpiresUtc);
            Assert.InRange(omitted.Token.ExpiresUtc!.Value, before.AddDays(365).AddMinutes(-1), DateTime.UtcNow.AddDays(365).AddMinutes(1));

            var month = await CreateAsync(client, session, 30);
            Assert.Equal(HttpStatusCode.Created, month.Status);
            Assert.InRange(month.Token!.ExpiresUtc!.Value, before.AddDays(30).AddMinutes(-1), DateTime.UtcNow.AddDays(30).AddMinutes(1));

            var longer = await CreateAsync(client, session, 366);
            Assert.Equal(HttpStatusCode.BadRequest, longer.Status);
            Assert.Contains("between 1 and 365 days", longer.Problem, StringComparison.Ordinal);
            Assert.Contains("ControlPlane:Auth:MaxTokenDays", longer.Problem, StringComparison.Ordinal);
        }
        finally
        {
            await CleanupAsync(cs, marker);
        }
    }

    [SkippableFact]
    public async Task WithNoLimit_ATokenMayNeverExpire_AndAnExpiryStopsAtADecade()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        var marker = Marker();

        try
        {
            await SeedUserAsync(cs, marker + "-ana");
            using var factory = new ControlPlaneAppFactory().WithCatalog(cs)
                .WithSetting("ControlPlane:Worker:Enabled", "false")
                .WithSetting("ControlPlane:Auth:MaxTokenDays", "0");
            using var client = factory.CreateClient();
            var session = await SessionAsync(client, marker + "-ana");

            var never = await CreateAsync(client, session, null);
            Assert.Equal(HttpStatusCode.Created, never.Status);
            Assert.Null(never.Token!.ExpiresUtc);

            Assert.Equal(HttpStatusCode.Created, (await CreateAsync(client, session, AuthOptions.LongestTokenDays)).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await CreateAsync(client, session, AuthOptions.LongestTokenDays + 1)).Status);
        }
        finally
        {
            await CleanupAsync(cs, marker);
        }
    }

    private static string Marker() => "token-life-" + Guid.NewGuid().ToString("N")[..10];

    private static async Task<AuthProvidersDto> ProvidersAsync(HttpClient client)
    {
        using var response = await client.GetAsync(new Uri("/api/v1/auth/providers", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthProvidersDto>())!;
    }

    private static async Task<(HttpStatusCode Status, AccessTokenDto? Token, string Problem)> CreateAsync(
        HttpClient client, string session, int? expiresInDays)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v1/me/tokens", UriKind.Relative))
        {
            Content = JsonContent.Create(new CreateAccessTokenRequest("lifetime", ["read"], expiresInDays)),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session);
        using var response = await client.SendAsync(request);
        return response.StatusCode == HttpStatusCode.Created
            ? (response.StatusCode, (await response.Content.ReadFromJsonAsync<CreatedAccessTokenDto>())!.Token, string.Empty)
            : (response.StatusCode, null, await response.Content.ReadAsStringAsync());
    }

    private static async Task<string> SessionAsync(HttpClient client, string username)
    {
        using var response = await client.PostAsJsonAsync(new Uri("/api/v1/auth/login", UriKind.Relative), new LoginRequest(username, Password));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<SessionResponse>())!.AccessToken;
    }

    private static async Task SeedUserAsync(string cs, string username)
    {
        await using var db = CatalogDatabase.Create(cs);
        var now = DateTime.UtcNow;
        await UserStore.EnsureRoleAsync(db, RoleNames.Admin, "read operate author admin", "Full control.", now);
        await UserStore.EnsureRoleAsync(db, RoleNames.Operator, "read operate author", "Operations.", now);
        await UserStore.EnsureRoleAsync(db, RoleNames.Viewer, "read", "Read-only.", now);
        var hash = new PasswordHasher<CatalogUser>().HashPassword(new CatalogUser { Username = username }, Password);
        var (status, _) = await UserStore.CreateLocalAsync(db, username, hash, RoleNames.Operator, null, null, now);
        Assert.Equal(UserCreateStatus.Created, status);
    }

    private static async Task CleanupAsync(string cs, string marker)
    {
        await using var db = CatalogDatabase.Create(cs);
        var users = await db.Users.AsNoTracking().Where(u => u.Username.StartsWith(marker)).Select(u => u.Id).ToListAsync();
        var tokens = await db.AccessTokens.AsNoTracking().Where(t => users.Contains(t.UserId)).Select(t => t.Id.ToString()).ToListAsync();
        await db.AccessTokens.Where(t => users.Contains(t.UserId)).ExecuteDeleteAsync();
        await db.Users.Where(u => users.Contains(u.Id)).ExecuteDeleteAsync();
        await db.AccessAuditEvents
            .Where(e => (e.Actor != null && e.Actor.StartsWith(marker)) || (e.Subject != null && (e.Subject.StartsWith(marker) || tokens.Contains(e.Subject))))
            .ExecuteDeleteAsync();
    }
}
