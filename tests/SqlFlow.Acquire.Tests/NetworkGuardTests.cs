using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using SqlFlow.Acquire.Engine;
using SqlFlow.Acquire.Landing;
using SqlFlow.Acquire.Runtime;
using SqlFlow.Core;
using SqlFlow.Core.Acquire;
using SqlFlow.Core.Runs;
using Xunit;

namespace SqlFlow.Acquire.Tests;

/// <summary>
/// The addresses a flow's requests may reach (docs/reference/flow/api.md, source.reliability): link-local, metadata and
/// platform addresses never, loopback and private ranges only when allowed, whether an address is written in a URL,
/// carried inside an IPv6 address, or what a host name resolves to when the connection opens.
/// </summary>
public sealed class NetworkPolicyTests
{
    [Theory]
    [InlineData("127.0.0.1", "a loopback address")]
    [InlineData("127.8.9.10", "a loopback address")]
    [InlineData("::1", "a loopback address")]
    [InlineData("169.254.169.254", "a link-local address")]
    [InlineData("fe80::1", "a link-local address")]
    [InlineData("0.0.0.0", "an unspecified address")]
    [InlineData("::", "an unspecified address")]
    [InlineData("224.0.0.1", "a multicast or reserved address")]
    [InlineData("255.255.255.255", "a multicast or reserved address")]
    [InlineData("ff02::1", "a multicast address")]
    [InlineData("168.63.129.16", "an address of the cloud platform itself")]
    [InlineData("100.100.100.200", "an address of the cloud platform itself")]
    [InlineData("fd00:ec2::254", "an address of the cloud platform itself")]
    [InlineData("10.0.0.5", "a private address")]
    [InlineData("172.20.1.1", "a private address")]
    [InlineData("192.168.1.1", "a private address")]
    [InlineData("100.64.0.1", "a private address")]
    [InlineData("fd12:3456::1", "a private address")]
    [InlineData("fec0::1", "a private address")]
    [InlineData("::ffff:10.0.0.5", "a private address")]
    [InlineData("::ffff:127.0.0.1", "a loopback address")]
    [InlineData("::ffff:169.254.169.254", "a link-local address")]
    [InlineData("::ffff:168.63.129.16", "an address of the cloud platform itself")]
    [InlineData("::127.0.0.1", "a loopback address")]
    [InlineData("::a9fe:a9fe", "a link-local address")]
    [InlineData("64:ff9b::a9fe:a9fe", "a link-local address")]
    [InlineData("64:ff9b::a83f:8110", "an address of the cloud platform itself")]
    [InlineData("2002:a9fe:a9fe::1", "a link-local address")]
    [InlineData("20.50.1.1", null)]
    [InlineData("172.32.0.1", null)]
    [InlineData("100.128.0.1", null)]
    [InlineData("2603:1030:20e:3::1", null)]
    public void Addresses_a_flow_may_not_reach_are_refused_with_the_reason(string address, string? refusal)
    {
        var reason = new NetworkPolicy().Refusal(IPAddress.Parse(address));
        if (refusal is null)
        {
            Assert.Null(reason);
        }
        else
        {
            Assert.NotNull(reason);
            Assert.StartsWith(refusal, reason, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Loopback_and_the_listed_private_ranges_are_reachable_and_nothing_unblocks_metadata()
    {
        var local = new NetworkPolicy { AllowLoopback = true };
        Assert.Null(local.Refusal(IPAddress.Loopback));
        Assert.Null(local.Refusal(IPAddress.IPv6Loopback));
        Assert.NotNull(local.Refusal(IPAddress.Parse("10.0.0.5")));
        Assert.NotNull(local.Refusal(IPAddress.Parse("169.254.169.254")));

        var vnet = new NetworkPolicy { PrivateNetworks = NetworkPolicy.ParseNetworks("10.20.0.0/16, fd12:3456::/48", "test") };
        Assert.Null(vnet.Refusal(IPAddress.Parse("10.20.7.9")));
        Assert.Null(vnet.Refusal(IPAddress.Parse("::ffff:10.20.7.9")));
        Assert.Null(vnet.Refusal(IPAddress.Parse("fd12:3456::9")));
        Assert.NotNull(vnet.Refusal(IPAddress.Parse("10.21.0.1")));
        Assert.NotNull(vnet.Refusal(IPAddress.Loopback));

        // Listing everything still reaches no loopback, link-local, metadata or platform address.
        var everything = new NetworkPolicy { PrivateNetworks = NetworkPolicy.ParseNetworks("0.0.0.0/0;::/0 169.254.0.0/16 127.0.0.0/8", "test") };
        Assert.Null(everything.Refusal(IPAddress.Parse("192.168.3.3")));
        Assert.NotNull(everything.Refusal(IPAddress.Parse("169.254.169.254")));
        Assert.NotNull(everything.Refusal(IPAddress.Parse("168.63.129.16")));
        Assert.NotNull(everything.Refusal(IPAddress.Parse("fd00:ec2::254")));
        Assert.NotNull(everything.Refusal(IPAddress.Loopback));
    }

    [Fact]
    public void A_listed_range_is_a_CIDR_range_or_an_address()
    {
        var parsed = NetworkPolicy.ParseNetworks("10.20.0.0/16,\tfd12:3456::/48 ; 192.168.5.7", NetworkPolicy.PrivateNetworksVariable);
        Assert.Equal(["10.20.0.0/16", "fd12:3456::/48", "192.168.5.7/32"], parsed.Select(n => n.ToString()));
        Assert.Empty(NetworkPolicy.ParseNetworks("  ", NetworkPolicy.PrivateNetworksVariable));
        Assert.Empty(NetworkPolicy.ParseNetworks(null, NetworkPolicy.PrivateNetworksVariable));

        var refused = Assert.Throws<SqlFlowException>(() => NetworkPolicy.ParseNetworks("10.20.0.0/16, vnet-a", NetworkPolicy.PrivateNetworksVariable));
        Assert.Equal(
            "SQLFLOW_ACQUIRE_PRIVATE_NETWORKS lists 'vnet-a', which is not a CIDR range such as 10.20.0.0/16 or fd12:3456::/48, nor an address.",
            refused.Message);
        Assert.Throws<SqlFlowException>(() => NetworkPolicy.ParseNetworks("10.20.0.0/40", NetworkPolicy.PrivateNetworksVariable));
    }

    [Fact]
    public void Policies_that_reach_the_same_addresses_are_equal()
    {
        var a = new NetworkPolicy { PrivateNetworks = NetworkPolicy.ParseNetworks("10.20.0.0/16", "test") };
        var b = new NetworkPolicy { PrivateNetworks = [IPNetwork.Parse("10.20.0.0/16")] };
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, b with { AllowLoopback = true });
        Assert.NotEqual(a, new NetworkPolicy { PrivateNetworks = [IPNetwork.Parse("10.21.0.0/16")] });
        Assert.Equal(new NetworkPolicy(), new NetworkPolicy { PrivateNetworks = NetworkPolicy.ParseNetworks(" ", "test") });
    }

    [Fact]
    public void A_name_connects_only_to_the_addresses_it_resolves_to_that_the_policy_reaches()
    {
        var addresses = HttpClientBuilder.Reachable(
            "api.example.com", [IPAddress.Parse("10.0.0.5"), IPAddress.Parse("20.50.1.1"), IPAddress.Parse("169.254.169.254")], new NetworkPolicy());
        Assert.Equal([IPAddress.Parse("20.50.1.1")], addresses);

        // A name resolving to a private address alone (DNS rebinding, a split-horizon name) is refused, naming each address.
        var refused = Assert.Throws<UrlRefusedException>(() => HttpClientBuilder.Reachable(
            "rebind.example.com", [IPAddress.Parse("169.254.169.254"), IPAddress.Parse("10.0.0.5")], new NetworkPolicy()));
        Assert.StartsWith("'rebind.example.com' resolves only to addresses a flow may not reach: 169.254.169.254 (a link-local address", refused.Message, StringComparison.Ordinal);
        Assert.Contains(
            "10.0.0.5 (a private address, which a flow reaches only when the deployment lists its range under SQLFLOW_ACQUIRE_PRIVATE_NETWORKS)",
            refused.Message, StringComparison.Ordinal);

        // The deployment lists the range, and the same name is reached.
        var listed = new NetworkPolicy { PrivateNetworks = NetworkPolicy.ParseNetworks("10.0.0.0/24", "test") };
        Assert.Equal([IPAddress.Parse("10.0.0.5")], HttpClientBuilder.Reachable("private-api.example.com", [IPAddress.Parse("10.0.0.5")], listed));
    }
}

/// <summary>The connections the hardened client opens: only to an address the policy reaches, whatever name led there.</summary>
public sealed class GuardedConnectionTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    public async Task A_connection_opens_only_to_an_address_the_policy_reaches(string host)
    {
        // The client alone, with no URL guard in front of it: a name is checked by what it resolves to as the connection opens.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var reliability = new AcquireReliability { TimeoutSeconds = 30 };

        using (var refusing = HttpClientBuilder.Build(reliability, new NetworkPolicy()))
        {
            var failure = await Assert.ThrowsAsync<HttpRequestException>(() => refusing.GetAsync(new Uri($"http://{host}:{port}/probe")));
            var refused = Assert.IsType<UrlRefusedException>(failure.InnerException);
            Assert.Contains("SQLFLOW_ACQUIRE_ALLOW_LOOPBACK", refused.Message, StringComparison.Ordinal);
            Assert.False(listener.Pending());
        }

        using var allowing = HttpClientBuilder.Build(reliability, new NetworkPolicy { AllowLoopback = true });
        var serve = LoopbackServer.ServeOnceAsync(listener, "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
        using var response = await allowing.GetAsync(new Uri($"http://{host}:{port}/probe"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", await response.Content.ReadAsStringAsync());
        Assert.Equal("GET /probe HTTP/1.1", await serve);
    }

    [Fact]
    public async Task The_client_follows_no_redirect_of_its_own()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = HttpClientBuilder.Build(new AcquireReliability { TimeoutSeconds = 30 }, new NetworkPolicy { AllowLoopback = true });

        var serve = LoopbackServer.ServeOnceAsync(
            listener, "HTTP/1.1 302 Found\r\nLocation: http://169.254.169.254/latest/meta-data\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        using var response = await client.GetAsync(new Uri($"http://127.0.0.1:{port}/start"));

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("GET /start HTTP/1.1", await serve);
    }
}

/// <summary>What the deployment agrees to through the process environment: TLS verification off, loopback, private ranges.</summary>
[Collection(ProcessEnvironmentTestGroup.Name)]
public sealed class ProcessEnvironmentTests
{
    [Fact]
    public void A_flow_that_turns_tls_verification_off_needs_the_deployment_to_allow_it()
    {
        var insecure = new AcquireReliability { VerifyTls = false };
        var original = Environment.GetEnvironmentVariable(HttpClientBuilder.AllowInsecureTlsVariable);
        try
        {
            Environment.SetEnvironmentVariable(HttpClientBuilder.AllowInsecureTlsVariable, null);
            var refused = Assert.Throws<SqlFlowException>(() => HttpClientBuilder.Build(insecure, new NetworkPolicy()));
            Assert.Contains("reliability.verifyTls: false", refused.Message, StringComparison.Ordinal);
            Assert.Contains("SQLFLOW_ACQUIRE_ALLOW_INSECURE_TLS=true", refused.Message, StringComparison.Ordinal);

            Environment.SetEnvironmentVariable(HttpClientBuilder.AllowInsecureTlsVariable, "yes");
            Assert.Throws<SqlFlowException>(() => HttpClientBuilder.Build(insecure, new NetworkPolicy()));

            // The deployment agrees, and the client is built.
            Environment.SetEnvironmentVariable(HttpClientBuilder.AllowInsecureTlsVariable, "TRUE");
            using var built = HttpClientBuilder.Build(insecure, new NetworkPolicy());
            Assert.NotNull(built);

            // A flow that verifies needs no switch at all.
            Environment.SetEnvironmentVariable(HttpClientBuilder.AllowInsecureTlsVariable, null);
            using var verifying = HttpClientBuilder.Build(new AcquireReliability(), new NetworkPolicy());
            Assert.NotNull(verifying);
        }
        finally
        {
            Environment.SetEnvironmentVariable(HttpClientBuilder.AllowInsecureTlsVariable, original);
        }
    }

    [Fact]
    public void The_policy_a_process_runs_under_comes_from_its_environment()
    {
        var loopback = Environment.GetEnvironmentVariable(NetworkPolicy.AllowLoopbackVariable);
        var networks = Environment.GetEnvironmentVariable(NetworkPolicy.PrivateNetworksVariable);
        try
        {
            Environment.SetEnvironmentVariable(NetworkPolicy.AllowLoopbackVariable, null);
            Environment.SetEnvironmentVariable(NetworkPolicy.PrivateNetworksVariable, null);
            Assert.Equal(new NetworkPolicy(), NetworkPolicy.FromEnvironment());

            Environment.SetEnvironmentVariable(NetworkPolicy.AllowLoopbackVariable, "true");
            Environment.SetEnvironmentVariable(NetworkPolicy.PrivateNetworksVariable, "10.20.0.0/16,fd12:3456::/48");
            var policy = NetworkPolicy.FromEnvironment();
            Assert.True(policy.AllowLoopback);
            Assert.Equal(["10.20.0.0/16", "fd12:3456::/48"], policy.PrivateNetworks.Select(n => n.ToString()));

            Environment.SetEnvironmentVariable(NetworkPolicy.PrivateNetworksVariable, "10.20.0.0/16,vnet-a");
            var refused = Assert.Throws<SqlFlowException>(() => NetworkPolicy.FromEnvironment());
            Assert.StartsWith("SQLFLOW_ACQUIRE_PRIVATE_NETWORKS lists 'vnet-a'", refused.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(NetworkPolicy.AllowLoopbackVariable, loopback);
            Environment.SetEnvironmentVariable(NetworkPolicy.PrivateNetworksVariable, networks);
        }
    }
}

/// <summary>The tests that change this process's environment, which run alone so no other test reads it meanwhile.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessEnvironmentTestGroup
{
    public const string Name = "Process environment";
}

/// <summary>
/// The URL guard and the redirects the executor follows itself: every hop checked against the guard, never from https to
/// http, and credentials kept to the host they were meant for.
/// </summary>
public sealed class RedirectGuardTests
{
    private static HttpExecutor Executor(StubHttpHandler handler, IReadOnlyList<string>? allowlist = null, int attempts = 1) => new(
        new HttpClient(handler, disposeHandler: false),
        new RetryPolicy(new AcquireRetry { MaxAttempts = attempts, BaseDelayMs = 1, MaxDelayMs = 2 }, TimeProvider.System),
        new RateLimiter(1000, TimeProvider.System),
        new UrlGuard(allowlist ?? []),
        maxResponseBytes: 1 << 20,
        TimeProvider.System);

    private static Func<HttpRequestMessage> Request(HttpMethod method, string url, string? body = null) => () =>
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "secret-token");
        request.Headers.TryAddWithoutValidation("X-Api-Key", "api-key");
        request.Headers.TryAddWithoutValidation("X-Tenant", "tenant-a");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        return request;
    };

    private static HttpResponseMessage Redirect(int status, string location)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    private static HttpResponseMessage Ok(string json = "{}")
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static StubHttpHandler At(StubHttpHandler handler, string host, HttpMethod method, string path, Func<HttpResponseMessage> respond)
        => handler.Route((request, _) =>
            request.RequestUri!.Host == host && request.Method == method && request.RequestUri.AbsolutePath == path ? respond() : null);

    [Fact]
    public void Names_and_addresses_that_mean_loopback_or_a_private_host_are_refused_unless_allowed()
    {
        var guard = new UrlGuard([]);
        Assert.Throws<UrlRefusedException>(() => guard.Check(new Uri("http://169.254.169.254/latest/meta-data")));
        Assert.Throws<UrlRefusedException>(() => guard.Check(new Uri("http://127.0.0.1/")));
        Assert.Throws<UrlRefusedException>(() => guard.Check(new Uri("http://10.1.2.3/")));
        Assert.Throws<UrlRefusedException>(() => guard.Check(new Uri("ftp://example.com/")));
        Assert.Throws<UrlRefusedException>(() => guard.Check(new Uri("/relative", UriKind.Relative)));
        Assert.Throws<UrlRefusedException>(() => guard.Check(new Uri("http://localhost:8080/x")));
        Assert.Throws<UrlRefusedException>(() => guard.Check(new Uri("http://api.localhost/x")));
        Assert.Throws<UrlRefusedException>(() => guard.Check(new Uri("http://[::1]/x")));
        Assert.Throws<UrlRefusedException>(() => guard.Check(new Uri("http://[::ffff:10.0.0.5]/x")));
        Assert.Throws<UrlRefusedException>(() => guard.Check(new Uri("http://[::ffff:169.254.169.254]/x")));
        Assert.Throws<UrlRefusedException>(() => guard.Check(new Uri("http://[fe80::1]/x")));
        guard.Check(new Uri("https://api.example.com/x"));

        var local = new UrlGuard([], new NetworkPolicy { AllowLoopback = true });
        local.Check(new Uri("http://localhost:5000/x"));
        local.Check(new Uri("http://[::1]:5000/x"));
        Assert.Throws<UrlRefusedException>(() => local.Check(new Uri("http://169.254.169.254/latest")));

        var vnet = new UrlGuard([], new NetworkPolicy { PrivateNetworks = NetworkPolicy.ParseNetworks("10.20.0.0/16", "test") });
        vnet.Check(new Uri("https://10.20.1.5/api/items"));
        Assert.Throws<UrlRefusedException>(() => vnet.Check(new Uri("https://10.21.0.1/")));
        Assert.Throws<UrlRefusedException>(() => vnet.Check(new Uri("http://169.254.169.254/latest")));

        // An API key sent as a query parameter sits in the query string, which no refusal repeats.
        var keyed = Assert.Throws<UrlRefusedException>(() => guard.Check(new Uri("http://10.0.0.9/items?api_key=SECRETKEY")));
        Assert.DoesNotContain("SECRETKEY", keyed.Message, StringComparison.Ordinal);
        Assert.Contains("a private address", keyed.Message, StringComparison.Ordinal);
        Assert.Contains("SQLFLOW_ACQUIRE_PRIVATE_NETWORKS", keyed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_allowlist_matches_a_suffix_and_an_exact_host()
    {
        var guard = new UrlGuard(["*.example.com", "api.acme.io"]);
        guard.Check(new Uri("https://data.example.com/x"));
        guard.Check(new Uri("https://example.com/x"));
        guard.Check(new Uri("https://api.acme.io/x"));
        var refused = Assert.Throws<UrlRefusedException>(() => guard.Check(new Uri("https://evil.test/x")));
        Assert.Contains("reliability.urlAllowlist", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://169.254.169.254/latest/meta-data", "a link-local address", null)]
    [InlineData("https://10.1.2.3/internal", "a private address", null)]
    [InlineData("https://[::ffff:10.1.2.3]/internal", "a private address", null)]
    [InlineData("https://localhost/admin", "a loopback address", null)]
    [InlineData("https://evil.example.org/x", "is not in the source url allowlist", "*.example.com")]
    [InlineData("http://a.example.com/plain", "a redirect from https to http is refused", null)]
    [InlineData("ftp://a.example.com/x", "only http and https are allowed", null)]
    public async Task A_redirect_the_guard_refuses_is_not_followed(string location, string reason, string? allowed)
    {
        var handler = new StubHttpHandler();
        At(handler, "a.example.com", HttpMethod.Get, "/start", () => Redirect(302, location));
        handler.Route((_, _) => Ok());

        var refused = await Assert.ThrowsAsync<UrlRefusedException>(
            () => Executor(handler, allowed is null ? null : [allowed], attempts: 3).SendAsync(Request(HttpMethod.Get, "https://a.example.com/start")));

        Assert.Contains(reason, refused.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task A_redirect_to_another_host_carries_no_credentials_or_flow_headers()
    {
        var handler = new StubHttpHandler();
        At(handler, "a.example.com", HttpMethod.Get, "/file", () => Redirect(302, "https://cdn.example.net/file"));
        At(handler, "cdn.example.net", HttpMethod.Get, "/file", () => Redirect(302, "/file-2"));
        At(handler, "cdn.example.net", HttpMethod.Get, "/file-2", () => Ok("""{"ok":true}"""));

        var result = await Executor(handler).SendAsync(Request(HttpMethod.Get, "https://a.example.com/file"));

        Assert.Equal("""{"ok":true}""", Encoding.UTF8.GetString(result.Body));
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal("Bearer secret-token", handler.Requests[0].Headers["Authorization"]);

        // Both hops on the other host, including the one that stays there, are built without what the first host was sent.
        foreach (var followed in handler.Requests.Skip(1))
        {
            Assert.False(followed.Headers.ContainsKey("Authorization"));
            Assert.False(followed.Headers.ContainsKey("X-Api-Key"));
            Assert.False(followed.Headers.ContainsKey("X-Tenant"));
            Assert.Equal("application/json", followed.Headers["Accept"]);
        }
    }

    [Fact]
    public async Task A_303_on_the_same_host_turns_a_post_into_a_get_and_keeps_the_credentials()
    {
        var handler = new StubHttpHandler();
        At(handler, "a.example.com", HttpMethod.Post, "/start", () => Redirect(303, "/next"));
        At(handler, "a.example.com", HttpMethod.Get, "/next", () => Ok("""{"ok":true}"""));

        var result = await Executor(handler).SendAsync(Request(HttpMethod.Post, "https://a.example.com/start", """{"a":1}"""));

        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal(2, handler.Requests.Count);
        var followed = handler.Requests[1];
        Assert.Equal("GET", followed.Method);
        Assert.Equal(string.Empty, followed.Body);
        Assert.Equal("Bearer secret-token", followed.Headers["Authorization"]);
        Assert.Equal("tenant-a", followed.Headers["X-Tenant"]);
    }

    [Fact]
    public async Task A_307_keeps_the_method_and_sends_the_body_again()
    {
        var handler = new StubHttpHandler();
        At(handler, "a.example.com", HttpMethod.Put, "/upload", () => Redirect(307, "https://a.example.com/upload-2"));
        At(handler, "a.example.com", HttpMethod.Put, "/upload-2", () => new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{}") });

        var result = await Executor(handler).SendAsync(Request(HttpMethod.Put, "https://a.example.com/upload", """{"rows":[1,2]}"""));

        Assert.Equal(HttpStatusCode.Created, result.Status);
        Assert.Equal("PUT", handler.Requests[1].Method);
        Assert.Equal("""{"rows":[1,2]}""", handler.Requests[1].Body);
    }

    [Fact]
    public async Task An_upgrade_to_https_on_the_same_host_keeps_the_credentials_and_a_relative_location_resolves_against_the_hop()
    {
        var handler = new StubHttpHandler();
        handler.Route((request, _) => request.RequestUri!.Scheme == "http" ? Redirect(301, "https://a.example.com/api/v1/items") : null);
        At(handler, "a.example.com", HttpMethod.Get, "/api/v1/items", () => Redirect(302, "../v2/items"));
        At(handler, "a.example.com", HttpMethod.Get, "/api/v2/items", () => Ok("[]"));

        await Executor(handler).SendAsync(Request(HttpMethod.Get, "http://a.example.com/api/v1/items"));

        Assert.Equal(
            ["http://a.example.com/api/v1/items", "https://a.example.com/api/v1/items", "https://a.example.com/api/v2/items"],
            handler.Requests.Select(r => r.Uri.ToString()));
        Assert.All(handler.Requests, r => Assert.Equal("Bearer secret-token", r.Headers["Authorization"]));
    }

    [Fact]
    public async Task Redirects_stop_after_five_hops()
    {
        var handler = new StubHttpHandler();
        At(handler, "a.example.com", HttpMethod.Get, "/loop", () => Redirect(302, "/loop?again=1"));

        var failure = await Assert.ThrowsAsync<SqlFlowException>(() => Executor(handler, attempts: 3).SendAsync(Request(HttpMethod.Get, "https://a.example.com/loop")));

        Assert.Equal("https://a.example.com/loop was redirected more than 5 times; the last redirect named https://a.example.com/loop.", failure.Message);
        Assert.Equal(HttpExecutor.MaxRedirects + 1, handler.Requests.Count);
    }

    [Fact]
    public async Task A_redirect_status_the_caller_takes_as_an_answer_is_returned_and_one_without_a_location_fails()
    {
        var handler = new StubHttpHandler();
        At(handler, "a.example.com", HttpMethod.Get, "/answered", () => Redirect(302, "https://169.254.169.254/"));
        At(handler, "a.example.com", HttpMethod.Get, "/odd", () => new HttpResponseMessage(HttpStatusCode.Redirect) { Content = new StringContent("moved") });

        var answered = await Executor(handler).SendAsync(Request(HttpMethod.Get, "https://a.example.com/answered"), new HashSet<int> { 302 });
        Assert.Equal(HttpStatusCode.Redirect, answered.Status);
        Assert.Single(handler.Requests);

        var failed = await Assert.ThrowsAsync<HttpStatusException>(() => Executor(handler).SendAsync(Request(HttpMethod.Get, "https://a.example.com/odd")));
        Assert.Equal(302, failed.StatusCode);
    }

    [Fact]
    public async Task A_connection_the_policy_refused_is_not_retried()
    {
        var handler = new StubHttpHandler();
        handler.Route((_, _) => throw new HttpRequestException(
            "connect failed", new UrlRefusedException("'rebind.example.com' resolves only to addresses a flow may not reach: 169.254.169.254 (a link-local address)")));

        var refused = await Assert.ThrowsAsync<UrlRefusedException>(() => Executor(handler, attempts: 4).SendAsync(Request(HttpMethod.Get, "https://rebind.example.com/x")));

        Assert.StartsWith("'rebind.example.com' resolves only to addresses", refused.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task A_transport_failure_that_is_no_refusal_is_still_retried()
    {
        var calls = 0;
        var handler = new StubHttpHandler();
        handler.Route((_, _) => Interlocked.Increment(ref calls) == 1 ? throw new HttpRequestException("connection reset") : Ok());

        var result = await Executor(handler, attempts: 3).SendAsync(Request(HttpMethod.Get, "https://a.example.com/x"));

        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal(2, handler.Requests.Count);
    }
}

/// <summary>
/// An acquisition run over the hardened client: the run's network policy reaches its client's connections and both of its
/// guards, so a flow pointed at this machine is refused unless the policy allows loopback.
/// </summary>
public sealed class AcquireNetworkPolicyTests
{
    [Fact]
    public async Task A_flow_reaches_a_loopback_service_only_when_its_policy_allows_loopback()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var landingDir = Path.Combine(Path.GetTempPath(), "sqlflow-acquire-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(landingDir);
        try
        {
            var flow = new AcquireFlow
            {
                Name = "Loopback_Flow",
                Items = [new AcquireItem
                {
                    Source = new AcquireSource
                    {
                        BaseUrl = $"http://127.0.0.1:{port}",
                        Request = new AcquireRequest { Path = "/orders" },
                        Reliability = new AcquireReliability { TimeoutSeconds = 30, Retry = new AcquireRetry { MaxAttempts = 1 } },
                    },
                    Landing = new AcquireLanding { Target = landingDir, PathTemplate = "orders" },
                }],
            };

            var refused = await Engine(new NetworkPolicy()).RunAsync(flow, Guid.NewGuid(), NullRunEventSink.Instance, null, CancellationToken.None);
            Assert.False(refused.Success);
            Assert.Contains("SQLFLOW_ACQUIRE_ALLOW_LOOPBACK", refused.Error, StringComparison.Ordinal);
            Assert.False(listener.Pending());

            var serve = LoopbackServer.ServeOnceAsync(
                listener, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 10\r\nConnection: close\r\n\r\n[{\"id\":1}]");
            var allowed = await Engine(new NetworkPolicy { AllowLoopback = true })
                .RunAsync(flow, Guid.NewGuid(), NullRunEventSink.Instance, null, CancellationToken.None);
            Assert.True(allowed.Success, allowed.Error);
            Assert.Equal("GET /orders HTTP/1.1", await serve);
            Assert.Equal("[{\"id\":1}]", await File.ReadAllTextAsync(TestEngine.LandedFiles(landingDir).Single()));
        }
        finally
        {
            Directory.Delete(landingDir, recursive: true);
        }
    }

    /// <summary>The engine with the hardened client (no injected factory) over <paramref name="network"/>.</summary>
    private static AcquireEngine Engine(NetworkPolicy network)
    {
        var secrets = new FakeSecrets();
        return new AcquireEngine(
            new CompositeRawLandingStore([new LocalRawLandingStore()]), new AuthResolver(secrets), secrets, [new HttpTransport()],
            TimeProvider.System, httpClientFactory: null, watermarkProbe: null, network: network);
    }
}

/// <summary>A one-request HTTP server on a loopback listener.</summary>
internal static class LoopbackServer
{
    /// <summary>Answers one request with <paramref name="answer"/> and returns its request line.</summary>
    public static async Task<string> ServeOnceAsync(TcpListener listener, string answer)
    {
        using var client = await listener.AcceptTcpClientAsync();
        await using var stream = client.GetStream();
        var received = new StringBuilder();
        var buffer = new byte[1024];
        while (!received.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0)
            {
                break;
            }

            received.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        await stream.WriteAsync(Encoding.ASCII.GetBytes(answer));
        await stream.FlushAsync();
        return received.ToString().Split("\r\n")[0];
    }
}
