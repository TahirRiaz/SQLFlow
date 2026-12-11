namespace SqlFlow.Core.Secrets;

/// <summary>
/// What a text <see cref="SecretHygiene.RedactCredentials"/> redacts is, which decides how widely it is read.
/// </summary>
public enum RedactionScope
{
    /// <summary>
    /// A text that may be a stored document (a flow's YAML, a module's SQL, a definition's JSON) as well as a message: a
    /// <c>${...}</c> reference is kept, since it names a secret and is not one, and a <c>name=value</c> pair is read as a
    /// credential only in a query string or a form, or when its name is a cloud signing parameter, so code comparing a
    /// column named like a secret keeps its text. <see cref="SecretHygiene.RedactedMessage(string)"/> reads every text so.
    /// </summary>
    Document,

    /// <summary>
    /// A message alone (an HTTP error, a response preview, a log line, a URL): every <c>name=value</c> pair named as a
    /// credential is redacted wherever it stands, and a reference with the rest, so a check of whether a URL quotes a
    /// credential sees one behind a reference too.
    /// </summary>
    Message,
}
