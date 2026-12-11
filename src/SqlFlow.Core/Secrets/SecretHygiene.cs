namespace SqlFlow.Core.Secrets;

/// <summary>
/// The tool-boundary guard against the accident every enterprise eventually has: a real credential pasted
/// into a flow document that lives under source control. A connection value in YAML is fine when it is a
/// reference (<c>${env:...}</c>, <c>${keyvault:...}</c>, <c>@alias</c>) or a passwordless string (Integrated
/// Security, Active Directory Default); it is a finding when it embeds a secret-bearing keyword. The CLI
/// warns on validate AND run, so the mistake surfaces on the first local check, before the commit.
/// </summary>
public static partial class SecretHygiene
{
    /// <summary>The secret-bearing keywords of the supported providers' connection strings (SQL Server,
    /// MySQL, PostgreSQL), compared without case.</summary>
    private static readonly string[] SecretKeywords =
    [
        "password=", "pwd=", "client secret=", "clientsecret=", "secret=", "accesskey=", "access key=", "sharedaccesskey=",
    ];

    /// <summary>True when <paramref name="reference"/> is a literal that embeds a credential: not a
    /// <c>${...}</c> reference, not an <c>@alias</c>, and carrying a secret-bearing keyword.</summary>
    public static bool LooksLikeEmbeddedSecret(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return false;
        }

        var trimmed = reference.Trim();
        if (trimmed.StartsWith("${", StringComparison.Ordinal) || trimmed.StartsWith('@'))
        {
            return false;
        }

        return SecretKeywords.Any(keyword => trimmed.Contains(keyword, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Scrubs credential-bearing fragments from a message that may quote external input (an exception wrapping a
    /// connection string, a git host's or an HTTP service's answer) and from a document stored where a credential must
    /// not rest (a flow's YAML, a module's SQL, a definition's JSON). Each becomes [redacted]:
    /// <list type="bullet">
    /// <item>a connection string's secret keyword's value, up to the next <c>;</c> or the end of its line;</item>
    /// <item>a GitHub token (a personal access token, an OAuth or App installation token), whose shape GitHub fixes;</item>
    /// <item>the credentials <see cref="RedactCredentials"/> finds in a <see cref="RedactionScope.Document"/>: an
    /// Authorization header's credential, a token-like bearer value, a URL's user info, a signed URL's signature and
    /// signer, and a JSON field named as a secret.</item>
    /// </list>
    /// A <c>${...}</c> reference outside a connection string's keyword is kept: it names a secret and is not one.
    /// Applied wherever third-party error text reaches a report or log, and before a document is stored or hashed.
    /// </summary>
    public static string RedactedMessage(string message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var result = GitHubToken().Replace(message, Marker);
        foreach (var keyword in SecretKeywords)
        {
            var searchFrom = 0;
            int index;
            while (searchFrom < result.Length
                   && (index = result.IndexOf(keyword, searchFrom, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                // A value ends at the next setting or at the end of its line: a multi-line text (a document, a stack, a
                // log) with a keyword and no ';' after it keeps every line after the keyword's own.
                var valueStart = index + keyword.Length;
                var valueEnd = result.IndexOfAny(ValueEnds, valueStart);
                if (valueEnd < 0)
                {
                    valueEnd = result.Length;
                }

                result = result[..valueStart] + Marker + result[valueEnd..];
                searchFrom = valueStart + Marker.Length;
            }
        }

        return RedactCredentials(result, Marker, RedactionScope.Document);
    }

    /// <summary>What a redacted value is replaced with in a message or a document.</summary>
    private const string Marker = "[redacted]";

    /// <summary>Where a connection string's secret keyword's value ends: its next setting, or the end of its line.</summary>
    private static readonly char[] ValueEnds = [';', '\r', '\n'];

    /// <summary>The endings of a name that holds a key granting access by itself (an API key, a storage account key).</summary>
    private static readonly string[] SecretKeyEndings =
    [
        "apikey", "subscriptionkey", "accountkey", "accesskey", "secretkey", "privatekey", "signingkey", "masterkey",
    ];

    /// <summary>
    /// The endings of a query parameter a signed URL names its signer with (S3's <c>X-Amz-Credential</c> and
    /// <c>AWSAccessKeyId</c>, Google Cloud Storage's <c>X-Goog-Credential</c> and <c>GoogleAccessId</c>): not a secret on
    /// its own, but no message needs it, so it is redacted with the signature beside it.
    /// </summary>
    private static readonly string[] SignerEndings = ["credential", "credentials", "accesskeyid", "googleaccessid"];

    /// <summary>The parameters of an Azure shared access signature that are redacted with its <c>sig</c>.</summary>
    private static readonly HashSet<string> SharedAccessParameters = new(StringComparer.OrdinalIgnoreCase) { "sv", "se", "sp", "sr" };

    /// <summary>
    /// Whether a field, parameter or header named <paramref name="name"/> holds a secret: a value that grants access by
    /// itself. Compared on the name's letters and digits alone, without case, so <c>client_secret</c>, <c>clientSecret</c>
    /// and <c>Client-Secret</c> are one name: a password, a secret, a token (<c>refresh_token</c>, <c>x-amz-security-token</c>),
    /// an assertion, a signature, an authorization or cookie, or a key such as an API or storage account key. An identifier
    /// (<c>client_id</c>, <c>username</c>) or a setting (<c>scope</c>, <c>token_type</c>) is not one.
    /// </summary>
    public static bool IsSecretName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var bare = Bare(name);
        return bare.Length > 0
            && (bare.Contains("secret", StringComparison.Ordinal)
                || bare.Contains("password", StringComparison.Ordinal)
                || bare.Contains("passwd", StringComparison.Ordinal)
                || bare is "pwd" or "sig" or "cookie" or "setcookie"
                || bare.EndsWith("token", StringComparison.Ordinal)
                || bare.EndsWith("assertion", StringComparison.Ordinal)
                || bare.EndsWith("signature", StringComparison.Ordinal)
                || bare.EndsWith("authorization", StringComparison.Ordinal)
                || SecretKeyEndings.Any(ending => bare.EndsWith(ending, StringComparison.Ordinal)));
    }

    /// <summary>
    /// Whether a query parameter, a <c>name=value</c> pair or a JSON field named <paramref name="name"/> is redacted: a
    /// name holding a secret (<see cref="IsSecretName"/>), a parameter of an Azure shared access signature redacted with
    /// its <c>sig</c> (<c>sv</c>, <c>se</c>, <c>sp</c>, <c>sr</c>), or the signer a signed URL names (<c>X-Amz-Credential</c>,
    /// <c>AWSAccessKeyId</c>, <c>X-Goog-Credential</c>, <c>GoogleAccessId</c>).
    /// </summary>
    public static bool IsCredentialParameter(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (IsSecretName(name) || SharedAccessParameters.Contains(name))
        {
            return true;
        }

        var bare = Bare(name);
        return SignerEndings.Any(ending => bare.EndsWith(ending, StringComparison.Ordinal));
    }

    /// <summary>
    /// Replaces with <paramref name="marker"/> the credentials a text quotes beyond a connection string's keywords:
    /// <list type="bullet">
    /// <item>the credential of an Authorization or Proxy-Authorization header quoted with its scheme (Basic, Bearer, Digest,
    /// Negotiate, NTLM, SharedKey, SharedAccessSignature, token);</item>
    /// <item>a bearer value that looks like a token (eight characters or more with a digit or one of <c>. _ ~ + / =</c>,
    /// or twenty or more), so prose such as "the Bearer scheme" keeps its words;</item>
    /// <item>the user name and password of a URL (<c>https://user:password@host</c>);</item>
    /// <item>the value of a <c>name=value</c> pair named as a credential (<see cref="IsCredentialParameter"/>): a signed
    /// URL's signature and signer (Azure's <c>sig</c>, <c>sv</c>, <c>se</c>, <c>sp</c>, <c>sr</c>; S3's <c>X-Amz-Signature</c>,
    /// <c>X-Amz-Credential</c>, <c>X-Amz-Security-Token</c>; Google Cloud Storage's <c>X-Goog-Signature</c> and
    /// <c>X-Goog-Credential</c>), an API key, a token;</item>
    /// <item>the text value of a JSON field named as a credential.</item>
    /// </list>
    /// <paramref name="scope"/> says what the text is and so how widely it is read (<see cref="RedactionScope"/>).
    /// </summary>
    public static string RedactCredentials(string text, string marker, RedactionScope scope)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(marker);
        var keepReferences = scope == RedactionScope.Document;

        var result = AuthorizationScheme().Replace(text, match =>
            keepReferences && IsReference(match.Groups["value"].Value) ? match.Value : match.Groups["lead"].Value + marker);
        result = Bearer().Replace(result, match =>
            IsTokenLike(match.Groups["value"].Value) ? match.Groups["lead"].Value + marker : match.Value);
        result = UserInfo().Replace(result, match =>
            keepReferences && match.Value.Contains("${", StringComparison.Ordinal) ? match.Value : match.Groups["scheme"].Value + marker + "@");
        result = NamedValue().Replace(result, match =>
            RedactsPair(match, scope) ? match.Groups["lead"].Value + match.Groups["name"].Value + "=" + marker : match.Value);
        return JsonField().Replace(result, match =>
            IsCredentialParameter(match.Groups["name"].Value)
            && !(keepReferences && (match.Groups["value"].Length == 0 || IsReference(match.Groups["value"].Value)))
                ? $"\"{match.Groups["name"].Value}\":\"{marker}\""
                : match.Value);
    }

    /// <summary>
    /// Whether a <c>name=value</c> pair is redacted. In a message every pair named as a credential is. In a document a
    /// pair is read as a credential only where it stands in a query string or a form (after <c>?</c> or <c>&amp;</c>), or
    /// where its name is a cloud signing parameter no code names otherwise, and its value is no reference or variable
    /// (<c>${...}</c>, <c>@name</c>, <c>$name</c>), so a statement comparing a column named like a secret keeps its text.
    /// </summary>
    private static bool RedactsPair(System.Text.RegularExpressions.Match match, RedactionScope scope)
    {
        var name = match.Groups["name"].Value;
        if (!IsCredentialParameter(name))
        {
            return false;
        }

        if (scope == RedactionScope.Message)
        {
            return true;
        }

        var value = match.Groups["value"].Value;
        if (IsReference(value) || value[0] is '@' or '$' || value == Marker)
        {
            return false;
        }

        return match.Groups["lead"].Length > 0 || IsCloudSigningParameter(name);
    }

    /// <summary>A signed URL's own parameter, named so by its cloud alone: <c>X-Amz-*</c> or <c>X-Goog-*</c>, <c>AWSAccessKeyId</c>, <c>GoogleAccessId</c>.</summary>
    private static bool IsCloudSigningParameter(string name)
    {
        var bare = Bare(name);
        return bare.StartsWith("xamz", StringComparison.Ordinal)
               || bare.StartsWith("xgoog", StringComparison.Ordinal)
               || bare is "awsaccesskeyid" or "googleaccessid";
    }

    /// <summary>A <c>${scheme:locator}</c> reference: it names a secret and is not one.</summary>
    private static bool IsReference(string value) => value.StartsWith("${", StringComparison.Ordinal);

    /// <summary>
    /// Whether a value after <c>Bearer</c> looks like a token rather than a word: eight characters or more with a digit
    /// or one of the characters a token is built with but a word is not (<c>. _ ~ + / =</c>), or twenty or more.
    /// </summary>
    private static bool IsTokenLike(string value)
        => value.Length >= 20
           || (value.Length >= 8 && value.Any(c => char.IsAsciiDigit(c) || c is '.' or '_' or '~' or '+' or '/' or '='));

    /// <summary>A name's letters and digits, lower case: how names are compared.</summary>
    private static string Bare(string name)
    {
        var bare = new System.Text.StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                bare.Append(char.ToLowerInvariant(c));
            }
        }

        return bare.ToString();
    }

    /// <summary>An Authorization header quoted with its scheme, which carries the credential after the scheme.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(
        @"(?<lead>\b(?:proxy-)?authorization[""']?\s*[:=]\s*[""']?(?:Basic|Bearer|Digest|Negotiate|NTLM|SharedKey|SharedAccessSignature|token)\s+)(?<value>[^\s""',;]+)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex AuthorizationScheme();

    /// <summary>A bearer value: the token alphabet of RFC 6750, dots only inside it, so a sentence's full stop is not taken.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(
        @"(?<lead>\bBearer\s+)(?<value>[A-Za-z0-9\-_~+/]+(?:\.[A-Za-z0-9\-_~+/]+)*=*)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex Bearer();

    /// <summary>The user name and password of a URL (<c>https://user:password@host</c>).</summary>
    [System.Text.RegularExpressions.GeneratedRegex(
        @"(?<scheme>\b[A-Za-z][A-Za-z0-9+.\-]*://)[^\s/?#@:]+:[^\s/?#@]+@",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex UserInfo();

    /// <summary>
    /// A <c>name=value</c> pair: a query parameter, a form field, a connection string's setting, an AWS Authorization
    /// header's part, with the <c>?</c> or <c>&amp;</c> before it when it stands in a query or a form. The value ends where
    /// the next pair of any of them begins, so every pair is looked at by its own name.
    /// </summary>
    [System.Text.RegularExpressions.GeneratedRegex(
        @"(?<lead>[?&])?(?<name>[A-Za-z0-9_.\-]+)=(?<value>[^&\s""',;]+)",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex NamedValue();

    /// <summary>A JSON field with a text value, escapes included.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(
        @"""(?<name>[^""\\]{1,128})""\s*:\s*""(?<value>(?:[^""\\]|\\.)*)""",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex JsonField();

    /// <summary>
    /// The redacted, full causal chain of an exception's messages, for persisting or reporting a failure. Many
    /// framework wrappers carry no diagnostic value themselves (EF Core's DbUpdateException says only "See the
    /// inner exception for details" while the SqlException under it names the actual problem), so recording just
    /// the outer <see cref="Exception.Message"/> loses the reason. This walks the chain outer-to-inner, flattens
    /// AggregateException branches, skips an inner message a wrapper already quotes, and joins the rest with
    /// " -> " before redacting.
    /// </summary>
    public static string RedactedMessage(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var messages = new List<string>();
        AppendMessageChain(exception, messages);
        return RedactedMessage(messages.Count > 0 ? string.Join(" -> ", messages) : exception.GetType().Name);
    }

    private static void AppendMessageChain(Exception exception, List<string> messages)
    {
        if (exception is AggregateException aggregate)
        {
            // The aggregate's own message just parenthesizes its children; recurse into the flattened branches.
            foreach (var branch in aggregate.Flatten().InnerExceptions)
            {
                AppendMessageChain(branch, messages);
            }

            return;
        }

        var message = exception.Message.Trim();
        if (message.Length > 0 && !messages.Any(m => m.Contains(message, StringComparison.Ordinal)))
        {
            messages.Add(message);
        }

        if (exception.InnerException is { } inner)
        {
            AppendMessageChain(inner, messages);
        }
    }

    /// <summary>A GitHub token: a prefix GitHub reserves (<c>ghp_</c>, <c>gho_</c>, <c>ghu_</c>, <c>ghs_</c>,
    /// <c>ghr_</c>, <c>github_pat_</c>) and what follows it, including the dots and dashes of the stateless installation
    /// token format.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(
        @"\b(?:gh[pousr]_[A-Za-z0-9_.\-]{16,}|github_pat_[A-Za-z0-9_]{16,})",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex GitHubToken();

    /// <summary>The warning line for one offending connection. The value itself is never echoed.</summary>
    public static string Warning(string connectionName, string source)
        => $"WARN  {source}: connection '{connectionName}' embeds a credential in the document. Files under " +
           $"source control must carry references instead: use ${{env:NAME}}, ${{keyvault:vault/secret}}, or a " +
           $"bare '{connectionName}:' (which resolves ${{env:{Connections.ConnectionConvention.EnvironmentVariable(connectionName)}}}); " +
           "put local values in the git-ignored .sqlflow/env file. See docs/environment-variables.md.";
}
