namespace SqlFlow.Acquire.Runtime;

/// <summary>Redacts sensitive HTTP header values so credentials never reach a header sidecar, the debugger, or a
/// log. Matches the common auth/cookie headers and any <c>x-api-*</c> header.</summary>
public static class HeaderRedaction
{
    private static readonly HashSet<string> Sensitive = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization", "cookie", "set-cookie", "proxy-authorization", "x-api-key", "x-auth-token",
    };

    public static bool IsSensitive(string name)
        => Sensitive.Contains(name) || name.StartsWith("x-api-", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyDictionary<string, string> Redact(IReadOnlyDictionary<string, string> headers)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
        {
            result[name] = IsSensitive(name) ? "***" : value;
        }

        return result;
    }

    /// <summary>
    /// A URL as a message or a log line names it: its scheme, host, port and path, without the user info, query string and
    /// fragment, where a signed URL, an API key sent as a query parameter or a URL with a password carries its credential.
    /// A relative URL keeps what comes before its query.
    /// </summary>
    public static string DescribeUrl(Uri? url)
    {
        if (url is null)
        {
            return string.Empty;
        }

        // A scheme whose parser knows no query (ftp, say) keeps '?...' in the path, escaped, so the path is cut there too.
        return url.IsAbsoluteUri
            ? Unqueried(url.GetComponents(UriComponents.Scheme | UriComponents.Host | UriComponents.Port | UriComponents.Path, UriFormat.UriEscaped))
            : Unqueried(url.OriginalString);
    }

    /// <summary>What comes before a query or a fragment, written as is or escaped (<c>%3F</c>, <c>%23</c>).</summary>
    private static string Unqueried(string text)
    {
        var end = text.IndexOfAny(['?', '#']);
        foreach (var escaped in (ReadOnlySpan<string>)["%3F", "%23"])
        {
            var at = text.IndexOf(escaped, StringComparison.OrdinalIgnoreCase);
            if (at >= 0 && (end < 0 || at < end))
            {
                end = at;
            }
        }

        return end < 0 ? text : text[..end];
    }
}
