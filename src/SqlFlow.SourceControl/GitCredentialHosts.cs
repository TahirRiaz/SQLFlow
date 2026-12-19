using SqlFlow.Core;
using SqlFlow.SourceControl.GitHub;

namespace SqlFlow.SourceControl;

/// <summary>A git credential refused for the remote it would have been sent to; the message names the host, the setting and how to allow it.</summary>
public sealed class GitCredentialHostException : SqlFlowException
{
    public GitCredentialHostException(string message)
        : base(message)
    {
    }

    public GitCredentialHostException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The git hosts a credential may be sent to. A credential (a source's token reference, a GitHub App installation token,
/// the host's <c>SQLFLOW_GIT_TOKEN</c>) goes to a remote over https alone, and only to a host this list holds: the web
/// host of the GitHub the host's App talks to (<c>github.com</c>, or the GitHub Enterprise host
/// <c>SQLFLOW_GITHUB_APP_API_URL</c> names), and every host <c>SQLFLOW_GIT_CREDENTIAL_HOSTS</c> lists, so a remote
/// someone registers on a host of their own never receives a secret meant for another. Read from the host's environment
/// the way <see cref="GitHubAppEnvironment"/> reads the App, so the control plane and every node decide alike.
/// </summary>
public sealed class GitCredentialHosts
{
    /// <summary>The git hosts, besides the GitHub App's, a credential may be sent to: host names separated by commas,
    /// semicolons or white space (<c>bitbucket.org, git.example.com</c>).</summary>
    public const string Variable = "SQLFLOW_GIT_CREDENTIAL_HOSTS";

    private readonly HashSet<string> _hosts;

    private GitCredentialHosts(string appHost, IReadOnlyList<string> listed)
    {
        AppHost = appHost;
        Listed = listed;
        _hosts = new HashSet<string>(listed, StringComparer.OrdinalIgnoreCase) { appHost };
    }

    /// <summary>The web host of the GitHub the host's App talks to, which always may receive a credential.</summary>
    public string AppHost { get; }

    /// <summary>The hosts <see cref="Variable"/> lists, in its order, lower-cased; empty when it is unset.</summary>
    public IReadOnlyList<string> Listed { get; }

    /// <summary>Every host a credential may be sent to: the App's, then the listed ones.</summary>
    public IReadOnlyList<string> Hosts => [AppHost, .. Listed.Where(host => !string.Equals(host, AppHost, StringComparison.OrdinalIgnoreCase))];

    /// <summary>Reads the process environment; see <see cref="Read(Func{string, string?})"/>.</summary>
    public static GitCredentialHosts Read() => Read(Environment.GetEnvironmentVariable);

    /// <summary>
    /// Reads the hosts the variables <paramref name="environment"/> answers allow: the GitHub App's web host (from
    /// <see cref="GitHubAppEnvironment.ApiUrlVariable"/>, <c>github.com</c> when unset) and those
    /// <see cref="Variable"/> lists.
    /// </summary>
    /// <exception cref="GitHubAppException">The App's API URL is not an https API root, naming the variable.</exception>
    /// <exception cref="GitCredentialHostException">A listed entry is not a host name, naming it and the variable.</exception>
    public static GitCredentialHosts Read(Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);

        var apiUrl = environment(GitHubAppEnvironment.ApiUrlVariable);
        var apiRoot = string.IsNullOrWhiteSpace(apiUrl)
            ? GitHubAppEnvironment.DefaultApiRoot
            : GitHubAppEnvironment.ParseApiRoot(apiUrl, GitHubAppEnvironment.ApiUrlVariable);

        var listed = new List<string>();
        foreach (var entry in (environment(Variable) ?? string.Empty).Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (Uri.CheckHostName(entry) is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            {
                throw new GitCredentialHostException(
                    $"{Variable} lists '{entry}', which is not a host name; list the host alone (like bitbucket.org), without a scheme, a port or a path.");
            }

            var host = entry.ToLowerInvariant();
            if (!listed.Contains(host, StringComparer.Ordinal))
            {
                listed.Add(host);
            }
        }

        return new GitCredentialHosts(GitHubAppSettings.WebHostOf(apiRoot).ToLowerInvariant(), listed);
    }

    /// <summary>Whether a credential may be sent to <paramref name="host"/>: a listed host, or the App's (its <c>www.</c> name too).</summary>
    public bool Allows(string? host)
        => !string.IsNullOrWhiteSpace(host)
           && (_hosts.Contains(host) || string.Equals(host, "www." + AppHost, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Why <paramref name="credential"/> may not be sent to the git remote <paramref name="remoteUrl"/>, or null when it
    /// may: a remote that is a local folder (or none) receives nothing, and a network remote must be https and on a host
    /// this list allows. The answer names the host, the setting and how to allow it, never the credential's value.
    /// </summary>
    /// <param name="remoteUrl">The remote as the source names it.</param>
    /// <param name="credential">What would be sent, in words (<c>the token the source's reference ${keyvault:v/s} names</c>).</param>
    public string? Refusal(string? remoteUrl, string credential)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credential);
        if (Remote(remoteUrl) is not { } remote)
        {
            return null;
        }

        if (!string.Equals(remote.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return $"{credential} is not sent to '{remote.Display}': a git credential travels over https alone, and this remote is {remote.Scheme}. "
                + "Name the remote's https URL, or leave the credential out for a public remote.";
        }

        return Allows(remote.Host)
            ? null
            : $"{credential} is not sent to {remote.Host}: a git credential goes only to a host {Variable} allows "
                + $"({string.Join(", ", Hosts)}). To read this remote with a credential, add {remote.Host} to {Variable} on the "
                + "control plane and on every node; otherwise leave the credential out, which reads a public remote.";
    }

    /// <summary>
    /// Why a GitHub App's signed token may not be sent to the GitHub API at <paramref name="apiRoot"/> (where a
    /// <c>${githubapp:...}</c> reference's <c>api=</c> points) to mint an installation token, or null when it may: the
    /// signed token lets whoever holds it mint tokens as the App, so it goes only to the API of a GitHub whose host this
    /// list allows.
    /// </summary>
    public string? ApiRefusal(string apiRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiRoot);
        var host = GitHubAppSettings.WebHostOf(apiRoot);
        return Allows(host)
            ? null
            : $"the GitHub App's signed token is not sent to the GitHub API at {apiRoot}: {host} is not a host {Variable} allows "
                + $"({string.Join(", ", Hosts)}). To mint the App's tokens on that GitHub, add {host} to {Variable} on the control "
                + "plane and on every node.";
    }

    /// <summary>
    /// The scheme and host of a network remote (an absolute URL that is not a file, or git's <c>user@host:path</c>
    /// form), and how it is named in a message (without user info, query or fragment); null for a local folder or none.
    /// </summary>
    private static (string Scheme, string Host, string Display)? Remote(string? remoteUrl)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl))
        {
            return null;
        }

        var trimmed = remoteUrl.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return uri.IsFile || uri.IsUnc
                ? null
                : (uri.Scheme.ToLowerInvariant(), uri.Host.ToLowerInvariant(),
                    uri.GetComponents(UriComponents.Scheme | UriComponents.Host | UriComponents.Port | UriComponents.Path, UriFormat.UriEscaped));
        }

        // git's scp-like form, user@host:path, is ssh: a network remote whose host is between '@' and ':'.
        var at = trimmed.IndexOf('@', StringComparison.Ordinal);
        var colon = trimmed.IndexOf(':', StringComparison.Ordinal);
        if (at > 0 && colon > at + 1 && trimmed.IndexOfAny(['/', '\\'], 0, at) < 0)
        {
            var host = trimmed[(at + 1)..colon].ToLowerInvariant();
            return ("ssh", host, $"{host}:{trimmed[(colon + 1)..]}");
        }

        return null;
    }
}
