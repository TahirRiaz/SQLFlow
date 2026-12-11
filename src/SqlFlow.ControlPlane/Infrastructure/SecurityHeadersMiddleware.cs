using Microsoft.Net.Http.Headers;

namespace SqlFlow.ControlPlane.Infrastructure;

/// <summary>
/// Sends a browser's hardening headers on every response the control plane gives, errors included:
/// <list type="bullet">
/// <item><c>X-Content-Type-Options: nosniff</c>, so an answer is read as the type it says it is;</item>
/// <item><c>Referrer-Policy: no-referrer</c>, so no address of the API travels on in a referrer;</item>
/// <item><c>X-Frame-Options: DENY</c>, and a <c>Content-Security-Policy</c> of <see cref="ApiContentSecurityPolicy"/>
/// for an answer that names none of its own: an API answer loads nothing and is framed by nothing (the one HTML page the
/// control plane serves, <c>/device</c>, sends its own);</item>
/// <item><c>Strict-Transport-Security</c> when the request came over https, or was forwarded as https by an ingress
/// that ends TLS (<c>X-Forwarded-Proto</c>): a browser ignores the header over plain http, so it is not sent there.</item>
/// </list>
/// The headers are written as the response starts, so an answer the exception handler rewrites carries them too.
/// </summary>
public sealed class SecurityHeadersMiddleware
{
    /// <summary>The policy an answer that names none of its own is sent with: it loads nothing and no page frames it.</summary>
    public const string ApiContentSecurityPolicy = "frame-ancestors 'none'; default-src 'none'";

    /// <summary>How long a browser keeps to https for the control plane's host and its subdomains: a year.</summary>
    public const string StrictTransportSecurity = "max-age=31536000; includeSubDomains";

    private readonly RequestDelegate _next;

    public SecurityHeadersMiddleware(RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(next);
        _next = next;
    }

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.OnStarting(static state =>
        {
            Apply((HttpContext)state);
            return Task.CompletedTask;
        }, context);
        return _next(context);
    }

    /// <summary>Writes the headers onto <paramref name="context"/>'s response, keeping a policy the endpoint set itself.</summary>
    internal static void Apply(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XFrameOptions = "DENY";
        if (!headers.ContainsKey(HeaderNames.ContentSecurityPolicy))
        {
            headers.ContentSecurityPolicy = ApiContentSecurityPolicy;
        }

        if (CameOverHttps(context.Request))
        {
            headers.StrictTransportSecurity = StrictTransportSecurity;
        }
    }

    /// <summary>
    /// Whether the request came over https: on this connection, or as the first (the client's) protocol an ingress that
    /// ends TLS forwarded. A forged header earns its sender a header their browser ignores over http, and nothing else.
    /// </summary>
    private static bool CameOverHttps(HttpRequest request)
    {
        if (request.IsHttps)
        {
            return true;
        }

        var forwarded = request.Headers["X-Forwarded-Proto"].ToString();
        var comma = forwarded.IndexOf(',', StringComparison.Ordinal);
        var first = (comma < 0 ? forwarded : forwarded[..comma]).Trim();
        return string.Equals(first, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }
}
