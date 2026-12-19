using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using SqlFlow.Catalog;
using SqlFlow.ControlPlane.Background;
using SqlFlow.Core;
using SqlFlow.Core.Secrets;
using SqlFlow.Node;
using SqlFlow.SourceControl.GitHub;

namespace SqlFlow.ControlPlane.Api;

/// <summary>A tracked repo source the control plane auto-syncs into the catalog, with its schedule and last
/// result: a git remote (<see cref="RemoteUrl"/> set) it clones and pulls, or a directory (<see cref="LocalPath"/>
/// set) it reads live with no git step, for a working copy that has never been committed or pushed. Exactly one of
/// the two is set. <see cref="CredentialReference"/> is a secret reference (never a secret value), safe to return
/// to clients, and applies only to a git source. <see cref="ExcludedFlowPaths"/> is the preview-first selection of
/// flow files this source does NOT import. <see cref="SyncRequestedUtc"/> is the latest sync-now,
/// <see cref="SyncStartedUtc"/> the start of the latest attempt, and <see cref="SyncPending"/> whether a sync is in
/// progress for an operator (a sync-now not yet answered, or an attempt running; see <see cref="RepoSyncWaiter"/>), so
/// a client shows a sync as running until the commit it pulls is the one runs are pinned to. <see cref="AutoSync"/> is
/// whether it syncs on its own every <see cref="SyncIntervalSeconds"/> or only when asked, holding
/// <see cref="LastSyncedSha"/> until then (<see cref="CatalogRepoSource.AutoSync"/>), with the setting that sets it
/// (<see cref="AutoSyncConfiguredBy"/>) or who last turned it on or off, and when.</summary>
public sealed record RepoSourceDto(
    Guid Id, string Name, string? RemoteUrl, string? LocalPath, string Branch, bool Enabled, int SyncIntervalSeconds,
    DateTime? NextSyncUtc, DateTime? LastSyncUtc, string? LastSyncedSha, string? LastError,
    string? CredentialReference, string? CredentialUsername, IReadOnlyList<string> ExcludedFlowPaths,
    DateTime CreatedUtc, DateTime UpdatedUtc,
    DateTime? SyncRequestedUtc = null, DateTime? SyncStartedUtc = null, bool SyncPending = false, string? ConfiguredBy = null,
    GitCredentialDto? Credential = null, bool AutoSync = true, string? AutoSyncConfiguredBy = null, string? AutoSyncUpdatedBy = null,
    DateTime? AutoSyncUpdatedUtc = null);

/// <summary>The body that turns a repo source's automatic sync on or off.</summary>
public sealed record SetAutoSyncRequest(bool? AutoSync);

/// <summary>
/// The credential a repo source's git operations use, as this control plane is configured (nothing is resolved to
/// say it): <see cref="Kind"/> is <c>none</c>, <c>reference</c> (the source's reference to a token),
/// <c>github-app</c> (an App installation token, from the source's <c>${githubapp:...}</c> reference or the host's App)
/// or <c>host-token</c> (the host's <c>SQLFLOW_GIT_TOKEN</c>); <see cref="FromHost"/> says the host's configuration
/// supplies it rather than the source; <see cref="Summary"/> says what it is in words; <see cref="Problem"/> says why
/// it cannot be used, when it cannot. Never a secret.
/// </summary>
public sealed record GitCredentialDto(string Kind, bool FromHost, string Summary, string? Problem = null);

/// <summary>This control plane's GitHub App, as its environment configures it (<c>SQLFLOW_GITHUB_APP_*</c>): never the key.</summary>
public sealed record GitHubAppHostStatusDto(bool Configured, string? AppId, string? KeySource, string ApiUrl, string Host, string? Problem);

/// <summary>Whether this control plane has a <c>SQLFLOW_GIT_TOKEN</c>, and the user name it signs in with: never the token.</summary>
public sealed record HostGitTokenStatusDto(bool Configured, string? Username);

/// <summary>The git credentials this control plane supplies to a source that names none: its GitHub App, then its token.</summary>
public sealed record GitCredentialsStatusDto(GitHubAppHostStatusDto GitHubApp, HostGitTokenStatusDto HostToken);

/// <summary>One installation of the host's GitHub App: where it is installed, and on which repositories.</summary>
public sealed record GitHubAppInstallationDto(long Id, string Account, string? AccountType, string? RepositorySelection, DateTimeOffset? SuspendedUtc);

/// <summary>What GitHub says about the host's App, asked as the App: proof its ID and key belong together.</summary>
public sealed record GitHubAppCheckDto(
    string AppId, string Name, string Slug, string? Owner, string? HtmlUrl,
    IReadOnlyList<GitHubAppInstallationDto> Installations, bool MoreInstallations);

/// <summary>The body to check that a remote can be read: the remote, its branch, and the credential a source would name.</summary>
public sealed record CheckRepoAccessRequest(string RemoteUrl, string? Branch, string? CredentialReference, string? CredentialUsername);

/// <summary>A remote read successfully: the credential it was read with, and the commit at its branch's tip.</summary>
public sealed record RepoAccessDto(GitCredentialDto Credential, string Branch, string CommitSha);

/// <summary>The body to register (or update) a tracked repo source: exactly one of <see cref="RemoteUrl"/> (a git
/// remote the managed sync clones and pulls) and <see cref="LocalPath"/> (a directory the control-plane host reads
/// live, with no git step) must be given. <see cref="CredentialReference"/> is a secret reference
/// (<c>${keyvault:vault/secret}</c> / <c>${env:NAME}</c>) for a private remote's token, or a <c>${githubapp:...}</c>
/// reference to a GitHub App, never a raw token: the
/// secret is created and maintained in the vault, SQLFlow only references it; it is ignored for a local-path
/// source. <see cref="ExcludedFlowPaths"/> are the repo-relative flow files to leave out of the import (from a
/// discover preview); null or empty imports every <c>*.flow.yaml</c>.</summary>
public sealed record RegisterRepoSourceRequest(
    string Name, string? RemoteUrl, string? Branch, int? SyncIntervalSeconds, bool? Enabled,
    string? CredentialReference = null, string? CredentialUsername = null, string[]? ExcludedFlowPaths = null,
    string? LocalPath = null);

/// <summary>The body to preview a repo's flows before importing anything: a git remote plus optional branch and a
/// credential reference. Read-only; the clone lives in a cache and nothing is written to the catalog.</summary>
public sealed record DiscoverRepoRequest(
    string RemoteUrl, string? Branch, string? CredentialReference, string? CredentialUsername);

/// <summary>One <c>*.flow.yaml</c> a discover found, for the selection wizard: its repo-relative path, parsed name
/// and kind (or the parse error when it does not parse), size, and secret-redacted content for preview.</summary>
public sealed record DiscoveredFlowDto(
    string RelativePath, string? FlowName, string? Kind, long SizeBytes, bool ParseOk, string? ParseError, string? Content);

/// <summary>The registered-source acknowledgement.</summary>
public sealed record RepoSourceRegistered(Guid Id);

/// <summary>
/// The managed-sync surface: register a git repo the control plane keeps the catalog synced from, list the tracked
/// sources (with their last commit and any error), and force a sync now. Reads are mapped under the "read" scope and a
/// sync of a registered source under "operate"; registering, editing and removing a source, and the routes that reach a
/// remote the request names with a credential the request names (discover, access checks), under "admin", since they
/// decide which code reaches the catalog and spend the deployment's git credentials. A credential to pull a private remote
/// is never accepted here: the control plane resolves it from its own environment.
/// </summary>
public static class RepoSourceEndpoints
{
    // A single ${scheme:locator} reference (the whole value), so a raw pasted token is rejected: SQLFlow references
    // secrets, it never stores them. Matches ${env:NAME}, ${keyvault:vault/secret} and ${githubapp:...}.
    private static readonly Regex SecretReferencePattern =
        new(@"^\$\{[a-zA-Z]+:[^}]+\}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static RouteGroupBuilder MapRepoSourceReadEndpoints(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);
        group.MapGet("/repos/sources", ListSourcesAsync).WithTags("RepoSources").WithName("ListRepoSources");
        group.MapGet("/repos/credentials", CredentialsStatus).WithTags("RepoSources").WithName("GitCredentialsStatus");
        return group;
    }

    /// <summary>
    /// The operator's part of the managed sync: syncing a registered source now, from the remote and branch it was
    /// registered with. Mapped under the "operate" scope.
    /// </summary>
    public static RouteGroupBuilder MapRepoSourceSyncEndpoints(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);
        group.MapPost("/repos/sources/{id:guid}/sync", SyncNowAsync).WithTags("RepoSources").WithName("SyncRepoSourceNow");
        return group;
    }

    /// <summary>
    /// The administrator's part of the managed sync, mapped under the "admin" scope: registering (or editing) and removing
    /// a source, which decide which code reaches the catalog and so the estate's runs; the routes that clone or read a
    /// remote the request names with a credential the request names (discover, the access check) or ask GitHub about the
    /// host's App, which spend the deployment's git credentials; and whether each source syncs on its own or only when
    /// asked.
    /// </summary>
    public static RouteGroupBuilder MapRepoSourceAdminEndpoints(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);
        group.MapPost("/repos/sources", RegisterSourceAsync).WithTags("RepoSources").WithName("RegisterRepoSource");
        group.MapDelete("/repos/sources/{id:guid}", DeleteSourceAsync).WithTags("RepoSources").WithName("DeleteRepoSource");
        // Preview-first scan: clone a remote and list its flows without importing (nothing reaches the catalog until
        // a sync).
        group.MapPost("/repos/discover", DiscoverRepoAsync).WithTags("RepoSources").WithName("DiscoverRepoFlows");
        // Access checks read a remote's branch tip, and the host App's details, with the deployment's credentials.
        group.MapPost("/repos/check", CheckRepoAccessAsync).WithTags("RepoSources").WithName("CheckRepoAccess");
        group.MapPost("/repos/credentials/github-app/check", CheckGitHubAppAsync).WithTags("RepoSources").WithName("CheckGitHubApp");
        group.MapPut("/repos/sources/{id:guid}/auto-sync", SetAutoSyncAsync).WithTags("RepoSources").WithName("SetRepoSourceAutoSync");
        return group;
    }

    /// <summary>
    /// Turns a source's automatic sync on or off (<see cref="RepoSourceStore.SetAutoSyncAsync"/>) and answers the source as
    /// it now stands. On, the source syncs at once and then on its interval; off, it holds the commit it has until a trigger
    /// request or a sync-now moves it. 200 with the source, also when it already synced that way; 400 without
    /// <c>autoSync</c>; 404 for an unknown source; 409 when the control plane's configuration sets the value, naming the
    /// setting.
    /// </summary>
    private static async Task<Results<Ok<RepoSourceDto>, ProblemHttpResult>> SetAutoSyncAsync(
        Guid id, SetAutoSyncRequest? body, ClaimsPrincipal user, CatalogDbContext db, TimeProvider clock, RepoSyncWaiter syncWaiter,
        RepoSyncSignal syncSignal, CancellationToken ct)
    {
        if (body?.AutoSync is not { } autoSync)
        {
            return TypedResults.Problem(
                detail: "Say whether the source syncs on its own: { \"autoSync\": true } or { \"autoSync\": false }.",
                statusCode: StatusCodes.Status400BadRequest, title: "Invalid request");
        }

        var changed = await RepoSourceStore.SetAutoSyncAsync(
            db, id, autoSync, RequestActor.Of(user) ?? RequestActor.Unknown, clock.GetUtcNow().UtcDateTime, ct).ConfigureAwait(false);
        switch (changed.Outcome)
        {
            case AutoSyncChange.NotFound:
                return TypedResults.Problem(
                    detail: $"No repo source '{id}'.", statusCode: StatusCodes.Status404NotFound, title: "Not found");
            case AutoSyncChange.SetByConfiguration:
                return TypedResults.Problem(
                    detail: $"Whether this repo source syncs on its own is set by the control plane's configuration ({changed.Setting}); "
                        + "change it there, or remove it there to set it here, and the control plane writes it when it next starts.",
                    statusCode: StatusCodes.Status409Conflict, title: "Set by configuration");
            case AutoSyncChange.Applied when autoSync:
                // Due now: the source catches up with its branch's tip at once rather than an interval later.
                syncSignal.Wake();
                break;
        }

        var row = await db.RepoSources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct).ConfigureAwait(false);
        return row is null
            ? TypedResults.Problem(detail: $"Repo source '{id}' was removed.", statusCode: StatusCodes.Status404NotFound, title: "Not found")
            : TypedResults.Ok(ToDto(row, syncWaiter));
    }

    private static async Task<Ok<PagedResult<RepoSourceDto>>> ListSourcesAsync(
        CatalogDbContext db, RepoSyncWaiter syncWaiter, int? page, int? pageSize, CancellationToken ct)
    {
        var (p, size) = PageRequest.Normalize(page, pageSize);
        var ordered = db.RepoSources.AsNoTracking().OrderBy(s => s.Name);
        var total = await ordered.LongCountAsync(ct).ConfigureAwait(false);
        var rows = await ordered.Skip((p - 1) * size).Take(size).ToListAsync(ct).ConfigureAwait(false);
        var items = rows.Select(s => ToDto(s, syncWaiter)).ToList();
        return TypedResults.Ok(new PagedResult<RepoSourceDto>(items, p, size, total));
    }

    private static async Task<Results<Created<RepoSourceRegistered>, ProblemHttpResult>> RegisterSourceAsync(
        RegisterRepoSourceRequest request, CatalogDbContext db, TimeProvider clock, RepoSyncSignal syncSignal, CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Name))
        {
            return TypedResults.Problem(
                detail: "A repo source requires a non-blank name.",
                statusCode: StatusCodes.Status400BadRequest, title: "Invalid request");
        }

        var hasRemote = !string.IsNullOrWhiteSpace(request.RemoteUrl);
        var hasLocal = !string.IsNullOrWhiteSpace(request.LocalPath);
        if (hasRemote == hasLocal)
        {
            return TypedResults.Problem(
                detail: "A repo source requires exactly one of remoteUrl (a git remote the managed sync clones and pulls) and localPath (a directory the control-plane host reads live, with no git step).",
                statusCode: StatusCodes.Status400BadRequest, title: "Invalid request");
        }

        if (hasLocal && !Directory.Exists(request.LocalPath))
        {
            return TypedResults.Problem(
                detail: $"The control-plane host cannot see localPath '{request.LocalPath}'. A local-path source only works when the control plane runs on the machine that holds the directory.",
                statusCode: StatusCodes.Status400BadRequest, title: "Invalid request");
        }

        var credentialReference = string.IsNullOrWhiteSpace(request.CredentialReference)
            ? null
            : request.CredentialReference.Trim();
        if (credentialReference is not null && !SecretReferencePattern.IsMatch(credentialReference))
        {
            return TypedResults.Problem(
                detail: "credentialReference must be a secret reference like ${keyvault:my-vault/git-token}, ${env:GIT_TOKEN} or ${githubapp:app=<client ID>;key=keyvault:<vault>/<secret>}, not a raw token. Create and maintain the secret in your vault; SQLFlow only references it.",
                statusCode: StatusCodes.Status400BadRequest, title: "Invalid request");
        }

        if (CredentialHostProblem(credentialReference, hasRemote ? request.RemoteUrl : null) is { } refused)
        {
            return refused;
        }

        if (await RepoSourceStore.ConfiguredByNameAsync(db, request.Name, ct).ConfigureAwait(false) is { } setting)
        {
            return SetByConfiguration(request.Name.Trim(), setting);
        }

        var id = await RepoSourceStore.UpsertAsync(
            db, request.Name.Trim(), hasRemote ? request.RemoteUrl!.Trim() : null, request.Branch ?? "main",
            request.Enabled ?? true, request.SyncIntervalSeconds ?? 300, clock.GetUtcNow().UtcDateTime,
            hasLocal ? request.LocalPath!.Trim() : null,
            credentialReference, request.CredentialUsername, request.ExcludedFlowPaths, ct).ConfigureAwait(false);

        // A new or re-enabled source is due now: start its first sync at once rather than on the next scan.
        syncSignal.Wake();
        return TypedResults.Created($"/api/v1/repos/sources/{id}", new RepoSourceRegistered(id));
    }

    /// <summary>
    /// Syncs a source now and answers once the sync has happened: the source is made due and this host's sync loop is
    /// woken to start it at once (<see cref="RepoSyncSignal"/>), and the response waits (up to
    /// <c>ManagedSync:SyncNowWaitSeconds</c>) for the attempt that answers this request, so it carries the commit that
    /// attempt pulled (<c>lastSyncedSha</c>), which is the commit a run started afterwards is pinned to, or the error it
    /// failed with (<c>lastError</c>). 200 when the attempt answered, success or failure; 202 with the source still
    /// <c>syncPending</c> when it outlasted the wait; 404 for an unknown or disabled source. A source that syncs only on
    /// request moves to its branch's tip, as asking to sync now asks; the trace names who asked.
    /// </summary>
    private static async Task<Results<Ok<RepoSourceDto>, Accepted<RepoSourceDto>, ProblemHttpResult>> SyncNowAsync(
        Guid id, ClaimsPrincipal user, CatalogDbContext db, TimeProvider clock, RepoSyncWaiter syncWaiter, RepoSyncSignal syncSignal,
        CancellationToken ct)
    {
        var requestedUtc = clock.GetUtcNow().UtcDateTime;
        var reason = $"Sync requested by {RequestActor.Of(user) ?? RequestActor.Unknown}";
        if (!await QueueSyncAsync(db, id, reason, requestedUtc, clock, syncSignal, ct).ConfigureAwait(false))
        {
            return TypedResults.Problem(
                detail: $"No enabled repo source '{id}'.", statusCode: StatusCodes.Status404NotFound, title: "Not found");
        }

        var (row, answered) = await syncWaiter.WaitForAnswerAsync(db, id, requestedUtc, ct).ConfigureAwait(false);
        if (row is null)
        {
            return TypedResults.Problem(
                detail: $"Repo source '{id}' was removed while its sync was pending.",
                statusCode: StatusCodes.Status404NotFound, title: "Not found");
        }

        var dto = ToDto(row, syncWaiter);
        return answered ? TypedResults.Ok(dto) : TypedResults.Accepted("/api/v1/repos/sources", dto);
    }

    /// <summary>
    /// Asks the managed sync to run the repo synced from git as <paramref name="repoName"/> now, with a full lineage
    /// recompute, at the commit it holds when it syncs only on request (<see cref="RepoSourceStore.ResyncAsync"/>). False
    /// when the repo is not synced from an enabled git source (a local-path repo applies such a change on its next
    /// <c>sqlflow db sync</c> instead).
    /// </summary>
    internal static async Task<bool> QueueSyncForRepoAsync(
        CatalogDbContext db, string repoName, string reason, TimeProvider clock, RepoSyncSignal syncSignal,
        CancellationToken ct)
    {
        var sourceId = await RepoSourceStore.TriggerForRepoAsync(db, repoName, clock.GetUtcNow().UtcDateTime, ct)
            .ConfigureAwait(false);
        if (sourceId is not { } id)
        {
            return false;
        }

        await TraceQueuedAsync(db, id, reason, clock, syncSignal, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Queues one source's sync, requested at <paramref name="requestedUtc"/> (the single path behind "sync
    /// now" and every change that needs the graph recomputed; a sync-now waits for the attempt that answers that
    /// instant). False when no enabled source has the id.</summary>
    private static async Task<bool> QueueSyncAsync(
        CatalogDbContext db, Guid id, string reason, DateTime requestedUtc, TimeProvider clock, RepoSyncSignal syncSignal,
        CancellationToken ct)
    {
        var outcome = await RepoSourceStore.TriggerNowAsync(db, id, requestedUtc, ct).ConfigureAwait(false);
        if (outcome == RepoSourceMutation.NotFound)
        {
            return false;
        }

        await TraceQueuedAsync(db, id, reason, clock, syncSignal, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Opens the queued sync's activity trace, then starts the sync now instead of on the loop's next scan.</summary>
    private static async Task TraceQueuedAsync(
        CatalogDbContext db, Guid id, string reason, TimeProvider clock, RepoSyncSignal syncSignal, CancellationToken ct)
    {
        // Post a non-terminal "queued" line to the activity trace so the panel a client opens on this click latches
        // onto a live trace right away: the background sync worker then appends the real clone/reconcile/result trace,
        // and the stream stays open until that attempt is terminal. The line is written before the loop is woken, so it
        // always comes first in the trace.
        var trace = await ActivityTrace.BeginAsync(db, ActivityKinds.RepoSync, id.ToString(), clock, ct).ConfigureAwait(false);
        await trace.InfoAsync("queued", $"{reason}; waiting for a worker to pick it up.", ct).ConfigureAwait(false);

        // A sync already running finishes first, and the woken scan follows it at once.
        syncSignal.Wake();
    }

    /// <summary>
    /// Deletes a tracked git source. This is the removal for a source-only row (one registered but not yet synced, so
    /// no repo has been produced): once a sync has created the repo, deleting the repo (<c>DELETE /repos/{id}</c>) is
    /// what removes the source, so the two facets are never left half-deleted. Returns 404 when no source has the id.
    /// </summary>
    private static async Task<Results<Ok, ProblemHttpResult>> DeleteSourceAsync(
        Guid id, CatalogDbContext db, CancellationToken ct)
    {
        if (await RepoSourceStore.ConfiguredByAsync(db, id, ct).ConfigureAwait(false) is { } setting)
        {
            return SetByConfiguration(id.ToString("D"), setting);
        }

        var removed = await RepoSourceStore.DeleteAsync(db, id, ct).ConfigureAwait(false);
        return removed
            ? TypedResults.Ok()
            : TypedResults.Problem(
                detail: $"No repo source '{id}'.", statusCode: StatusCodes.Status404NotFound, title: "Not found");
    }

    /// <summary>
    /// The refusal of a change to a source the control plane's configuration sets: the next start would set it back, so the
    /// answer names the setting to change instead.
    /// </summary>
    internal static ProblemHttpResult SetByConfiguration(string source, string setting)
        => TypedResults.Problem(
            detail: $"Repo source '{source}' is set by the control plane's configuration ({setting}); change it there, and the control plane writes it when it next starts.",
            statusCode: StatusCodes.Status409Conflict, title: "Set by configuration");

    private static async Task<Results<Ok<List<DiscoveredFlowDto>>, ProblemHttpResult>> DiscoverRepoAsync(
        DiscoverRepoRequest request, ISecretResolver resolver, SqlFlow.Yaml.YamlDocumentLoader documents, CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.RemoteUrl))
        {
            return TypedResults.Problem(
                detail: "A discover requires a non-blank remoteUrl.",
                statusCode: StatusCodes.Status400BadRequest, title: "Invalid request");
        }

        var credentialReference = string.IsNullOrWhiteSpace(request.CredentialReference)
            ? null
            : request.CredentialReference.Trim();
        if (credentialReference is not null && !SecretReferencePattern.IsMatch(credentialReference))
        {
            return TypedResults.Problem(
                detail: "credentialReference must be a secret reference like ${keyvault:my-vault/git-token}, ${env:GIT_TOKEN} or ${githubapp:app=<client ID>;key=keyvault:<vault>/<secret>}, not a raw token.",
                statusCode: StatusCodes.Status400BadRequest, title: "Invalid request");
        }

        if (CredentialHostProblem(credentialReference, request.RemoteUrl) is { } refused)
        {
            return refused;
        }

        try
        {
            var branch = string.IsNullOrWhiteSpace(request.Branch) ? "main" : request.Branch.Trim();
            var remoteUrl = request.RemoteUrl.Trim();
            var credentials = await GitMaterializer
                .ResolveCredentialsAsync(resolver, credentialReference, request.CredentialUsername, remoteUrl, GitAccess.Read, ct).ConfigureAwait(false);

            // Clone + parse off the request thread (git + file IO are blocking); read-only, nothing touches the
            // catalog. The clone lands in the node cache and is reused by a later sync of the same remote.
            var flows = await Task.Run(
                () =>
                {
                    var workingDir = new GitMaterializer().MaterializeBranch(remoteUrl, branch, credentials, ct).WorkingDirectory;
                    return FlowDiscovery.Discover(workingDir, documents, ct);
                },
                ct).ConfigureAwait(false);

            var dtos = flows
                .Select(f => new DiscoveredFlowDto(f.RelativePath, f.FlowName, f.Kind, f.SizeBytes, f.ParseOk, f.ParseError, f.Content))
                .ToList();
            return TypedResults.Ok(dtos);
        }
        catch (Exception ex) when (ex is SqlFlowNodeException or SqlFlowException)
        {
            return TypedResults.Problem(
                detail: SecretHygiene.RedactedMessage(ex),
                statusCode: StatusCodes.Status400BadRequest, title: "Discover failed");
        }
    }

    /// <summary>The git credentials this control plane supplies to a source naming none, as its environment configures
    /// them. Read from this host alone: each worker reads its own environment the same way.</summary>
    private static Ok<GitCredentialsStatusDto> CredentialsStatus()
    {
        var app = GitHubAppEnvironment.Describe();
        var token = Environment.GetEnvironmentVariable(GitMaterializer.HostTokenVariable);
        var username = Environment.GetEnvironmentVariable(GitMaterializer.HostTokenUsernameVariable);
        return TypedResults.Ok(new GitCredentialsStatusDto(
            new GitHubAppHostStatusDto(app.Configured, app.AppId, app.KeySource, app.ApiUrl, app.Host, app.Problem),
            new HostGitTokenStatusDto(!string.IsNullOrWhiteSpace(token), string.IsNullOrWhiteSpace(username) ? null : username.Trim())));
    }

    /// <summary>Asks GitHub, as this host's App, for the App's name, owner and installations: the check that the App's
    /// ID and private key belong together and that GitHub can be reached. Nothing is cached or stored.</summary>
    private static async Task<Results<Ok<GitHubAppCheckDto>, ProblemHttpResult>> CheckGitHubAppAsync(
        GitHubAppTokenClient client, CancellationToken ct)
    {
        GitHubAppSettings settings;
        try
        {
            settings = GitHubAppEnvironment.Read();
        }
        catch (GitHubAppException ex)
        {
            return TypedResults.Problem(
                detail: ex.Message, statusCode: StatusCodes.Status409Conflict, title: "GitHub App misconfigured");
        }

        if (settings.App is not { } app)
        {
            return TypedResults.Problem(
                detail: $"This control plane has no GitHub App: set {GitHubAppEnvironment.AppIdVariable} and "
                    + $"{GitHubAppEnvironment.PrivateKeyVariable} (or {GitHubAppEnvironment.PrivateKeyPathVariable}) in its environment.",
                statusCode: StatusCodes.Status409Conflict, title: "No GitHub App");
        }

        try
        {
            var details = await client.GetAppAsync(app, settings.ApiRoot, ct).ConfigureAwait(false);
            return TypedResults.Ok(new GitHubAppCheckDto(
                app.AppId, details.Name, details.Slug, details.Owner, details.HtmlUrl,
                details.Installations
                    .Select(i => new GitHubAppInstallationDto(i.Id, i.Account, i.AccountType, i.RepositorySelection, i.SuspendedUtc))
                    .ToList(),
                details.MoreInstallations));
        }
        catch (GitHubAppException ex)
        {
            return TypedResults.Problem(
                detail: SecretHygiene.RedactedMessage(ex), statusCode: StatusCodes.Status400BadRequest, title: "GitHub App check failed");
        }
    }

    /// <summary>
    /// Reads a remote's branch tip with the credential a source naming <see cref="CheckRepoAccessRequest.CredentialReference"/>
    /// would use, resolved through the same path as a sync, so a source is checked before it is registered (or after a
    /// credential changed). Nothing is cloned and nothing reaches the catalog; the answer names the credential used.
    /// </summary>
    private static async Task<Results<Ok<RepoAccessDto>, ProblemHttpResult>> CheckRepoAccessAsync(
        CheckRepoAccessRequest request, ISecretResolver resolver, CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.RemoteUrl))
        {
            return TypedResults.Problem(
                detail: "An access check requires a non-blank remoteUrl.",
                statusCode: StatusCodes.Status400BadRequest, title: "Invalid request");
        }

        var credentialReference = string.IsNullOrWhiteSpace(request.CredentialReference)
            ? null
            : request.CredentialReference.Trim();
        if (credentialReference is not null && !SecretReferencePattern.IsMatch(credentialReference))
        {
            return TypedResults.Problem(
                detail: "credentialReference must be a secret reference like ${keyvault:my-vault/git-token}, ${env:GIT_TOKEN} or ${githubapp:app=<client ID>;key=keyvault:<vault>/<secret>}, not a raw token.",
                statusCode: StatusCodes.Status400BadRequest, title: "Invalid request");
        }

        if (CredentialHostProblem(credentialReference, request.RemoteUrl) is { } refused)
        {
            return refused;
        }

        var remoteUrl = request.RemoteUrl.Trim();
        var branch = string.IsNullOrWhiteSpace(request.Branch) ? "main" : request.Branch.Trim();
        GitCredentialResolution credential;
        try
        {
            credential = await GitMaterializer
                .ResolveCredentialAsync(resolver, credentialReference, request.CredentialUsername, remoteUrl, GitAccess.Read, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SqlFlowNodeException or SqlFlowException)
        {
            return TypedResults.Problem(
                detail: SecretHygiene.RedactedMessage(ex), statusCode: StatusCodes.Status400BadRequest, title: "Credential unavailable");
        }

        try
        {
            // git ls-remote is blocking network IO; keep it off the request thread.
            var sha = await Task.Run(() => GitMaterializer.ReadBranchTip(remoteUrl, branch, credential.Credentials), ct).ConfigureAwait(false);
            return TypedResults.Ok(new RepoAccessDto(ToDto(credential), branch, sha));
        }
        catch (Exception ex) when (ex is SqlFlowNodeException or SqlFlowException)
        {
            return TypedResults.Problem(
                detail: $"{SecretHygiene.RedactedMessage(ex)} (read with {credential.Summary})",
                statusCode: StatusCodes.Status400BadRequest, title: "Repository unreachable");
        }
    }

    /// <summary>
    /// The 400 a source's credential reference earns when the credential would go to a remote it may not: one that is not
    /// https, or on a host <c>SQLFLOW_GIT_CREDENTIAL_HOSTS</c> (with the GitHub App's own host) does not allow
    /// (<see cref="GitMaterializer.CredentialHostRefusal(string?, string?)"/>). Refused before anything is resolved, so no
    /// secret is read for it; null when the credential may go there, or when there is none.
    /// </summary>
    private static ProblemHttpResult? CredentialHostProblem(string? credentialReference, string? remoteUrl)
        => GitMaterializer.CredentialHostRefusal(credentialReference, remoteUrl) is { } refused
            ? TypedResults.Problem(detail: refused, statusCode: StatusCodes.Status400BadRequest, title: "Credential host not allowed")
            : null;

    internal static GitCredentialDto ToDto(GitCredentialPlan plan) => new(KindName(plan.Kind), plan.FromHost, plan.Summary, plan.Problem);

    internal static GitCredentialDto ToDto(GitCredentialResolution resolution) => new(KindName(resolution.Kind), resolution.FromHost, resolution.Summary);

    private static string KindName(GitCredentialKind kind) => kind switch
    {
        GitCredentialKind.Reference => "reference",
        GitCredentialKind.GitHubApp => "github-app",
        GitCredentialKind.HostToken => "host-token",
        _ => "none",
    };

    // A method (not an EF expression) so the stored ExcludedFlowPaths JSON can be deserialized; the repo-source
    // table is tiny, so materializing the row before mapping is free.
    private static RepoSourceDto ToDto(CatalogRepoSource s, RepoSyncWaiter syncWaiter) => new(
        s.Id, s.Name, s.RemoteUrl, s.LocalPath, s.Branch, s.Enabled, s.SyncIntervalSeconds,
        s.NextSyncUtc, s.LastSyncUtc, s.LastSyncedSha, s.LastError,
        s.CredentialReference, s.CredentialUsername,
        RepoSourceStore.ParseExcludedPaths(s.ExcludedFlowPaths).OrderBy(p => p, StringComparer.Ordinal).ToArray(),
        s.CreatedUtc, s.UpdatedUtc,
        s.SyncRequestedUtc, s.SyncStartedUtc, syncWaiter.IsPending(s), s.ConfiguredBy,
        ToDto(GitMaterializer.DescribeCredential(s.CredentialReference, s.RemoteUrl)),
        s.AutoSync, s.AutoSyncConfiguredBy, s.AutoSyncUpdatedBy, s.AutoSyncUpdatedUtc);
}
