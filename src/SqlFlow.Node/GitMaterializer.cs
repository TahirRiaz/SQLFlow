using System.Collections.Concurrent;
using LibGit2Sharp;
using LibGit2Sharp.Handlers;
using SqlFlow.Core.Secrets;
using SqlFlow.SourceControl;
using SqlFlow.SourceControl.GitHub;

namespace SqlFlow.Node;

/// <summary>Optional git credentials for cloning a private remote: a username plus a secret (a GitHub App installation
/// token, a GitHub token, or a BitBucket app password). A node resolves these itself; they live in memory only for the
/// operation, and <see cref="ToString"/> never shows the secret.</summary>
public sealed record GitMaterializerCredentials(string? Username, string Secret)
{
    public override string ToString() => $"GitMaterializerCredentials {{ Username = {Username ?? "(default)"}, Secret = [redacted] }}";
}

/// <summary>What a git operation does with a remote. It decides the permissions a GitHub App token is narrowed to, so
/// a token minted for a sync can never push.</summary>
public enum GitAccess
{
    /// <summary>Clone, fetch, list branches, read history: the repository's contents, read.</summary>
    Read,

    /// <summary>Push a branch (and remove it again) and open a pull request from it: contents and pull requests, write.</summary>
    Write,
}

/// <summary>Where a git operation's credential comes from.</summary>
public enum GitCredentialKind
{
    /// <summary>No credential: a public remote, or a local folder.</summary>
    None,

    /// <summary>The source's own reference to a token or password (<c>${keyvault:...}</c>, <c>${env:...}</c>).</summary>
    Reference,

    /// <summary>A GitHub App installation token: the source's <c>${githubapp:...}</c> reference, or the host's App.</summary>
    GitHubApp,

    /// <summary>The host's <c>SQLFLOW_GIT_TOKEN</c>.</summary>
    HostToken,
}

/// <summary>
/// The credential a remote is read or written with, as configured, before anything is resolved: what kind it is,
/// whether it is the host's (rather than the source's own), and in words what it is. <see cref="Problem"/> says why
/// the configuration cannot be used, when it cannot. Holds no secret.
/// </summary>
public sealed record GitCredentialPlan(GitCredentialKind Kind, bool FromHost, string Summary, string? Problem);

/// <summary>A resolved git credential (null for none), and in words where it came from. <see cref="ToString"/> never shows the secret.</summary>
public sealed record GitCredentialResolution(GitMaterializerCredentials? Credentials, GitCredentialKind Kind, bool FromHost, string Summary);

/// <summary>A branch materialized for a sync: the commit folder it is checked out in, the commit at the branch's tip,
/// and whether that folder already held the commit (nothing was cloned).</summary>
public sealed record BranchCheckout(string WorkingDirectory, string CommitSha, bool Reused);

/// <summary>
/// Materializes a flow's exact committed version on a node: it ensures the repository is checked out at a specific
/// commit SHA in a local cache and returns that working directory, so a run executes the precise version that was
/// committed (reproducible) and a node can run a flow it has no locally synced copy of. Each SHA gets its own
/// directory under the cache (keyed by remote + SHA), so a materialized commit is reused across runs and different
/// commits never disturb each other. A node executes several claimed runs concurrently, so two runs pinned to the
/// same commit (a schedule firing several batches of one source at once) can materialize the same directory at the
/// same time; each working directory is guarded by its own lock so those runs serialize on the clone and the later
/// ones reuse the finished checkout, rather than racing into the same <c>.git</c> and colliding on git's
/// <c>config.lock</c>. The lock is process-wide (keyed by the absolute working directory), so every materializer
/// instance in the process coordinates on the shared cache; different nodes use their own caches and processes.
/// <para>
/// A published checkout is never deleted or rewritten in place, because something may be reading it: a run executing
/// from it, the catalog sync, or an operation that resolved a flow file under the repo's root path. On Windows a folder
/// that something holds open cannot be removed or renamed, and a deleted folder keeps its name until the last handle
/// closes, so replacing a checkout in place fails part way and leaves no folder at all. The managed sync therefore
/// materializes the branch tip into the same immutable per-commit folders runs use (<see cref="MaterializeBranch"/>),
/// and a name that cannot be taken is published under a unique sibling instead (<see cref="Publish"/>).
/// </para>
/// </summary>
public sealed class GitMaterializer
{
    // One monitor object per working directory, shared across every GitMaterializer in the process (the run worker
    // and the managed-sync service each hold their own instance but write the same cache root). A commit's clone and
    // its reuse fast-path both run under this lock, so concurrent runs for the same commit serialize and the later
    // ones return the finished checkout; runs for different commits take different locks and stay parallel. Entries
    // are never removed: the set of distinct materialized directories a process touches is small and each monitor is
    // tiny, so the map's footprint is negligible against the checkouts themselves.
    private static readonly ConcurrentDictionary<string, object> WorkingDirLocks = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _cacheRoot;

    /// <summary>The variable that names where a node keeps its checkouts, for an environment that keeps them to itself.</summary>
    public const string CacheRootVariable = "SQLFLOW_NODE_CACHE";

    /// <summary>
    /// Where this process keeps checkouts and staged flow versions: <see cref="CacheRootVariable"/>, or a per-user temp
    /// location. A run writes its history beside the flow file, so the checkouts of two environments on one machine share
    /// that history unless they are kept apart: an incremental flow reads its watermark from it.
    /// </summary>
    public static string DefaultCacheRoot
        => Environment.GetEnvironmentVariable(CacheRootVariable) is { Length: > 0 } root
            ? root
            : Path.Combine(Path.GetTempPath(), "sqlflow", "node-cache");

    /// <param name="cacheRoot">Where materialized commits are cached; defaults to <see cref="DefaultCacheRoot"/>.</param>
    public GitMaterializer(string? cacheRoot = null)
        => _cacheRoot = cacheRoot ?? DefaultCacheRoot;

    private static object LockFor(string workingDir)
        => WorkingDirLocks.GetOrAdd(Path.GetFullPath(workingDir), static _ => new object());

    /// <summary>
    /// Ensures <paramref name="remoteUrl"/> is checked out at <paramref name="commitSha"/> in the cache and returns
    /// the working directory. Reuses an already-materialized commit; otherwise clones the remote and checks the
    /// commit out. The directory is normally <c>&lt;cache&gt;/&lt;repo&gt;/&lt;sha&gt;</c>, or a unique sibling of it when
    /// that name could not be taken (see <see cref="Publish"/>); callers use the path returned.
    /// </summary>
    public string Materialize(string remoteUrl, string commitSha, GitMaterializerCredentials? credentials, CancellationToken ct = default)
        => MaterializeCommit(remoteUrl, commitSha, credentials, ct).WorkingDirectory;

    /// <summary>
    /// Materializes the tip of <paramref name="branch"/> for the managed catalog sync and returns the commit folder,
    /// the commit, and whether the folder already held it. The tip is read from the remote without cloning (a
    /// <c>git ls-remote</c>), and the commit is materialized into the same immutable per-commit folder a run pinned to
    /// it uses: a sync of an unchanged branch touches nothing on disk, a new commit gets a folder of its own, and the
    /// folder an earlier sync recorded as the repo's root is never removed or rewritten, so a reader resolving a flow
    /// file under it never finds it missing, and a sync that fails leaves it exactly as it was.
    /// </summary>
    public BranchCheckout MaterializeBranch(
        string remoteUrl, string branch, GitMaterializerCredentials? credentials, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteUrl);
        ct.ThrowIfCancellationRequested();

        var sha = ReadBranchTip(remoteUrl, branch, credentials);
        SweepAbandoned(Path.Combine(_cacheRoot, StableFolder(remoteUrl)), DateTime.UtcNow);
        var (workingDir, reused) = MaterializeCommit(remoteUrl, sha, credentials, ct);
        return new BranchCheckout(workingDir, sha, reused);
    }

    private (string WorkingDirectory, bool Reused) MaterializeCommit(
        string remoteUrl, string commitSha, GitMaterializerCredentials? credentials, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(commitSha);

        var workingDir = Path.Combine(_cacheRoot, StableFolder(remoteUrl), commitSha);

        ct.ThrowIfCancellationRequested();

        // Serialize on this exact working directory: concurrent runs pinned to the same commit would otherwise both
        // clone into it and collide on git's config.lock. The first to enter clones; the rest wait and hit the reuse
        // fast-path below. Runs for other commits take other locks and stay parallel.
        lock (LockFor(workingDir))
        {
            try
            {
                // Reuse: a folder already checked out at this exact commit is taken as-is (the fast path a waiter
                // lands on once the first materialization has finished, and every sync of an unchanged branch).
                if (FindCheckout(workingDir, commitSha) is { } existing)
                {
                    return (existing, true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new SqlFlowNodeException($"could not materialize '{remoteUrl}' at '{commitSha}': {ex.Message}", ex);
            }

            ct.ThrowIfCancellationRequested();

            // Build into a private staging directory and publish it atomically (see Publish). An interrupted clone
            // therefore never leaves a half-written tree at the published path: at worst it orphans a staging
            // directory, which a later sync sweeps. This is what makes the reuse check above trustworthy.
            var staging = StagingPath(workingDir);
            try
            {
                Directory.CreateDirectory(staging);

                var options = new CloneOptions { Checkout = false };
                options.FetchOptions.CredentialsProvider = CredentialsProvider(credentials);
                GitRemoteAddress.RequireLocalFolder(remoteUrl);
                Repository.Clone(remoteUrl, staging, options);

                // The repository handle is released before publishing, so the rename is never blocked by an open
                // handle into the staging tree.
                using (var repo = new Repository(staging))
                {
                    var commit = repo.Lookup<Commit>(commitSha)
                        ?? throw new SqlFlowNodeException($"commit '{commitSha}' was not found in '{remoteUrl}'.");
                    Commands.Checkout(repo, commit);
                }

                return (Publish(staging, workingDir, commitSha), false);
            }
            catch (Exception ex) when (ex is LibGit2SharpException or IOException or UnauthorizedAccessException)
            {
                // Wrap the cause (a clone error, or a filesystem error) with context so the run records what could
                // not be materialized instead of a bare "Directory not empty" / "objects/pack" message.
                throw new SqlFlowNodeException($"could not materialize '{remoteUrl}' at '{commitSha}': {Reason(ex, credentials)}", ex);
            }
            finally
            {
                // If the clone was published, the staging directory was moved and this is a no-op; otherwise it
                // removes the partial clone so nothing usable is left behind.
                TryDeleteDirectory(staging);
            }
        }
    }

    /// <summary>
    /// Ensures a long-lived, read-only clone of <paramref name="remoteUrl"/> exists for HISTORY queries (git log,
    /// diffs, file blame) and returns its working directory. Unlike <see cref="MaterializeBranch"/> this clone is
    /// never torn down: it is created once and brought forward with a fetch when it is older than
    /// <paramref name="maxAge"/>, so repeated history reads cost a fetch at most and usually nothing at all. A fetch
    /// that brings new commits moves HEAD to the fetched tip of the branch, since HEAD is what every reader reads.
    ///
    /// It deliberately occupies its OWN cache directory rather than sharing a commit folder: a history read follows
    /// the branch as it moves (a fetch and a reset in this clone), while a commit folder is immutable once published,
    /// so the two never contend, at the cost of one extra checkout per repository.
    /// </summary>
    /// <param name="remoteUrl">The repository to read.</param>
    /// <param name="branch">The branch to check out on first clone.</param>
    /// <param name="credentials">The resolved git credential, or null for a public or local remote.</param>
    /// <param name="maxAge">How stale the clone may be before a fetch is issued. <see cref="TimeSpan.Zero"/>
    /// always fetches; <see cref="Timeout.InfiniteTimeSpan"/> never does.</param>
    /// <param name="ct">Cancels before the clone or fetch begins.</param>
    public string EnsureHistoryClone(
        string remoteUrl, string branch, GitMaterializerCredentials? credentials, TimeSpan maxAge,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteUrl);

        var workingDir = Path.Combine(_cacheRoot, StableFolder(remoteUrl), "history");
        ct.ThrowIfCancellationRequested();

        lock (LockFor(workingDir))
        {
            try
            {
                if (!Repository.IsValid(workingDir))
                {
                    // A full (not shallow) clone: a history API whose answers stop at an arbitrary depth would be
                    // worse than no answer, because the truncation is invisible to the caller.
                    var staging = StagingPath(workingDir);
                    try
                    {
                        DeleteDirectory(staging);
                        Directory.CreateDirectory(staging);
                        var options = new CloneOptions { BranchName = string.IsNullOrWhiteSpace(branch) ? null : branch };
                        options.FetchOptions.CredentialsProvider = CredentialsProvider(credentials);
                        GitRemoteAddress.RequireLocalFolder(remoteUrl);
                        Repository.Clone(remoteUrl, staging, options);
                        PublishAtomically(staging, workingDir);
                    }
                    finally
                    {
                        TryDeleteDirectory(staging);
                    }

                    return workingDir;
                }

                if (maxAge != Timeout.InfiniteTimeSpan && FetchAge(workingDir) > maxAge)
                {
                    using var repo = new Repository(workingDir);
                    var origin = repo.Network.Remotes["origin"];
                    if (origin is not null)
                    {
                        var fetchOptions = new FetchOptions { CredentialsProvider = CredentialsProvider(credentials) };
                        GitRemoteAddress.RequireLocalFolder(origin.Url);
                        Commands.Fetch(
                            repo, origin.Name, origin.FetchRefSpecs.Select(r => r.Specification), fetchOptions,
                            logMessage: null);

                        // A fetch moves only the remote-tracking branch, and every reader of this clone reads from
                        // HEAD (the tree, the log, a comparison), so HEAD is brought to what was fetched. The clone
                        // is read-only, so the reset loses nothing, and a remote whose history was rewritten is
                        // followed rather than read as it was before.
                        if (repo.Head.TrackedBranch?.Tip is { } fetched && repo.Head.Tip?.Sha != fetched.Sha)
                        {
                            repo.Reset(ResetMode.Hard, fetched);
                        }
                    }
                }

                return workingDir;
            }
            catch (Exception ex) when (ex is LibGit2SharpException or IOException or UnauthorizedAccessException)
            {
                throw new SqlFlowNodeException($"could not read the history of '{remoteUrl}': {Reason(ex, credentials)}", ex);
            }
        }
    }

    /// <summary>How long since this clone last fetched, read from git's own FETCH_HEAD stamp (written by clone and
    /// by every fetch). A clone with no stamp is treated as infinitely old, so the next read fetches it.</summary>
    private static TimeSpan FetchAge(string workingDir)
    {
        var stamp = Path.Combine(workingDir, ".git", "FETCH_HEAD");
        if (!File.Exists(stamp))
        {
            return TimeSpan.MaxValue;
        }

        return DateTime.UtcNow - File.GetLastWriteTimeUtc(stamp);
    }

    /// <summary>A private, per-attempt staging directory that is a sibling of <paramref name="workingDir"/>, so the
    /// publishing rename stays on the same volume (and is therefore atomic). The GUID keeps concurrent
    /// materializations of different commits in the same repo from colliding on one staging path.</summary>
    private static string StagingPath(string workingDir)
        => Path.Combine(Path.GetDirectoryName(workingDir)!, ".staging-" + Guid.NewGuid().ToString("N"));

    /// <summary>
    /// Publishes the history clone's fully cloned <paramref name="staging"/> tree to its path by renaming it into
    /// place, which is atomic on the same volume. It runs only when that path holds no valid repository, so what it
    /// removes first is a partial tree an interrupted clone left behind, never a clone in use. Commit folders are
    /// published by <see cref="Publish"/>, which never removes a checkout.
    /// </summary>
    private static void PublishAtomically(string staging, string finalDir)
    {
        DeleteDirectory(finalDir);
        try
        {
            Directory.Move(staging, finalDir);
        }
        catch (IOException) when (Directory.Exists(finalDir))
        {
            // The target reappeared between the cleanup and the rename, which happens only when the cache is a
            // volume shared across nodes and another node published this same commit first. Its checkout is
            // identical content, so adopt it; the caller's finally-block discards this staging copy.
        }
    }

    /// <summary>What marks a unique sibling published when a commit folder's own name could not be taken.</summary>
    private const string AlternateMarker = ".alt-";

    /// <summary>What marks a tree moved aside to free a name; nothing reads it, so any sweep may remove it.</summary>
    private const string StaleMarker = ".stale-";

    /// <summary>How old an orphaned staging directory must be before a sweep removes it: a clone in progress (in this
    /// process or another sharing the cache) writes into its staging directory and is never this old.</summary>
    private static readonly TimeSpan AbandonedStagingAge = TimeSpan.FromHours(1);

    /// <summary>How long the per-repo <c>branch</c> folder of the previous layout is kept after it was last written:
    /// long enough that no reader still holds a root path recorded before the upgrade.</summary>
    private static readonly TimeSpan LegacyBranchAge = TimeSpan.FromDays(1);

    /// <summary>
    /// Publishes a fully materialized <paramref name="staging"/> tree as the checkout of <paramref name="commitSha"/>
    /// and returns where it was published. Every step is a rename on the same volume, which is atomic, so a published
    /// path is only ever observed as absent or as a complete checkout, and nothing that is already a checkout is
    /// deleted or rewritten:
    /// <list type="number">
    /// <item>the commit's own folder name is free: the tree is renamed into it;</item>
    /// <item>another process published this commit there meanwhile (a cache shared by several nodes): that checkout
    /// is adopted and the caller discards this copy;</item>
    /// <item>the name holds something that is not this commit's checkout (a partial tree a killed process left): it is
    /// moved aside, which frees the name at once, and the tree is renamed in;</item>
    /// <item>the name cannot be taken (a handle in the old tree blocks the move, or Windows keeps a deleted folder's
    /// name until its last handle closes): the tree is published under a unique sibling,
    /// <c>&lt;sha&gt;.alt-&lt;guid&gt;</c>, which <see cref="FindCheckout"/> finds from then on.</item>
    /// </list>
    /// </summary>
    private static string Publish(string staging, string preferred, string commitSha)
    {
        if (TryMove(staging, preferred))
        {
            return preferred;
        }

        if (IsCheckoutOf(preferred, commitSha))
        {
            return preferred;
        }

        if (Directory.Exists(preferred))
        {
            var aside = preferred + StaleMarker + Guid.NewGuid().ToString("N");
            if (TryMove(preferred, aside))
            {
                TryPurgeOnce(aside);
                if (TryMove(staging, preferred))
                {
                    return preferred;
                }
            }
        }

        var alternate = preferred + AlternateMarker + Guid.NewGuid().ToString("N");
        Directory.Move(staging, alternate);
        return alternate;
    }

    private static bool TryMove(string source, string destination)
    {
        try
        {
            Directory.Move(source, destination);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The folder holding <paramref name="commitSha"/>'s checkout: its own name, or a unique sibling published
    /// when that name could not be taken; null when neither exists yet.</summary>
    private static string? FindCheckout(string workingDir, string commitSha)
    {
        if (IsCheckoutOf(workingDir, commitSha))
        {
            return workingDir;
        }

        var parent = Path.GetDirectoryName(workingDir)!;
        if (!Directory.Exists(parent))
        {
            return null;
        }

        return Directory.EnumerateDirectories(parent, Path.GetFileName(workingDir) + AlternateMarker + "*")
            .Order(StringComparer.Ordinal)
            .FirstOrDefault(candidate => IsCheckoutOf(candidate, commitSha));
    }

    private static bool IsCheckoutOf(string directory, string commitSha)
        => Directory.Exists(directory) && Repository.IsValid(directory) && HeadIsAt(directory, commitSha);

    /// <summary>
    /// The commit at the tip of <paramref name="branch"/> on <paramref name="remoteUrl"/>, read with a
    /// <c>git ls-remote</c>: nothing is cloned and nothing is written, so it is also how a remote and its credential are
    /// checked before a source is registered. A blank branch follows the remote's HEAD.
    /// </summary>
    /// <exception cref="SqlFlowNodeException">The remote could not be read, or has no such branch.</exception>
    public static string ReadBranchTip(string remoteUrl, string branch, GitMaterializerCredentials? credentials)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteUrl);
        try
        {
            return ResolveBranchTip(remoteUrl, branch, credentials);
        }
        catch (Exception ex) when (ex is LibGit2SharpException or IOException or UnauthorizedAccessException)
        {
            throw new SqlFlowNodeException($"could not read the tip of '{remoteUrl}' (branch '{branch}'): {Reason(ex, credentials)}", ex);
        }
    }

    /// <summary>
    /// The commit at the tip of <paramref name="branch"/> on <paramref name="remoteUrl"/>, read with a
    /// <c>git ls-remote</c>, so nothing is cloned to learn it. A blank branch follows the remote's HEAD.
    /// </summary>
    private static string ResolveBranchTip(string remoteUrl, string branch, GitMaterializerCredentials? credentials)
    {
        GitRemoteAddress.RequireLocalFolder(remoteUrl);
        var references = Repository.ListRemoteReferences(remoteUrl, CredentialsProvider(credentials)).ToList();
        if (references.Count == 0)
        {
            throw new SqlFlowNodeException($"'{remoteUrl}' (branch '{branch}') has no commits to sync.");
        }

        var wanted = string.IsNullOrWhiteSpace(branch)
            ? "HEAD"
            : branch.StartsWith("refs/", StringComparison.Ordinal) ? branch : "refs/heads/" + branch;
        var tip = references.FirstOrDefault(r => string.Equals(r.CanonicalName, wanted, StringComparison.Ordinal));

        // HEAD names the branch it points at; follow it to the commit (a short chain, bounded against a cycle).
        for (var hops = 0; tip is SymbolicReference symbolic && hops < 5; hops++)
        {
            tip = references.FirstOrDefault(r => string.Equals(r.CanonicalName, symbolic.TargetIdentifier, StringComparison.Ordinal));
        }

        return tip is DirectReference direct && !string.IsNullOrWhiteSpace(direct.TargetIdentifier)
            ? direct.TargetIdentifier
            : throw new SqlFlowNodeException($"'{remoteUrl}' has no branch '{branch}' to sync.");
    }

    /// <summary>
    /// Best-effort removal, in one repo's cache folder, of what no reader can be using: trees moved aside to free a
    /// name, staging directories older than any clone in progress, and the per-repo <c>branch</c> folder of the
    /// previous layout once it has not been written for a day. One attempt each; anything still held open is left for
    /// a later sweep, and a sweep never fails the sync it runs in.
    /// </summary>
    internal static void SweepAbandoned(string repoFolder, DateTime nowUtc)
    {
        if (!Directory.Exists(repoFolder))
        {
            return;
        }

        List<string> entries;
        try
        {
            entries = Directory.EnumerateDirectories(repoFolder).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            bool abandoned;
            try
            {
                var age = nowUtc - Directory.GetLastWriteTimeUtc(entry);
                abandoned = name.Contains(StaleMarker, StringComparison.Ordinal)
                    || (name.StartsWith(".staging-", StringComparison.Ordinal) && age > AbandonedStagingAge)
                    || (string.Equals(name, "branch", StringComparison.Ordinal) && age > LegacyBranchAge);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (abandoned)
            {
                TryPurgeOnce(entry);
            }
        }
    }

    /// <summary>One attempt to remove a tree nothing should be reading (git keeps read-only objects, so the attribute
    /// is cleared first); a tree still held open is left for a later sweep.</summary>
    private static void TryPurgeOnce(string path)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                var attributes = File.GetAttributes(file);
                if (attributes.HasFlag(FileAttributes.ReadOnly))
                {
                    File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                }
            }

            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for a later sweep: a handle is still open on something inside.
        }
    }

    private static bool HeadIsAt(string workingDir, string commitSha)
    {
        try
        {
            using var repo = new Repository(workingDir);
            var head = repo.Head.Tip?.Sha;
            return head is not null
                && (string.Equals(head, commitSha, StringComparison.OrdinalIgnoreCase)
                    || head.StartsWith(commitSha, StringComparison.OrdinalIgnoreCase));
        }
        catch (LibGit2SharpException)
        {
            return false;
        }
    }

    /// <summary>The host's git token, used for a source that names no credential and a remote the host's GitHub App does not serve.</summary>
    public const string HostTokenVariable = "SQLFLOW_GIT_TOKEN";

    /// <summary>The user name the host's git token signs in with (Bitbucket needs one; GitHub takes the token alone).</summary>
    public const string HostTokenUsernameVariable = "SQLFLOW_GIT_USERNAME";

    /// <summary>
    /// Resolves the credential of one git operation on <paramref name="remoteUrl"/> and returns it alone; see
    /// <see cref="ResolveCredentialAsync(ISecretResolver, string?, string?, string?, GitAccess, CancellationToken)"/>.
    /// </summary>
    public static async Task<GitMaterializerCredentials?> ResolveCredentialsAsync(
        ISecretResolver resolver, string? credentialReference, string? username, string? remoteUrl, GitAccess access,
        CancellationToken ct = default)
        => (await ResolveCredentialAsync(resolver, credentialReference, username, remoteUrl, access, ct).ConfigureAwait(false)).Credentials;

    /// <summary>
    /// Resolves the credential of one git operation (<paramref name="access"/>) on <paramref name="remoteUrl"/>. This is
    /// the one credential path of every git operation: the control plane's managed sync, discovery, tree and history
    /// reads and proposals, and a node materializing a pinned commit. The secret lives in memory only for the operation.
    /// <list type="number">
    /// <item>A source naming a credential reference uses it: a <c>${keyvault:...}</c> or <c>${env:...}</c> reference to a
    /// token, or a <c>${githubapp:...}</c> reference, which mints a GitHub App installation token narrowed to the source's
    /// repository and to what the operation needs (unless the reference names those itself).</item>
    /// <item>A source naming none uses the host's GitHub App (<c>SQLFLOW_GITHUB_APP_*</c>) for a remote on the App's
    /// GitHub, with a token narrowed the same way; where the App is not installed on the repository, it goes on to</item>
    /// <item>the host's <c>SQLFLOW_GIT_TOKEN</c> (with <c>SQLFLOW_GIT_USERNAME</c>), and otherwise to no credential, which
    /// serves a public remote and a local folder.</item>
    /// </list>
    /// A credential goes to an https remote on a host <see cref="GitCredentialHosts"/> allows, and nowhere else: a source's
    /// own reference to another remote is refused before its secret is read or its token minted, and the host's token is
    /// not sent to it, so such a remote is read with no credential, as a public one is.
    /// </summary>
    /// <exception cref="GitHubAppException">The source's GitHub App reference or the host's App configuration cannot be
    /// used, or GitHub refused the App; the message says what to change.</exception>
    /// <exception cref="GitCredentialHostException">The source's credential would go to a remote that is not https or
    /// whose host <see cref="GitCredentialHosts.Variable"/> does not allow, or that setting is malformed; the message names
    /// the host and how to allow it.</exception>
    /// <exception cref="SqlFlowNodeException">The reference resolved to an empty value.</exception>
    public static Task<GitCredentialResolution> ResolveCredentialAsync(
        ISecretResolver resolver, string? credentialReference, string? username, string? remoteUrl, GitAccess access,
        CancellationToken ct = default)
        => ResolveCredentialAsync(resolver, credentialReference, username, remoteUrl, access, Environment.GetEnvironmentVariable, ct);

    internal static async Task<GitCredentialResolution> ResolveCredentialAsync(
        ISecretResolver resolver, string? credentialReference, string? username, string? remoteUrl, GitAccess access,
        Func<string, string?> environment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(environment);
        var permissions = PermissionsFor(access);

        var hosts = GitCredentialHosts.Read(environment);
        if (!string.IsNullOrWhiteSpace(credentialReference))
        {
            var reference = credentialReference.Trim();
            var isApp = GitHubAppReference.IsReference(reference);
            var resolvable = isApp ? GitHubAppReference.ForRemote(reference, remoteUrl, permissions, GitHubAppEnvironment.Read(environment)) : reference;

            // Refused before anything is read or minted: the secret would go to a remote it was not meant for.
            if (CredentialHostRefusal(reference, remoteUrl, environment) is { } refused)
            {
                throw new GitCredentialHostException(refused);
            }

            var secret = await resolver.ResolveAsync(resolvable, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(secret))
            {
                throw new SqlFlowNodeException(
                    $"the git credential reference '{reference}' resolved to an empty value; create the secret in the vault it points to.");
            }

            // An installation token signs in as x-access-token whatever user name the source carries.
            return isApp
                ? new GitCredentialResolution(
                    new GitMaterializerCredentials(null, secret), GitCredentialKind.GitHubApp, FromHost: false,
                    $"the GitHub App the source's reference {reference} names, with a token for {GitHubAppReference.Narrowing(resolvable)}")
                : new GitCredentialResolution(
                    new GitMaterializerCredentials(string.IsNullOrWhiteSpace(username) ? null : username.Trim(), secret),
                    GitCredentialKind.Reference, FromHost: false, $"the token the source's reference {reference} names");
        }

        var settings = GitHubAppEnvironment.Read(environment);
        string? notInstalled = null;
        if (settings.App is { } app && GitHubAppReference.RepositoryOn(settings.ApiRoot, remoteUrl) is { } repository)
        {
            try
            {
                var token = await resolver
                    .ResolveAsync(GitHubAppReference.ForRepository(repository, permissions), ct)
                    .ConfigureAwait(false);
                return new GitCredentialResolution(
                    new GitMaterializerCredentials(null, token), GitCredentialKind.GitHubApp, FromHost: true,
                    $"this host's GitHub App {app.AppId}, with a token for {repository} ({GitHubAppPermissions.Format(permissions)})");
            }
            catch (GitHubAppNotInstalledException ex)
            {
                // A repository the App does not reach (a public one, or one served by the host token) is read the way it
                // was before the App: the reason is kept, so a failure further on says why no App token was used.
                notInstalled = ex.Message;
            }
        }

        var hostToken = environment(HostTokenVariable);
        if (!string.IsNullOrWhiteSpace(hostToken) && hosts.Refusal(remoteUrl, $"this host's {HostTokenVariable}") is { } withheld)
        {
            // A remote on another host is read as a public one: the host's token is for the hosts it is allowed to.
            return new GitCredentialResolution(
                null, GitCredentialKind.None, FromHost: false,
                notInstalled is null ? $"no credential, because {withheld}" : $"no credential, because {notInstalled}, and {withheld}");
        }

        if (!string.IsNullOrWhiteSpace(hostToken))
        {
            var hostUser = environment(HostTokenUsernameVariable);
            return new GitCredentialResolution(
                new GitMaterializerCredentials(string.IsNullOrWhiteSpace(hostUser) ? null : hostUser.Trim(), hostToken.Trim()),
                GitCredentialKind.HostToken, FromHost: true,
                notInstalled is null ? $"this host's {HostTokenVariable}" : $"this host's {HostTokenVariable}, because {notInstalled}");
        }

        return new GitCredentialResolution(
            null, GitCredentialKind.None, FromHost: false,
            notInstalled is null ? "no credential" : $"no credential, because {notInstalled}");
    }

    /// <summary>
    /// What a source's credential is, as configured, for a page that shows it: nothing is resolved and nothing is asked
    /// of GitHub, and no secret is read. It follows the same order as <see cref="ResolveCredentialAsync(ISecretResolver, string?, string?, string?, GitAccess, CancellationToken)"/>.
    /// </summary>
    public static GitCredentialPlan DescribeCredential(string? credentialReference, string? remoteUrl)
        => DescribeCredential(credentialReference, remoteUrl, Environment.GetEnvironmentVariable);

    internal static GitCredentialPlan DescribeCredential(string? credentialReference, string? remoteUrl, Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (string.IsNullOrWhiteSpace(remoteUrl))
        {
            return new GitCredentialPlan(GitCredentialKind.None, FromHost: false, "no credential (a local folder)", null);
        }

        if (!string.IsNullOrWhiteSpace(credentialReference))
        {
            var reference = credentialReference.Trim();
            if (!GitHubAppReference.IsReference(reference))
            {
                return new GitCredentialPlan(
                    GitCredentialKind.Reference, FromHost: false, $"the token the source's reference {reference} names",
                    CredentialHostRefusal(reference, remoteUrl, environment));
            }

            try
            {
                var completed = GitHubAppReference.ForRemote(reference, remoteUrl, GitHubAppPermissions.ReadContents, GitHubAppEnvironment.Read(environment));
                return new GitCredentialPlan(
                    GitCredentialKind.GitHubApp, FromHost: false,
                    $"the GitHub App the source's reference names, with a token for {GitHubAppReference.Narrowing(completed)}",
                    CredentialHostRefusal(reference, remoteUrl, environment));
            }
            catch (GitHubAppException ex)
            {
                return new GitCredentialPlan(GitCredentialKind.GitHubApp, FromHost: false, $"the GitHub App reference {reference}", ex.Message);
            }
        }

        GitHubAppSettings settings;
        try
        {
            settings = GitHubAppEnvironment.Read(environment);
        }
        catch (GitHubAppException ex)
        {
            return new GitCredentialPlan(GitCredentialKind.GitHubApp, FromHost: true, "this host's GitHub App", ex.Message);
        }

        var hostToken = !string.IsNullOrWhiteSpace(environment(HostTokenVariable));
        if (settings.App is { } app && GitHubAppReference.RepositoryOn(settings.ApiRoot, remoteUrl) is { } repository)
        {
            return new GitCredentialPlan(
                GitCredentialKind.GitHubApp, FromHost: true,
                hostToken
                    ? $"this host's GitHub App {app.AppId}, with a token for {repository} (or {HostTokenVariable} where the App is not installed)"
                    : $"this host's GitHub App {app.AppId}, with a token for {repository} (or none where the App is not installed)",
                null);
        }

        if (!hostToken)
        {
            return new GitCredentialPlan(GitCredentialKind.None, FromHost: false, "no credential (a public remote)", null);
        }

        GitCredentialHosts hosts;
        try
        {
            hosts = GitCredentialHosts.Read(environment);
        }
        catch (Exception ex) when (ex is GitHubAppException or GitCredentialHostException)
        {
            return new GitCredentialPlan(GitCredentialKind.HostToken, FromHost: true, $"this host's {HostTokenVariable}", ex.Message);
        }

        return hosts.Refusal(remoteUrl, $"this host's {HostTokenVariable}") is { } withheld
            ? new GitCredentialPlan(GitCredentialKind.None, FromHost: false, $"no credential, because {withheld}", null)
            : new GitCredentialPlan(GitCredentialKind.HostToken, FromHost: true, $"this host's {HostTokenVariable}", null);
    }

    /// <summary>
    /// Why the credential <paramref name="credentialReference"/> names may not be sent to <paramref name="remoteUrl"/>, or
    /// null when it may or there is none: the remote must be https on a host <see cref="GitCredentialHosts"/> allows, and a
    /// <c>${githubapp:...}</c> reference's GitHub API must be on such a host too, since the App's signed token goes there.
    /// The check a source is registered, discovered and checked with before anything is resolved, and the one every git
    /// operation makes before it reads the secret. Never throws: a malformed setting is the refusal.
    /// </summary>
    public static string? CredentialHostRefusal(string? credentialReference, string? remoteUrl)
        => CredentialHostRefusal(credentialReference, remoteUrl, Environment.GetEnvironmentVariable);

    internal static string? CredentialHostRefusal(string? credentialReference, string? remoteUrl, Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (string.IsNullOrWhiteSpace(credentialReference))
        {
            return null;
        }

        var reference = credentialReference.Trim();
        GitCredentialHosts hosts;
        try
        {
            hosts = GitCredentialHosts.Read(environment);
        }
        catch (Exception ex) when (ex is GitHubAppException or GitCredentialHostException)
        {
            return ex.Message;
        }

        if (!GitHubAppReference.IsReference(reference))
        {
            return hosts.Refusal(remoteUrl, $"the token the source's reference {reference} names");
        }

        if (hosts.Refusal(remoteUrl, $"the GitHub App token the source's reference {reference} names") is { } refused)
        {
            return refused;
        }

        GitHubAppTokenRequest request;
        try
        {
            request = GitHubAppReference.Parse(GitHubAppReference.LocatorOf(reference), GitHubAppEnvironment.Read(environment), requireTarget: false);
        }
        catch (GitHubAppException)
        {
            // A malformed reference, or a host App that cannot be read, names no GitHub to check; the resolution and the
            // description that follow report it with what to change.
            return null;
        }

        return hosts.ApiRefusal(request.ApiRoot);
    }

    private static IReadOnlyDictionary<string, string> PermissionsFor(GitAccess access)
        => access == GitAccess.Write ? GitHubAppPermissions.ProposeChanges : GitHubAppPermissions.ReadContents;

    /// <summary>
    /// A git failure's message, saying what to do when the remote asked for a credential and the operation had none: git
    /// itself says only "authentication replays" or "no callback set", which names neither the cause nor the remedy.
    /// </summary>
    internal static string Reason(Exception ex, GitMaterializerCredentials? credentials)
    {
        var message = ex.Message;
        if (credentials is null && ex is LibGit2SharpException
            && (message.Contains("authentication", StringComparison.OrdinalIgnoreCase)
                || message.Contains("credential", StringComparison.OrdinalIgnoreCase)
                || message.Contains(" 401", StringComparison.Ordinal)
                || message.Contains(" 403", StringComparison.Ordinal)))
        {
            return message + $" (the remote asked for a credential and none was given: name one on the source, install this host's "
                + $"GitHub App on the repository, or set {HostTokenVariable}; a credential goes only to a host {GitCredentialHosts.Variable} allows)";
        }

        return message;
    }

    private static CredentialsHandler? CredentialsProvider(GitMaterializerCredentials? credentials)
    {
        if (credentials is null)
        {
            return null;
        }

        // GitHub accepts any non-empty username alongside a token; its conventional placeholder is x-access-token.
        var username = string.IsNullOrWhiteSpace(credentials.Username) ? "x-access-token" : credentials.Username;
        return (_, _, _) => new UsernamePasswordCredentials { Username = username, Password = credentials.Secret };
    }

    private static string StableFolder(string remoteUrl)
    {
        // A filesystem-safe, collision-resistant folder name per remote (the URL can contain characters that are not
        // valid in a path), so each repo's commits cache under their own directory.
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(remoteUrl));
        return Convert.ToHexStringLower(hash)[..16];
    }

    private static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        // Delete in place if the filesystem cooperates. A node runs its cache on a container overlay filesystem,
        // where removing a directory that holds many small files (a .git object store) can transiently fail with
        // "Directory not empty" (ENOTEMPTY): the kernel finishes unlinking the children after the parent rmdir is
        // attempted, so a retry succeeds once the pending unlinks settle.
        if (TryPurgeDirectory(path))
        {
            return;
        }

        // Still not gone after retrying (a file is genuinely held open, or the overlay is being stubborn). A
        // leftover partial checkout must never wedge a run, so move the tree aside instead. A rename to a sibling
        // name on the same volume is atomic and immune to ENOTEMPTY, which frees the original path for a clean
        // re-clone even if the moved copy cannot be removed yet; the moved copy is then purged best-effort.
        var abandoned = path + ".stale-" + Guid.NewGuid().ToString("N");
        Directory.Move(path, abandoned);
        TryPurgeDirectory(abandoned);
    }

    /// <summary>
    /// Deletes <paramref name="path"/> and everything under it, retrying to absorb the transient
    /// "Directory not empty" / sharing-violation races that a container overlay filesystem raises while it settles
    /// pending unlinks. Returns true if the tree is gone, false if it still could not be removed after retrying.
    /// </summary>
    private static bool TryPurgeDirectory(string path)
    {
        const int maxAttempts = 6;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // Already gone (an earlier attempt's delete raced the filesystem, or it never existed): nothing to do.
                if (!Directory.Exists(path))
                {
                    return true;
                }

                // A git working tree contains read-only objects under .git; clear the attribute before deleting.
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    var attributes = File.GetAttributes(file);
                    if (attributes.HasFlag(FileAttributes.ReadOnly))
                    {
                        File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                    }
                }

                Directory.Delete(path, recursive: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= maxAttempts)
                {
                    return false;
                }

                // Back off a little longer each attempt to let the filesystem finish the outstanding unlinks.
                Thread.Sleep(25 * attempt);
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            DeleteDirectory(path);
        }
        catch (IOException)
        {
            // Best-effort cleanup; a locked file is left for the OS / next attempt.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>A node-runtime failure (for example a git materialization that could not produce the requested commit).</summary>
public sealed class SqlFlowNodeException : Exception
{
    public SqlFlowNodeException(string message)
        : base(message)
    {
    }

    public SqlFlowNodeException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
