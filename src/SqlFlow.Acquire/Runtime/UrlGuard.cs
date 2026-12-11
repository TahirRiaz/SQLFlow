using System.Net;
using SqlFlow.Core;

namespace SqlFlow.Acquire.Runtime;

/// <summary>
/// A request the URL guard refused: its scheme, its host, or the address it would connect to is not one a flow may reach.
/// No retry changes the verdict, so the executor never repeats a refused request.
/// </summary>
public sealed class UrlRefusedException : SqlFlowException
{
    public UrlRefusedException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// SSRF guard for outbound requests. A URL must be <c>http</c>/<c>https</c> with a host; an address written as the host
/// must be one the <see cref="NetworkPolicy"/> reaches (never link-local, metadata or platform addresses; loopback and
/// private ranges only when allowed); a name that means loopback everywhere (<c>localhost</c>) is refused unless loopback
/// is allowed; and when an allowlist is configured the host must match it (<c>*.suffix</c> matches the bare domain and any
/// subdomain, anything else is an exact host match). The addresses a host name resolves to are checked against the same
/// policy when the connection opens (<see cref="HttpClientBuilder"/>), and a redirect is followed only to a URL this guard
/// lets through, never from https to http (<see cref="HttpExecutor"/>).
/// </summary>
public sealed class UrlGuard
{
    private readonly IReadOnlyList<string> _allowlist;

    /// <summary>A guard over the strict policy: public addresses only.</summary>
    public UrlGuard(IReadOnlyList<string> allowlist)
        : this(allowlist, new NetworkPolicy())
    {
    }

    /// <param name="allowlist">The hosts requests may name; empty lets any host through that <paramref name="network"/> reaches.</param>
    /// <param name="network">The addresses requests may reach.</param>
    public UrlGuard(IReadOnlyList<string> allowlist, NetworkPolicy network)
    {
        ArgumentNullException.ThrowIfNull(allowlist);
        ArgumentNullException.ThrowIfNull(network);
        _allowlist = allowlist;
        Network = network;
    }

    /// <summary>The addresses the guard lets requests reach.</summary>
    public NetworkPolicy Network { get; }

    public void Check(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);

        if (!url.IsAbsoluteUri || url.Scheme is not ("http" or "https"))
        {
            throw new UrlRefusedException(
                $"URL '{HeaderRedaction.DescribeUrl(url)}' uses scheme '{(url.IsAbsoluteUri ? url.Scheme : "(none)")}'; only http and https are allowed.");
        }

        var host = url.Host;
        if (string.IsNullOrEmpty(host))
        {
            throw new UrlRefusedException($"URL '{HeaderRedaction.DescribeUrl(url)}' has no host.");
        }

        // A name that means loopback everywhere is refused here, before anything resolves it.
        if (!Network.AllowLoopback
            && (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)))
        {
            throw new UrlRefusedException(
                $"URL '{HeaderRedaction.DescribeUrl(url)}' targets '{host}', a loopback address, which only a process with {NetworkPolicy.AllowLoopbackVariable}=true reaches.");
        }

        if (IPAddress.TryParse(url.IdnHost.Trim('[', ']'), out var ip) && Network.Refusal(ip) is { } refusal)
        {
            throw new UrlRefusedException($"URL '{HeaderRedaction.DescribeUrl(url)}' targets {ip}, {refusal}.");
        }

        if (_allowlist.Count > 0 && !IsAllowed(host))
        {
            throw new UrlRefusedException(
                $"Host '{host}' is not in the source url allowlist ({string.Join(", ", _allowlist)}). " +
                "Add it to reliability.urlAllowlist to permit the request.");
        }
    }

    /// <summary>
    /// Checks a redirect from <paramref name="from"/> to <paramref name="to"/>: the target passes <see cref="Check"/>, and a
    /// redirect never leaves https for http.
    /// </summary>
    public void CheckRedirect(Uri from, Uri to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (from.IsAbsoluteUri && from.Scheme == Uri.UriSchemeHttps && to.IsAbsoluteUri && to.Scheme == Uri.UriSchemeHttp)
        {
            throw new UrlRefusedException(
                $"{HeaderRedaction.DescribeUrl(from)} redirected to {HeaderRedaction.DescribeUrl(to)}; a redirect from https to http is refused.");
        }

        Check(to);
    }

    private bool IsAllowed(string host)
    {
        foreach (var pattern in _allowlist)
        {
            if (pattern.StartsWith("*.", StringComparison.Ordinal))
            {
                var suffix = pattern[2..];
                if (host.Equals(suffix, StringComparison.OrdinalIgnoreCase)
                    || host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (host.Equals(pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
