using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SqlFlow.Catalog;
using SqlFlow.ControlPlane.Hosting;
using SqlFlow.ControlPlane.Security;
using SqlFlow.Core.Hosting;

namespace SqlFlow.ControlPlane.Tests;

/// <summary>
/// Hosts the control plane in-memory through <see cref="WebApplicationFactory{TEntryPoint}"/> with a deterministic
/// test configuration: a fixed HS256 signing key (well over the 32-byte minimum the host validates at startup), a
/// fixed bootstrap secret so <c>POST /api/v1/auth/token</c> is mapped, and a catalog connection. The default
/// connection is a harmless non-empty placeholder: the host binds the catalog
/// <see cref="Microsoft.EntityFrameworkCore.DbContext"/> lazily, so it boots and serves the no-database surface
/// (auth, health/live, OpenAPI, 401s) without any SQL Server. DB-backed tests use <see cref="WithCatalog"/> to
/// point the same host at a real, migrated catalog.
/// </summary>
public sealed class ControlPlaneAppFactory : WebApplicationFactory<Program>
{
    /// <summary>A 64-character signing key: deterministic and comfortably above the 256-bit HS256 minimum.</summary>
    public const string SigningKey = "sqlflow-control-plane-test-signing-key-0123456789abcdef-PADDING";

    /// <summary>The bootstrap secret the test token endpoint accepts: at least 32 bytes, the minimum the host
    /// validates at startup.</summary>
    public const string BootstrapSecret = "test-bootstrap-secret-value-0123456789-PADDING";

    public const string Issuer = "sqlflow-control-plane-tests";

    public const string Audience = "sqlflow-tests";

    /// <summary>The stand-in catalog connection for tests that never reach a database. Endpoints that query the
    /// catalog past their authorization boundary (cancel-run, for instance) do issue a real connection attempt
    /// against it, and the catalog enables EF Core connection resiliency, so an unresolvable host name would be
    /// retried as transient for roughly a minute before the call gave up. A closed port on the loopback address
    /// is refused outright, which the retry strategy treats as non-transient, so those endpoints fail at once.</summary>
    private const string PlaceholderConnection =
        "Server=127.0.0.1,1;Database=unused;TrustServerCertificate=True;Connect Timeout=1;ConnectRetryCount=0";

    private string _catalogConnection = PlaceholderConnection;

    /// <summary>Every log line the host emits, captured in memory so a test can read the background worker's own
    /// diagnostics (which run off-thread and never reach xUnit output) when an assertion fails.</summary>
    public ConcurrentQueue<string> Logs { get; } = new();

    /// <summary>Points the host's catalog at <paramref name="catalogConnection"/> (used by DB-backed tests). Must be
    /// called before the first client is created, since the connection is read when the host is first built.</summary>
    public ControlPlaneAppFactory WithCatalog(string catalogConnection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogConnection);
        _catalogConnection = catalogConnection;
        return this;
    }

    /// <summary>Extra configuration a test needs applied before the host is built, for settings the shipped
    /// defaults leave off (a feature switch, for instance). Must be called before the first client.</summary>
    private readonly Dictionary<string, string> _settings = [];

    /// <summary>Service registrations a test adds to the host after its own, applied in order.</summary>
    private readonly List<Action<IServiceCollection>> _services = [];

    /// <summary>Adds service registrations to the host (a flow kind a module would register, say), applied after the
    /// host's own so a test can extend or replace them. Must be called before the first client.</summary>
    public ControlPlaneAppFactory WithServices(Action<IServiceCollection> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _services.Add(configure);
        return this;
    }

    /// <summary>The branding this host runs with, when a test sets one; the entry point's SQLFlow branding otherwise.</summary>
    private ProductBranding? _branding;

    /// <summary>Runs the host branded as <paramref name="branding"/>, as a product host passing it to
    /// <see cref="ControlPlaneHost.Build(string[], ProductBranding, IControlPlaneModule[])"/> does. Must be called before
    /// the first client.</summary>
    public ControlPlaneAppFactory WithBranding(ProductBranding branding)
    {
        ArgumentNullException.ThrowIfNull(branding);
        _branding = branding;
        return this;
    }

    /// <summary>The modules this host composes, registered in order after the host's own services.</summary>
    private readonly List<IControlPlaneModule> _modules = [];

    /// <summary>Composes <paramref name="modules"/> into the host exactly as <see cref="ControlPlaneHost"/> does for a product
    /// host: each module's services are registered through the same registration, and its endpoints are mapped when the host
    /// is built. Must be called before the first client.</summary>
    public ControlPlaneAppFactory WithModules(params IControlPlaneModule[] modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        _modules.AddRange(modules);
        return this;
    }

    /// <summary>Overrides one configuration value for this host. Applied after the standard test settings, so
    /// a test can turn on a feature the deployed default leaves off.</summary>
    public ControlPlaneAppFactory WithSetting(string key, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        _settings[key] = value;
        return this;
    }

    /// <summary>The accounts <see cref="AddAccountAsync"/> added, removed when the factory is disposed.</summary>
    private readonly List<Guid> _accounts = [];

    /// <summary>
    /// Adds an active local account holding <paramref name="role"/> to the host's catalog and answers its id, for a test
    /// that mints a session for it: a session acts with its account as the catalog holds it
    /// (<see cref="SessionAccountValidation"/>), so a token naming an account that is not there is refused. The role must
    /// exist in the catalog (a host seeds the built-in ones when it starts), and the account is removed when the factory
    /// is disposed. Needs <see cref="WithCatalog"/>.
    /// </summary>
    public async Task<Guid> AddAccountAsync(string username, string role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        if (string.Equals(_catalogConnection, PlaceholderConnection, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("An account needs a catalog: call WithCatalog before AddAccountAsync.");
        }

        var id = Guid.NewGuid();
        var nowUtc = DateTime.UtcNow;
        await using var catalog = CatalogDatabase.Create(_catalogConnection);
        catalog.Users.Add(new CatalogUser
        {
            Id = id,
            Username = $"{username}-{id:N}",
            Provider = UserProviders.Local,
            Role = role,
            Active = true,
            CreatedUtc = nowUtc,
            UpdatedUtc = nowUtc,
        });
        await catalog.SaveChangesAsync();
        _accounts.Add(id);
        return id;
    }

    /// <summary>Removes the accounts <see cref="AddAccountAsync"/> added, then stops the host.</summary>
    public override async ValueTask DisposeAsync()
    {
        if (_accounts.Count > 0)
        {
            var ids = _accounts.ToList();
            _accounts.Clear();
            await using var catalog = CatalogDatabase.Create(_catalogConnection);
            await catalog.Users.Where(u => ids.Contains(u.Id)).ExecuteDeleteAsync();
        }

        await base.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // A test estate never reads the local development file. The suites run inside a checkout that may hold a
        // developer's real connections and credentials, and whatever a host applies stays in this process: every later
        // host reads it as configuration, and every CLI the suites start inherits it. Set before the entry point runs,
        // and on every host, because the tests of the file itself clear it for their own duration.
        Environment.SetEnvironmentVariable(ControlPlaneHost.LocalEnvFileVariable, "false");

        builder.UseEnvironment(Environments.Production);

        // The top-level Program reads ControlPlane configuration eagerly during host build and fails fast on a
        // missing signing key, so the test values must be present before that runs. UseSetting writes into the
        // web host's configuration, which WebApplication.CreateBuilder layers into builder.Configuration, so these
        // are resolved by the time Program binds and validates the ControlPlane options.
        builder.UseSetting("ControlPlane:Catalog:ConnectionReference", _catalogConnection);
        builder.UseSetting("ControlPlane:Jwt:SigningKey", SigningKey);
        builder.UseSetting("ControlPlane:Jwt:BootstrapSecret", BootstrapSecret);
        builder.UseSetting("ControlPlane:Jwt:Issuer", Issuer);
        builder.UseSetting("ControlPlane:Jwt:Audience", Audience);
        builder.UseSetting("ControlPlane:Jwt:AccessTokenMinutes", "60");
        // A generous rate limit for the in-memory test host: rate limiting is exercised by its own dedicated test,
        // not incidentally by suites that legitimately make many calls (e.g. the run-trigger test polls the run
        // detail endpoint until the worker finishes). The production default (120/60s) stays in the shipped config.
        builder.UseSetting("ControlPlane:RateLimit:PermitPerWindow", "1000000");
        builder.UseSetting("ControlPlane:RateLimit:WindowSeconds", "60");
        // A 1-second scheduler tick so the end-to-end scheduling test fires promptly; the shipped default is 15s.
        builder.UseSetting("ControlPlane:Scheduler:PollSeconds", "1");
        // A 1-second managed-sync tick so the end-to-end sync test runs promptly; the shipped default is 30s.
        builder.UseSetting("ControlPlane:ManagedSync:PollSeconds", "1");

        foreach (var (key, value) in _settings)
        {
            builder.UseSetting(key, value);
        }

        // The modules register while the host is built, after the entry point's own registrations, through the same
        // registration ControlPlaneHost uses; ControlPlaneHost then maps their endpoints from the built host.
        builder.ConfigureServices((context, services) =>
        {
            foreach (var module in _modules)
            {
                services.AddControlPlaneModule(module, context.Configuration, context.HostingEnvironment);
            }
        });

        builder.ConfigureTestServices(services =>
        {
            // A host with no catalog has no account to hold a session to, so it takes a user's token as issued; a test
            // with a catalog keeps the control plane's own check and mints its sessions for accounts it adds.
            if (string.Equals(_catalogConnection, PlaceholderConnection, StringComparison.Ordinal))
            {
                services.RemoveAll<ISessionAccountCheck>();
                services.AddSingleton<ISessionAccountCheck, TokenAsIssued>();
            }

            if (_branding is not null)
            {
                services.RemoveAll<ProductBranding>();
                services.AddSingleton(_branding);
            }

            foreach (var configure in _services)
            {
                configure(services);
            }
        });

        builder.ConfigureLogging(logging =>
        {
            logging.AddProvider(new CapturingLoggerProvider(Logs));
            logging.SetMinimumLevel(LogLevel.Information);
        });
    }
}

/// <summary>The session check of a host with no catalog: a user's token acts as it was issued.</summary>
internal sealed class TokenAsIssued : ISessionAccountCheck
{
    public Task<ClaimsPrincipal?> ActingAsAsync(ClaimsPrincipal session, Guid userId, CancellationToken ct)
        => Task.FromResult<ClaimsPrincipal?>(session);
}
