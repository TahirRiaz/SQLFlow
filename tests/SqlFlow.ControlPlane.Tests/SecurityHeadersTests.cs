using System.Net;
using System.Security.Cryptography;
using System.Text;
using SqlFlow.ControlPlane.Infrastructure;
using SqlFlow.ControlPlane.Security;
using Xunit;

namespace SqlFlow.ControlPlane.Tests;

/// <summary>
/// The browser hardening headers every answer of the control plane carries, through its real pipeline: an API answer
/// (a success and a refusal alike) is not sniffed, sends no referrer, is framed by nothing and loads nothing, and asks a
/// browser to keep to https when it came over https or an ingress forwarded it so; the device approval page, the one HTML
/// page, runs exactly its own inline style and script.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SecurityHeadersTests : IClassFixture<ControlPlaneAppFactory>
{
    private readonly ControlPlaneAppFactory _factory;

    public SecurityHeadersTests(ControlPlaneAppFactory factory)
        => _factory = factory ?? throw new ArgumentNullException(nameof(factory));

    [Theory]
    [InlineData("/health/live", HttpStatusCode.OK)]
    [InlineData("/api/v1/pipelines", HttpStatusCode.Unauthorized)]
    [InlineData("/api/v1/no-such-route", HttpStatusCode.NotFound)]
    public async Task An_api_answer_carries_the_hardening_headers_and_no_transport_security_over_http(string path, HttpStatusCode status)
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative));

        Assert.Equal(status, response.StatusCode);
        Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));
        Assert.Equal("no-referrer", Header(response, "Referrer-Policy"));
        Assert.Equal("DENY", Header(response, "X-Frame-Options"));
        Assert.Equal("frame-ancestors 'none'; default-src 'none'", Header(response, "Content-Security-Policy"));
        Assert.Null(Header(response, "Strict-Transport-Security"));
    }

    [Fact]
    public async Task An_answer_over_https_or_forwarded_as_https_asks_the_browser_to_keep_to_https()
    {
        using var direct = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var over = await direct.GetAsync(new Uri("/health/live", UriKind.Relative));

        using var client = _factory.CreateClient();
        using var forwarded = new HttpRequestMessage(HttpMethod.Get, new Uri("/health/live", UriKind.Relative));
        forwarded.Headers.Add("X-Forwarded-Proto", "https, http");
        using var behindIngress = await client.SendAsync(forwarded);

        Assert.Equal(SecurityHeadersMiddleware.StrictTransportSecurity, Header(over, "Strict-Transport-Security"));
        Assert.Equal("max-age=31536000; includeSubDomains", Header(behindIngress, "Strict-Transport-Security"));
    }

    [Fact]
    public async Task The_device_page_runs_exactly_its_own_inline_style_and_script()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/device", UriKind.Relative));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var html = await response.Content.ReadAsStringAsync();
        var policy = Header(response, "Content-Security-Policy");
        Assert.Equal(
            $"default-src 'none'; style-src 'sha256-{Sha256(Between(html, "<style>", "</style>"))}'; "
            + $"script-src 'sha256-{Sha256(Between(html, "<script>", "</script>"))}'; "
            + "connect-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'",
            policy);
        Assert.DoesNotContain("unsafe-inline", policy, StringComparison.Ordinal);
        Assert.Equal(DeviceApprovalPage.ContentSecurityPolicy, policy);
        Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));
        Assert.Equal("DENY", Header(response, "X-Frame-Options"));
        Assert.Equal("no-referrer", Header(response, "Referrer-Policy"));

        // One inline style and one inline script, and no inline handler or style attribute the hashes would not allow.
        Assert.Single(html.Split("<style>")[1..]);
        Assert.Single(html.Split("<script>")[1..]);
        Assert.DoesNotContain(" style=\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain(" onclick=", html, StringComparison.OrdinalIgnoreCase);
    }

    private static string? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values)
            ? string.Join(", ", values)
            : null;

    private static string Between(string text, string open, string close)
    {
        var start = text.IndexOf(open, StringComparison.Ordinal) + open.Length;
        return text[start..text.IndexOf(close, start, StringComparison.Ordinal)];
    }

    private static string Sha256(string text) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
