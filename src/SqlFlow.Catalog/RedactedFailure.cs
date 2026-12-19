using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using SqlFlow.Core.Secrets;

namespace SqlFlow.Catalog;

/// <summary>
/// An unexpected failure as a log line carries it. A logger handed the exception object writes its
/// <see cref="Exception.ToString"/>, which quotes every message in the chain unredacted, and a provider's message can
/// quote a connection string, a signed URL or a token; so a failure is logged as this text instead, with nothing that
/// was not redacted first.
/// </summary>
public static class RedactedFailure
{
    /// <summary>How deep a chain of inner exceptions is followed: further down is the same failure wrapped again.</summary>
    private const int MaxDepth = 16;

    /// <summary>
    /// The failure as a log line carries it, its lines ended by a line feed: the redacted message of the whole inner
    /// chain first, then each exception of the chain, outer to inner, by its type (with a <see cref="SqlException"/>'s
    /// error number, state and client connection id, which tie it to the server's own log) and its redacted stack. Every
    /// message and stack goes through <see cref="SecretHygiene.RedactedMessage(string)"/> and then
    /// <see cref="SecretHygiene.RedactCredentials"/> read as a message, since a log line is no document.
    /// </summary>
    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var text = new StringBuilder(Redact(SecretHygiene.RedactedMessage(exception)));
        var chain = new List<Exception>();
        Collect(exception, chain);
        for (var i = 0; i < chain.Count; i++)
        {
            var link = chain[i];
            text.Append('\n').Append(i == 0 ? string.Empty : " ---> ").Append(link.GetType().FullName);
            if (link is SqlException sql)
            {
                text.Append(CultureInfo.InvariantCulture, $" (SQL error {sql.Number}, state {sql.State}, client connection id {sql.ClientConnectionId})");
            }

            if (link.StackTrace is { Length: > 0 } stack)
            {
                text.Append('\n').Append(Redact(stack.TrimEnd().ReplaceLineEndings("\n")));
            }
        }

        return text.ToString();
    }

    private static string Redact(string text)
        => SecretHygiene.RedactCredentials(SecretHygiene.RedactedMessage(text), "[redacted]", RedactionScope.Message);

    /// <summary>The chain outer to inner, an aggregate's branches in their order, at most <see cref="MaxDepth"/> long.</summary>
    private static void Collect(Exception exception, List<Exception> chain)
    {
        if (chain.Count >= MaxDepth)
        {
            return;
        }

        chain.Add(exception);
        if (exception is AggregateException aggregate)
        {
            foreach (var branch in aggregate.InnerExceptions)
            {
                Collect(branch, chain);
            }
        }
        else if (exception.InnerException is { } inner)
        {
            Collect(inner, chain);
        }
    }
}
