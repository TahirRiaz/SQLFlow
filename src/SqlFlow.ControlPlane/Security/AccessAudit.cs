using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using SqlFlow.Catalog;
using SqlFlow.ControlPlane.Api;
using SqlFlow.Core.Secrets;

namespace SqlFlow.ControlPlane.Security;

/// <summary>
/// Writes the access audit (<see cref="AccessAuditStore"/>) from the endpoints that sign people in and change who may do
/// what. An event is written as the action it records ends, on a catalog context of its own, with the request's address and
/// user agent. Writing never fails the request it audits: a write that fails or takes longer than
/// <see cref="WriteTimeout"/> is logged with the action, the outcome, who and on what, and the request goes on. The request's
/// own cancellation is not followed, so a caller that hangs up after signing in is still recorded as signed in.
/// </summary>
public sealed partial class AccessAudit
{
    /// <summary>The longest one write may take before it is given up and logged, so a catalog outage delays a sign-in by at
    /// most this much rather than by the catalog's whole retry budget.</summary>
    public static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _clock;
    private readonly ILogger<AccessAudit> _logger;

    public AccessAudit(IServiceScopeFactory scopes, TimeProvider clock, ILogger<AccessAudit> logger)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _scopes = scopes;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>Records what the signed-in caller of <paramref name="http"/> did: the actor and the method are read from its
    /// credential.</summary>
    public Task CallerAsync(HttpContext http, string action, string outcome, string? subject, string? detail = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        return RecordAsync(http, action, outcome, ActorOf(http.User), subject, MethodOf(http.User), detail);
    }

    /// <summary>Records a change to a user the signed-in caller asked for, its outcome read from what the user store
    /// answered: applied, or refused with the reason as the detail.</summary>
    public Task CallerAsync(HttpContext http, string action, UserMutation result, string? subject, string? detail = null)
        => result == UserMutation.Applied
            ? CallerAsync(http, action, AccessAuditOutcomes.Succeeded, subject, detail)
            : CallerAsync(http, action, AccessAuditOutcomes.Failed, subject, Refusal(result));

    /// <summary>Records a local user the signed-in caller created, or why the user store refused to create it.</summary>
    public Task UserCreatedAsync(HttpContext http, UserCreateStatus status, string username, string role)
        => status == UserCreateStatus.Created
            ? CallerAsync(http, AccessAuditActions.UserCreated, AccessAuditOutcomes.Succeeded, username, $"local user with role {role}")
            : CallerAsync(http, AccessAuditActions.UserCreated, AccessAuditOutcomes.Failed, username, status switch
            {
                UserCreateStatus.UsernameTaken => Refusal(UserMutation.UsernameTaken),
                UserCreateStatus.UnknownRole => Refusal(UserMutation.UnknownRole),
                _ => status.ToString(),
            });

    /// <summary>
    /// Records a sign-in that got as far as issuing a session: <c>signin.succeeded</c> naming the session's subject, role
    /// and scopes, or <c>signin.failed</c> with the title of the problem the issue answered (a role that is not provisioned,
    /// an account deactivated).
    /// </summary>
    public Task SignInAsync(
        HttpContext http, Results<Ok<SessionResponse>, ProblemHttpResult> result, string? username, string method)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(result);
        return result.Result is Ok<SessionResponse> { Value: { } session }
            ? RecordAsync(http, AccessAuditActions.SignInSucceeded, AccessAuditOutcomes.Succeeded, session.Subject, session.Subject,
                method, $"role {session.Role}; scopes {string.Join(' ', session.Scopes)}")
            : RecordAsync(http, AccessAuditActions.SignInFailed, AccessAuditOutcomes.Failed, username, username, method,
                (result.Result as ProblemHttpResult)?.ProblemDetails.Title);
    }

    /// <summary>Records an event of the request <paramref name="http"/> whose actor is not read from its credential: a
    /// sign-in names the account it attempted.</summary>
    public Task RecordAsync(
        HttpContext http, string action, string outcome, string? actor, string? subject, string? method, string? detail = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        return RecordAsync(new AccessAuditEntry(action, outcome, actor, subject, method, ClientIpOf(http), UserAgentOf(http), detail));
    }

    /// <summary>Records an event with no request behind it (a start-up step applying the configuration). Never throws: a
    /// failed write is logged.</summary>
    public async Task RecordAsync(AccessAuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        try
        {
            using var timeout = new CancellationTokenSource(WriteTimeout);
            await using var scope = _scopes.CreateAsyncScope();
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            await AccessAuditStore.AppendAsync(catalog, entry, _clock.GetUtcNow().UtcDateTime, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The audit must not take the action it records down with it: a sign-in that succeeded stays signed in. The
            // log line carries everything the row would have, so the event is not lost to whoever reads the logs.
            LogWriteFailed(
                entry.Action, entry.Outcome, Logged(entry.Actor), Logged(entry.Subject), entry.Method ?? "-",
                entry.ClientIp ?? "-", Logged(entry.Detail), SecretHygiene.RedactedMessage(ex));
        }
    }

    /// <summary>Who the credential of <paramref name="user"/> names: its subject.</summary>
    public static string? ActorOf(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return user.FindFirst("sub")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    }

    /// <summary>
    /// How the credential of <paramref name="user"/> was obtained, as far as it says: a personal access token, an external
    /// trigger's credential, a session a sign-in issued (it names a user account), or the bootstrap secret's token (it names
    /// none).
    /// </summary>
    public static string MethodOf(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (user.Identities.Any(identity => identity.AuthenticationType == PersonalAccessTokenDefaults.Scheme))
        {
            return AccessAuditMethods.PersonalAccessToken;
        }

        if (ExternalTriggerCredential.IsTriggerCredential(user))
        {
            return AccessAuditMethods.Trigger;
        }

        return user.FindFirst("uid") is null ? AccessAuditMethods.Bootstrap : AccessAuditMethods.Session;
    }

    /// <summary>The address the request came from, an IPv4 address mapped into IPv6 written as IPv4; null when unknown.</summary>
    public static string? ClientIpOf(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        var address = http.Connection.RemoteIpAddress;
        return address is null ? null : (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
    }

    /// <summary>The request's user agent; null when it sent none.</summary>
    public static string? UserAgentOf(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        var agent = http.Request.Headers.UserAgent.ToString();
        return string.IsNullOrWhiteSpace(agent) ? null : agent;
    }

    /// <summary>Why the user store refused a change, in the words an admin reads in the audit.</summary>
    public static string Refusal(UserMutation result) => result switch
    {
        UserMutation.Applied => "applied",
        UserMutation.NotFound => "no such user",
        UserMutation.UnknownRole => "no such role",
        UserMutation.LastAdmin => "refused: the only active admin",
        UserMutation.NotLocal => "refused: the account signs in through single sign-on",
        UserMutation.UsernameTaken => "refused: the username is already in use",
        _ => result.ToString(),
    };

    /// <summary>
    /// Why a password sign-in for <paramref name="user"/> (null when no account has the name) was refused, for the audit
    /// alone: the caller is told only that the username or password is invalid, but an admin reading the audit needs to
    /// tell a guessed name from a mistyped password.
    /// </summary>
    public static string PasswordRefusal(CatalogUser? user) => user switch
    {
        null => "no such account",
        { Active: false } => "the account is deactivated",
        { Provider: not UserProviders.Local } => "the account signs in through single sign-on",
        { PasswordHash: null } => "the account has no password",
        _ => "wrong password",
    };

    /// <summary>
    /// What a profile edit changes for <paramref name="before"/> (null when no user has the id): a new sign-in name with
    /// the old one, and whether the display name or the email changes. A blank display name or email clears it, as the
    /// user store applies it. The new values of the display name and the email are not written: the user's row holds them.
    /// </summary>
    public static string ProfileChange(CatalogUser? before, string? username, string? email, string? displayName)
    {
        if (before is null)
        {
            return "profile";
        }

        var changes = new List<string>();
        var newName = username?.Trim() ?? string.Empty;
        if (!string.Equals(before.Username, newName, StringComparison.Ordinal))
        {
            changes.Add($"username from {before.Username} to {newName}");
        }

        if (!string.Equals(before.DisplayName, Blank(displayName), StringComparison.Ordinal))
        {
            changes.Add("display name");
        }

        if (!string.Equals(before.Email, Blank(email), StringComparison.Ordinal))
        {
            changes.Add("email");
        }

        return changes.Count == 0 ? "nothing changed" : string.Join("; ", changes);
    }

    /// <summary>The scopes a token carries, as the audit writes them.</summary>
    public static string Scopes(IEnumerable<string> scopes)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        return "scopes " + string.Join(' ', scopes);
    }

    /// <summary>An instant as the audit's detail writes it: UTC, to the minute.</summary>
    public static string When(DateTime utc) => utc.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Logged(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "-";
        }

        var redacted = SecretHygiene.RedactedMessage(value.ReplaceLineEndings(" "));
        return redacted.Length <= 200 ? redacted : redacted[..200];
    }

    [LoggerMessage(Level = LogLevel.Error,
        Message = "The access audit could not record {Action} ({Outcome}) by {Actor} on {Subject} (method {Method}, from {ClientIp}, detail {Detail}); the request it audits goes on: {Error}")]
    private partial void LogWriteFailed(
        string action, string outcome, string actor, string subject, string method, string clientIp, string detail, string error);
}
