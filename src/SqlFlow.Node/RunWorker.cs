using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SqlFlow.Core;
using SqlFlow.Core.Compute;
using SqlFlow.Core.Ingestion;
using SqlFlow.Core.Model;
using SqlFlow.Core.Runs;
using SqlFlow.Core.Secrets;
using SqlFlow.Dispatch;
using SqlFlow.Dispatch.Protocol;
using SqlFlow.Execution;
using SqlFlow.Orchestration;
using SqlFlow.Yaml;

namespace SqlFlow.Node;

/// <summary>How a node runs: the pools it serves, how much it executes at once, how long it parks a poll, how long
/// a stop lets in-flight work finish, and what an operator restart request should do to the host.</summary>
public sealed class RunWorkerOptions
{
    /// <summary>The pools this node serves alongside untargeted runs (an empty list = untargeted only).</summary>
    public IReadOnlyList<string> Pools { get; init; } = [];

    /// <summary>How many runs execute at once on this node (minimum 1).</summary>
    public int MaxConcurrentRuns { get; init; } = RunWorker.DefaultMaxConcurrentRuns;

    /// <summary>How many compute tasks execute at once on this node (minimum 1).</summary>
    public int MaxConcurrentComputeTasks { get; init; } = RunWorker.DefaultMaxConcurrentComputeTasks;

    /// <summary>How long each poll asks the dispatcher to hold it when nothing is available. Also the node's heartbeat
    /// cadence while saturated, so it must stay well inside the dispatcher's lease.</summary>
    public TimeSpan PollWait { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a stopping node keeps executing the runs it already holds before severing them; zero severs
    /// at once. Keep it under the orchestrator's termination grace period.</summary>
    public TimeSpan DrainTimeout { get; init; } = RunWorker.DefaultDrainTimeout;

    /// <summary>Invoked once when the dispatcher relays an operator's restart request: the host wires it to a
    /// graceful stop (drain, then exit) so the orchestrator recreates the replica. Null means restarts are ignored.</summary>
    public Func<CancellationToken, Task>? OnRestartRequested { get; init; }
}

/// <summary>
/// The compute-node runtime: it polls the dispatcher for work through an <see cref="INodeTransport"/> (in-process on
/// the control plane's own node, HTTP from a standalone <c>sqlflow worker</c>), executes up to a bounded number of
/// handed-out runs concurrently, each on its own DI scope, through the shared <see cref="DocumentExecutor"/>
/// (identical to a CLI run), and reports each outcome back under the hand-out's fence. The dispatcher owns
/// placement; the node owns execution and never touches the queue. Everything a run needs beyond the hand-out (the
/// snapshotted YAML, the lineage facts its watermark and landing reset depend on) travels over the same protocol,
/// and the run's live trace streams back over it, so a node needs no catalog connection at all. Each node resolves
/// every credential from its own environment, so nothing sensitive travels through the protocol.
/// </summary>
/// <remarks>
/// Robustness: one run's failure never tears down the loop or its sibling runs (per-run try/catch drives the run
/// to a terminal outcome report and continues); a poll error (the control plane unreachable, a passive replica)
/// is logged and retried with jittered backoff, and the calls a run makes while executing retry the same way
/// inside a bounded budget. Every poll renews the leases of what the node holds; a run whose lease the dispatcher
/// revoked (it lapsed and was requeued) is aborted at once, since another node may be executing it. On shutdown
/// the node stops polling for work and lets the in-flight runs finish, still polling to keep their leases alive,
/// or, if the drain window expires, severs them and lets the dispatcher requeue them.
/// </remarks>
public sealed partial class RunWorker : IDisposable
{
    /// <summary>The default bound on how many handed-out runs a node executes at once.</summary>
    public const int DefaultMaxConcurrentRuns = 4;

    /// <summary>The default bound on how many COMPUTE TASKS a node executes at once. Deliberately its own small
    /// gate, separate from the run gate: compute tasks are interactive (an operator browsing a datasource in the
    /// GUI), so a node saturated with long flow runs must still answer them promptly, and a burst of browsing must
    /// never starve flow execution of its slots.</summary>
    public const int DefaultMaxConcurrentComputeTasks = 2;

    /// <summary>How long a stopping node keeps executing the work it has ALREADY been handed before severing it. A
    /// stop is routine and frequent in an autoscaled fleet - the scaler reclaims a replica, a revision swaps, an
    /// operator restarts a node - and it means "stop taking work and finish what you hold", never "drop it".
    /// Severing a run records no outcome at all, so it is recovered only by the dispatcher's lease expiry, which
    /// consumes one of the run's <see cref="DispatchOptions.MaxExecutionAttempts"/> executions and repeats all of
    /// its work; a run unlucky enough to be caught by three stops is then failed outright and blamed for dying,
    /// though nothing was ever wrong with it. Draining is what keeps a scale-in from manufacturing those failures.
    /// The default sits under the ten-minute termination grace the worker's container app declares, so the drain
    /// ends on the node's own terms with an outcome recorded, rather than being cut off mid-statement by the
    /// platform's kill.</summary>
    public static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromMinutes(9);

    /// <summary>How often the drain re-polls (renewing leases, observing cancels) while it waits.</summary>
    private static readonly TimeSpan DrainPollInterval = TimeSpan.FromSeconds(5);

    /// <summary>The floor and ceiling of the jittered backoff between failed polls.</summary>
    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(20);

    /// <summary>How long a best-effort terminal report (a failure or a cancel, made after the run's own token may
    /// already be tripped) may keep retrying on its own deadline.</summary>
    private static readonly TimeSpan TerminalReportBudget = TimeSpan.FromMinutes(2);

    /// <summary>How long the leaving poll may take, retries included. It is sent after the drain, inside the platform's
    /// termination grace period (the default drain and this together stay under the ten minutes the worker's
    /// deployment declares), so it never holds the exit for long.</summary>
    internal static readonly TimeSpan LeaveBudget = TimeSpan.FromSeconds(30);

    /// <summary>The waits between leaving-poll attempts refused as retryable: a quarter of a minute in all, so the
    /// goodbye rides out a dispatch hand-over. A deployment swaps the control plane and its workers together, and the
    /// replica taking over dispatch retries the ownership lease only every
    /// <see cref="DispatchOptions.OwnershipRenewSeconds"/> (10 by default); waits that end sooner would leave the
    /// workers of every deployment listed offline.</summary>
    internal static readonly TimeSpan[] LeaveWaits =
    [
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8),
    ];

    private readonly IServiceProvider _services;
    private readonly INodeTransport _transport;
    private readonly DocumentExecutor _executor;
    private readonly TimeProvider _clock;
    private readonly ILogger<RunWorker> _logger;
    private readonly string _node;
    private readonly string? _version = typeof(RunWorker).Assembly.GetName().Version?.ToString();
    private readonly GitMaterializer _materializer = new();

    // The pools this node serves, set once in RunAsync and reported on every poll.
    private IReadOnlyList<string> _pools = [];

    // The moment this incarnation started, stamped once in RunAsync and reported on every poll so the dispatcher
    // relays only restart requests newer than it: a stale request left on the node row never bounces the
    // replacement, and a same-name restart can never loop.
    private DateTime _startedUtc;

    private Func<CancellationToken, Task>? _onRestartRequested;

    // Set the first time a restart is initiated so the stop fires exactly once, even across the several polls that
    // may elapse while the drain completes.
    private int _restartInitiated;

    // Set once a dispatcher has answered a poll from this node: only then does a fleet view list it, and only then is
    // there anything for the leaving poll to take off.
    private int _answered;

    // What this node executes at once, set once in RunAsync and reported on every poll, the drain's included: a node
    // finishing what it holds has no slot free, but it is no smaller than it was.
    private int _runSlots;
    private int _taskSlots;

    // The runs this node is executing, keyed by run id: each with its own cancellation source (linked to the abort
    // token) and the attempt its hand-out carried (the fence every outcome report presents, and what the poll
    // reports as held so the lease is renewed). An operator cancel or a revoked lease trips the source, which
    // aborts the in-flight statement. Concurrent because the poll loop registers while executing tasks remove.
    private readonly ConcurrentDictionary<Guid, HeldRunState> _running = new();

    // The compute tasks this node is executing, with the same per-item cancellation discipline.
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _runningTasks = new();

    // Released whenever a run or task slot frees, so a poll parked with no free slots is re-issued at once with
    // the new capacity instead of waiting out its wait; one-slot because a single re-poll covers any number of
    // frees.
    private readonly SemaphoreSlim _slotFreed = new(0, 1);

    /// <summary>Creates the node runtime. <paramref name="identity"/> is the name the node polls under; without one
    /// (the control plane's own node, a test) it is this machine's name.</summary>
    public RunWorker(
        IServiceProvider services, INodeTransport transport, DocumentExecutor executor, TimeProvider clock,
        ILogger<RunWorker> logger, NodeIdentity? identity = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _services = services;
        _transport = transport;
        _executor = executor;
        _clock = clock;
        _logger = logger;
        _node = (identity ?? NodeIdentity.Machine()).Name;
    }

    /// <summary>This node's identity (the name it was given, else its machine name), stamped on every run it is handed
    /// so its work is attributable and recoverable.</summary>
    public string NodeName => _node;

    /// <summary>
    /// Runs the node until <paramref name="stoppingToken"/> is cancelled: poll the dispatcher, execute what it hands
    /// out, report outcomes, repeat. <paramref name="stoppingToken"/> stops this node TAKING work; it does not sever
    /// what the node is already executing. Once it trips, the in-flight runs keep going (and the node keeps polling
    /// with no free slots, so their leases stay alive and the dispatcher never mistakes a draining node for a dead
    /// one) for up to <see cref="RunWorkerOptions.DrainTimeout"/>. Only when that window expires are the survivors
    /// cancelled and left for the dispatcher's lease expiry to requeue. Last, the node tells the dispatcher it is
    /// leaving, so it comes off the fleet view instead of being listed offline.
    /// </summary>
    public async Task RunAsync(RunWorkerOptions options, CancellationToken stoppingToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxConcurrentRuns, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxConcurrentComputeTasks, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.DrainTimeout, TimeSpan.Zero);

        _startedUtc = _clock.GetUtcNow().UtcDateTime;
        _onRestartRequested = options.OnRestartRequested;
        _runSlots = options.MaxConcurrentRuns;
        _taskSlots = options.MaxConcurrentComputeTasks;
        _pools = options.Pools.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Distinct(StringComparer.Ordinal).ToList();
        var pollWait = TimeSpan.FromSeconds(Math.Clamp((int)options.PollWait.TotalSeconds, 1, NodeProtocol.MaxWaitSeconds));

        // The abort token for work this node has already been handed. Deliberately NOT linked to stoppingToken: a
        // stop means "stop taking work", and the run keeps executing so it can report its own outcome. This source
        // trips only when the drain window below expires (or at once when the caller granted no window), which is
        // the one case where a run is abandoned mid-flight for the dispatcher to requeue.
        using var abortCts = new CancellationTokenSource();
        using var gate = new SemaphoreSlim(options.MaxConcurrentRuns, options.MaxConcurrentRuns);
        using var computeGate = new SemaphoreSlim(options.MaxConcurrentComputeTasks, options.MaxConcurrentComputeTasks);
        var inFlight = new ConcurrentDictionary<Guid, Task>();
        var computeInFlight = new ConcurrentDictionary<Guid, Task>();
        var backoff = MinBackoff;

        while (!stoppingToken.IsCancellationRequested)
        {
            var freeRuns = gate.CurrentCount;
            var freeTasks = computeGate.CurrentCount;
            try
            {
                var response = await PollAsync(
                    freeRuns, freeTasks, pollWait, allowSlotWake: freeRuns == 0 && freeTasks == 0, stoppingToken)
                    .ConfigureAwait(false);
                Volatile.Write(ref _answered, 1);
                backoff = MinBackoff;
                // Applying the answer sits inside the same guard as the poll: nothing that happens to one response
                // (a signal for a run that finished in the meantime, a launch that fails) may ever end the loop,
                // because on the control plane's own node this loop is a hosted service and its fault stops the host.
                await ApplyAsync(response, options.MaxConcurrentRuns, gate, computeGate, inFlight, computeInFlight, abortCts.Token, stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (SlotFreedException)
            {
                continue; // a slot freed while a saturated poll was parked: re-poll with the new capacity at once
            }
            catch (Exception ex)
            {
                // The dispatcher is unreachable or not the owner right now (or an answer could not be applied):
                // back off with jitter and try again. Held leases outlive several failed polls, so a brief
                // control-plane blip never loses work. A refusal from a replica that does not own dispatch is
                // routine behind a load balancer and is logged as such; anything else is an error worth a look.
                if (NodeTransportException.IsRetryable(ex))
                {
                    LogPollRetry(SecretHygiene.RedactedMessage(ex), (int)backoff.TotalSeconds);
                }
                else
                {
                    LogPollError(SecretHygiene.RedactedMessage(ex), (int)backoff.TotalSeconds);
                }

                if (!await DelayAsync(backoff, stoppingToken).ConfigureAwait(false))
                {
                    break;
                }

                backoff = TimeSpan.FromMilliseconds(Math.Min(MaxBackoff.TotalMilliseconds, backoff.TotalMilliseconds * 2));
            }
        }

        // Shutdown: no more work is taken; now DRAIN the work this node already holds so each run reports its own
        // outcome instead of being abandoned. The tasks never fault (the execute wrappers catch everything), so
        // this cannot throw, and it keeps both gates alive until every slot is released.
        var pending = inFlight.Values.Concat(computeInFlight.Values).ToArray();
        if (pending.Length > 0)
        {
            await DrainInFlightAsync(pending, options.DrainTimeout, abortCts).ConfigureAwait(false);
        }

        await LeaveAsync().ConfigureAwait(false);
    }

    /// <summary>The stopping node's last poll, once the drain is over: it says the node is leaving, so the dispatcher
    /// takes it off the fleet view at once rather than listing it offline until <c>Dispatch:NodeRetentionHours</c>
    /// prunes it. It reports what the node still holds, which after the drain is nothing (every execution has ended,
    /// finished or severed), and a dispatcher keeps a node that reports work on the view. Best-effort on its own short
    /// budget, since the stopping token is tripped and the platform's grace period is running: a node that cannot say
    /// goodbye is pruned like one that crashed, and that is logged, never thrown.</summary>
    private async Task LeaveAsync()
    {
        if (Volatile.Read(ref _answered) == 0)
        {
            // No dispatcher ever answered this node (the control plane's own node on a replica that never owned
            // dispatch, say), so no fleet view lists it and there is nothing to take off.
            return;
        }

        var request = BuildRequest(0, 0, 0) with { Leaving = true };
        try
        {
            using var cts = new CancellationTokenSource(LeaveBudget);
            await DispatcherRetry
                .RunAsync(
                    LeaveWaits,
                    ct => _transport.PollAsync(request, ct),
                    (ex, wait) => LogLeaveRetry(SecretHygiene.RedactedMessage(ex), (int)wait.TotalSeconds),
                    cts.Token)
                .ConfigureAwait(false);
            LogLeft();
        }
        catch (Exception ex)
        {
            LogLeaveFailed(SecretHygiene.RedactedMessage(ex));
        }
    }

    /// <summary>One poll with the node's current capacity and holdings. When <paramref name="allowSlotWake"/> is set
    /// (the node reported no free slots, so the dispatcher cannot hand anything out on this call) a freed slot
    /// cancels the parked poll and surfaces as <see cref="SlotFreedException"/>, so the loop re-polls with the new
    /// capacity at once; a poll that reported free slots is never cancelled, because a hand-out may be in flight.</summary>
    private async Task<NodePollResponse> PollAsync(
        int freeRuns, int freeTasks, TimeSpan pollWait, bool allowSlotWake, CancellationToken ct)
    {
        var request = BuildRequest(freeRuns, freeTasks, (int)pollWait.TotalSeconds);
        if (!allowSlotWake)
        {
            return await _transport.PollAsync(request, ct).ConfigureAwait(false);
        }

        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var poll = _transport.PollAsync(request, pollCts.Token);
        var wake = _slotFreed.WaitAsync(pollCts.Token);
        var first = await Task.WhenAny(poll, wake).ConfigureAwait(false);
        if (first == poll)
        {
            await pollCts.CancelAsync().ConfigureAwait(false);
            await ObserveAsync(wake).ConfigureAwait(false);
            return await poll.ConfigureAwait(false);
        }

        await pollCts.CancelAsync().ConfigureAwait(false);
        try
        {
            // The poll may still have answered in the same instant (with signals, never with work): honor it.
            return await poll.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SlotFreedException();
        }
    }

    private NodePollRequest BuildRequest(int freeRuns, int freeTasks, int waitSeconds)
        => new(
            _node, _version, _pools, _runSlots, freeRuns, _taskSlots, freeTasks,
            _running.Select(r => new HeldRun(r.Key, r.Value.Attempt)).ToList(),
            _runningTasks.Keys.ToList(), _startedUtc, waitSeconds);

    /// <summary>Acts on a poll's answer: trips the cancellation of every run or task the operator asked to cancel and
    /// of every one whose lease was revoked, honors a restart request, and launches the handed-out work.</summary>
    private async Task ApplyAsync(
        NodePollResponse response, int runSlots, SemaphoreSlim gate, SemaphoreSlim computeGate,
        ConcurrentDictionary<Guid, Task> inFlight, ConcurrentDictionary<Guid, Task> computeInFlight,
        CancellationToken abortCt, CancellationToken stoppingToken)
    {
        foreach (var runId in response.CancelRuns)
        {
            if (_running.TryGetValue(runId, out var held))
            {
                LogCancelling(runId);
                await TryCancelAsync(held.Cancellation).ConfigureAwait(false);
            }
        }

        foreach (var runId in response.RevokedRuns)
        {
            if (_running.TryGetValue(runId, out var held))
            {
                LogRevoked(runId, held.Attempt);
                held.Revoked = true;
                await TryCancelAsync(held.Cancellation).ConfigureAwait(false);
            }
        }

        foreach (var taskId in response.CancelTasks)
        {
            if (_runningTasks.TryGetValue(taskId, out var cts))
            {
                LogTaskCancelling(taskId);
                await TryCancelAsync(cts).ConfigureAwait(false);
            }
        }

        foreach (var taskId in response.RevokedTasks)
        {
            if (_runningTasks.TryGetValue(taskId, out var cts))
            {
                LogTaskRevoked(taskId);
                await TryCancelAsync(cts).ConfigureAwait(false);
            }
        }

        if (response.RestartRequested)
        {
            await MaybeHonorRestartAsync(stoppingToken).ConfigureAwait(false);
        }

        foreach (var task in response.Tasks)
        {
            // The dispatcher never hands out more than the free slots the poll reported, and only this loop takes
            // slots, so the wait here is satisfied at once; it is a wait rather than a check so a miscount could
            // never execute over capacity.
            await computeGate.WaitAsync(abortCt).ConfigureAwait(false);
            var execution = ExecuteHandedTaskAsync(task, computeGate, abortCt);
            computeInFlight[task.TaskId] = execution;
            _ = execution.ContinueWith(
                _ => computeInFlight.TryRemove(task.TaskId, out Task? _),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        foreach (var run in response.Runs)
        {
            // A run that takes the node to itself holds every slot, so the polls while it executes report none free and the
            // dispatcher hands this node nothing beside it. It is handed out only when every slot was free, so these waits
            // are satisfied at once as well.
            var slots = run.Spec.WholeNode ? runSlots : 1;
            await TakeSlotsAsync(gate, slots, abortCt).ConfigureAwait(false);
            var execution = ExecuteHandedRunAsync(run, gate, slots, abortCt);
            inFlight[run.RunId] = execution;
            _ = execution.ContinueWith(
                _ => inFlight.TryRemove(run.RunId, out Task? _),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Waits out the work this node already holds after it stopped taking new work, so a routine stop (an autoscaler
    /// reclaiming the replica, a revision swap, an operator restart) costs no run its progress: each in-flight run
    /// finishes and reports its own outcome. The node keeps polling throughout (with no free slots), so its leases
    /// stay alive and the dispatcher leaves the draining work alone rather than requeueing runs that are about to
    /// complete.
    /// <para>Bounded by <paramref name="drainTimeout"/>: a node cannot drain forever, because the platform that asked
    /// it to stop will eventually kill it outright, and a run severed by that kill is strictly worse off than one
    /// cancelled here (the same requeue, minus the log line saying why). When the window expires the survivors are
    /// cancelled through <paramref name="abort"/> and left for the dispatcher's lease expiry. Operator cancels are
    /// still observed while waiting, so a drain can never trap a run an operator has asked to kill.</para>
    /// </summary>
    /// <param name="pending">The in-flight run and compute-task executions to wait on. They never fault (their
    /// execute wrappers catch everything), so this never throws.</param>
    /// <param name="drainTimeout">How long to keep waiting; <see cref="TimeSpan.Zero"/> severs at once.</param>
    /// <param name="abort">The source every in-flight execution runs under, tripped when the window expires.</param>
    /// <remarks>Internal for the test suite; only <see cref="RunAsync"/> calls it in production.</remarks>
    internal async Task DrainInFlightAsync(Task[] pending, TimeSpan drainTimeout, CancellationTokenSource abort)
    {
        var all = Task.WhenAll(pending);
        if (drainTimeout <= TimeSpan.Zero)
        {
            await abort.CancelAsync().ConfigureAwait(false);
            await all.ConfigureAwait(false);
            return;
        }

        LogDraining(pending.Length, (int)drainTimeout.TotalSeconds);
        var deadline = _clock.GetUtcNow() + drainTimeout;
        while (!all.IsCompleted)
        {
            var remaining = deadline - _clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                LogDrainTimedOut((int)drainTimeout.TotalSeconds);
                await abort.CancelAsync().ConfigureAwait(false);
                break;
            }

            // CancellationToken.None on the delay: the whole point of the drain is that it outlives the stop signal,
            // so nothing here may abandon the wait early.
            var slice = remaining < DrainPollInterval ? remaining : DrainPollInterval;
            await Task.WhenAny(all, Task.Delay(slice, CancellationToken.None)).ConfigureAwait(false);
            await HeartbeatAsync(abort.Token).ConfigureAwait(false);
        }

        await all.ConfigureAwait(false);
        LogDrained();
    }

    /// <summary>A poll that takes no work: renews the leases of what this node holds and observes cancels and
    /// revocations. It reports the node's real capacity with no slot free, so the fleet view keeps showing what the
    /// node executes at once while it finishes (a zero there read as a node with no slots at all). Best-effort, never
    /// throws (a failed poll is logged; the next one retries), and skipped while the node holds nothing.</summary>
    private async Task HeartbeatAsync(CancellationToken ct)
    {
        if (_running.IsEmpty && _runningTasks.IsEmpty)
        {
            return;
        }

        try
        {
            var request = BuildRequest(freeRuns: 0, freeTasks: 0, waitSeconds: 0);
            var response = await _transport.PollAsync(request, ct).ConfigureAwait(false);
            foreach (var runId in response.CancelRuns.Concat(response.RevokedRuns))
            {
                if (_running.TryGetValue(runId, out var held))
                {
                    LogCancelling(runId);
                    await TryCancelAsync(held.Cancellation).ConfigureAwait(false);
                }
            }

            foreach (var taskId in response.CancelTasks.Concat(response.RevokedTasks))
            {
                if (_runningTasks.TryGetValue(taskId, out var cts))
                {
                    LogTaskCancelling(taskId);
                    await TryCancelAsync(cts).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The drain window expired; nothing more to renew.
        }
        catch (Exception ex) when (NodeTransportException.IsRetryable(ex))
        {
            LogPollRetry(SecretHygiene.RedactedMessage(ex), (int)DrainPollInterval.TotalSeconds);
        }
        catch (Exception ex)
        {
            LogPollError(SecretHygiene.RedactedMessage(ex), (int)DrainPollInterval.TotalSeconds);
        }
    }

    /// <summary>Honors an operator's restart request relayed by the dispatcher: logs and invokes the host's
    /// graceful-stop callback exactly once. The callback drives the same shutdown a SIGTERM would, so the loop stops
    /// taking work, drains its in-flight runs and exits, after which the orchestrator recreates the replica. A caller
    /// that supplied no callback simply never restarts.</summary>
    private async Task MaybeHonorRestartAsync(CancellationToken ct)
    {
        if (_onRestartRequested is null || Interlocked.Exchange(ref _restartInitiated, 1) != 0)
        {
            return;
        }

        LogRestartRequested();
        try
        {
            await _onRestartRequested(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The callback drove the shutdown it was meant to; nothing more to do.
        }
        catch (Exception ex)
        {
            LogPollError(SecretHygiene.RedactedMessage(ex), 0);
        }
    }

    /// <summary>Trips an in-flight item's cancellation, tolerating the item having finished in the meantime: the
    /// execute wrapper removes the item from its map and then disposes the source, and a poll answer composed a
    /// moment earlier can still name it. A finished item has nothing left to abort, so that is not an error.</summary>
    private static async Task TryCancelAsync(CancellationTokenSource cancellation)
    {
        if (cancellation.IsCancellationRequested)
        {
            return;
        }

        try
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The item ended between the lookup and this cancel.
        }
    }

    private static async Task<bool> DelayAsync(TimeSpan backoff, CancellationToken ct)
    {
        // Jitter spreads a fleet's retries after a control-plane restart, so hundreds of nodes do not stampede the
        // successor in the same instant.
        var jittered = backoff + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 500));
        try
        {
            await Task.Delay(jittered, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task ObserveAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The wake wait was cancelled because the poll answered first; nothing to observe.
        }
    }

    private void SignalSlotFreed()
    {
        try
        {
            _slotFreed.Release();
        }
        catch (SemaphoreFullException)
        {
            // A re-poll is already pending; one covers any number of freed slots.
        }
    }

    /// <summary>Makes one of the calls a run needs (a flow version, its lineage context, its outcome), retrying under
    /// <see cref="DispatcherRetry"/> while the dispatcher is momentarily unreachable or not the owner: a hand-over
    /// or a restart is ridden out, and a lasting outage surfaces as the last failure once <paramref name="waits"/>
    /// are spent.</summary>
    private Task<T> CallDispatcherAsync<T>(
        Guid id, string what, TimeSpan[] waits, Func<CancellationToken, Task<T>> call, CancellationToken ct)
        => DispatcherRetry.RunAsync(
            waits, call,
            (ex, wait) => LogSupportRetry(id, what, SecretHygiene.RedactedMessage(ex), (int)wait.TotalSeconds), ct);

    /// <summary>Delivers a run's outcome under the fence, retrying while the dispatcher is unreachable or not the
    /// owner. Returns null when the report could not be delivered within the budget: nothing is reported then, so
    /// the run's lease lapses, the dispatcher requeues it and the next execution's result stands. A completed run is
    /// never reported failed because of a transport problem; a failure the dispatcher itself answers (a rejected
    /// request) still propagates, because that is a fault in the report, not in the path.</summary>
    private async Task<RunOutcomeStatus?> ReportRunOutcomeAsync(Guid runId, RunOutcomeRequest request, CancellationToken ct)
    {
        try
        {
            var status = await CallDispatcherAsync(
                runId, "outcome", DispatcherRetry.OutcomeWaits,
                token => _transport.ReportRunOutcomeAsync(runId, request, token), ct).ConfigureAwait(false);
            if (status == RunOutcomeStatus.StaleClaim)
            {
                // The lease lapsed and the run was requeued (and possibly handed out again) out from under this
                // node while it executed: the fence dropped this report, the successor execution's outcome is
                // authoritative, and the flow's idempotent load makes the double execution harmless. Loud in the
                // log because it means this node's polls went unanswered for the whole lease.
                LogStaleClaim(runId, request.Attempt);
            }

            return status;
        }
        catch (Exception ex) when (NodeTransportException.IsRetryable(ex))
        {
            LogOutcomeUndeliverable(runId, request.Attempt, request.Outcome.ToString(), SecretHygiene.RedactedMessage(ex));
            return null;
        }
    }

    /// <summary>The compute-task twin of <see cref="ReportRunOutcomeAsync"/>: null when undeliverable, in which case
    /// the task's lease lapses and the dispatcher requeues it.</summary>
    private async Task<bool?> ReportTaskOutcomeAsync(Guid taskId, TaskOutcomeRequest request, CancellationToken ct)
    {
        try
        {
            var recorded = await CallDispatcherAsync(
                taskId, "task outcome", DispatcherRetry.OutcomeWaits,
                token => _transport.ReportTaskOutcomeAsync(taskId, request, token), ct).ConfigureAwait(false);
            if (!recorded)
            {
                LogTaskStale(taskId);
            }

            return recorded;
        }
        catch (Exception ex) when (NodeTransportException.IsRetryable(ex))
        {
            LogTaskOutcomeUndeliverable(taskId, request.Outcome.ToString(), SecretHygiene.RedactedMessage(ex));
            return null;
        }
    }

    // ------------------------------------------------------------------------------------------ execution -------

    /// <summary>Executes one handed-out run on its own DI scope and releases the concurrency slot when the run
    /// reaches its end state. Never throws: an abort (the drain window expired) leaves the run for the dispatcher's
    /// lease expiry, and every other failure has already been reported (best-effort) by <see cref="RunHandedAsync"/>,
    /// so one run can never kill the loop or a sibling run.</summary>
    /// <summary>Takes <paramref name="slots"/> run slots, giving back the ones it took when it is cancelled part way.</summary>
    /// <remarks>Internal for the test suite.</remarks>
    internal static async Task TakeSlotsAsync(SemaphoreSlim gate, int slots, CancellationToken ct)
    {
        var taken = 0;
        try
        {
            for (; taken < slots; taken++)
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (taken > 0)
        {
            gate.Release(taken);
            throw;
        }
    }

    private async Task ExecuteHandedRunAsync(RunHandout handout, SemaphoreSlim gate, int slots, CancellationToken abortCt)
    {
        // A per-run source linked to the abort token: an operator cancel or a revoked lease trips only this one
        // (aborting just this run), while an expired drain trips every run through the link. Registered before
        // execution so a cancel arriving the instant after the hand-out is still observed. Disposed only after the
        // run ends, so a late cancel never races a disposed source.
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(abortCt);
        var held = new HeldRunState(handout.Attempt, runCts);
        _running[handout.RunId] = held;
        try
        {
            await using var scope = _services.CreateAsyncScope();
            await RunHandedAsync(scope.ServiceProvider, handout, held, abortCt, runCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (abortCt.IsCancellationRequested)
        {
            // The drain window expired and severed this run mid-flight: its lease lapses and the dispatcher requeues it.
        }
        catch (Exception ex)
        {
            // RunHandedAsync reports run failures (and operator cancels) itself; this guards the scope plumbing around it.
            LogRunError(handout.RunId, SecretHygiene.RedactedMessage(ex));
        }
        finally
        {
            _running.TryRemove(handout.RunId, out _);
            gate.Release(slots);
            SignalSlotFreed();
        }
    }

    /// <summary>Executes one handed-out compute task on its own DI scope and releases the slot when it reaches its
    /// end state. Never throws, mirroring <see cref="ExecuteHandedRunAsync"/>.</summary>
    private async Task ExecuteHandedTaskAsync(TaskHandout handout, SemaphoreSlim gate, CancellationToken abortCt)
    {
        using var taskCts = CancellationTokenSource.CreateLinkedTokenSource(abortCt);
        _runningTasks[handout.TaskId] = taskCts;
        try
        {
            await using var scope = _services.CreateAsyncScope();
            await RunHandedTaskAsync(scope.ServiceProvider, handout, abortCt, taskCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (abortCt.IsCancellationRequested)
        {
            // The drain window expired and severed the task: its lease lapses and the dispatcher requeues it.
        }
        catch (Exception ex)
        {
            LogTaskError(handout.TaskId, SecretHygiene.RedactedMessage(ex));
        }
        finally
        {
            _runningTasks.TryRemove(handout.TaskId, out _);
            gate.Release();
            SignalSlotFreed();
        }
    }

    /// <param name="scope">The task's own DI scope, never shared with another task.</param>
    /// <param name="handout">The handed-out task: its id and the spec the dispatcher resolved for it.</param>
    /// <param name="shutdownCt">The abort token: a trip (the drain window expired) leaves the task to the dispatcher.</param>
    /// <param name="taskCt">The per-task token (linked to shutdown): an operator cancel trips this alone, aborting
    /// the in-flight query so the task reports <c>cancelled</c> rather than lapsing.</param>
    private async Task RunHandedTaskAsync(
        IServiceProvider scope, TaskHandout handout, CancellationToken shutdownCt, CancellationToken taskCt)
    {
        var (taskId, spec) = (handout.TaskId, handout.Spec);
        var ct = shutdownCt;
        try
        {
            LogTaskStarting(taskId, spec.Operation, spec.SourceRef);

            // The spec's payload is data from the journal: parse AND re-validate it here, so a malformed or
            // hand-tampered payload fails the task with a precise message instead of reaching a provider. The
            // operations this host's modules registered are valid beside the built-in ones.
            var executor = scope.GetRequiredService<ComputeTaskExecutor>();
            ComputeTaskPayload payload;
            try
            {
                payload = ComputeTaskPayload.FromJson(spec.ArgumentsJson, executor.RegisteredOperations);
            }
            catch (SqlFlowException ex)
            {
                await TryReportTaskAsync(taskId, TaskOutcomeKind.Failed, SecretHygiene.RedactedMessage(ex), null).ConfigureAwait(false);
                return;
            }
            // The executor runs under the per-task token so an operator cancel aborts only the in-flight query,
            // while the outcome report below stays on the shutdown token (a late cancel never corrupts it).
            var resultJson = await executor.ExecuteAsync(payload, taskCt).ConfigureAwait(false);

            var recorded = await ReportTaskOutcomeAsync(
                taskId, new TaskOutcomeRequest(_node, TaskOutcomeKind.Succeeded, null, resultJson), ct).ConfigureAwait(false);
            if (recorded == true)
            {
                LogTaskSucceeded(taskId, spec.Operation);
            }
        }
        catch (OperationCanceledException) when (shutdownCt.IsCancellationRequested)
        {
            // Shutdown: the task is left for the dispatcher's lease expiry to requeue.
            throw;
        }
        catch (Exception) when (taskCt.IsCancellationRequested && !shutdownCt.IsCancellationRequested)
        {
            // The operator cancelled (or the lease was revoked): the per-task token tripped and aborted the in-flight
            // query (surfaced as OperationCanceledException or a provider exception). Report 'cancelled', not 'failed'.
            LogTaskCancelled(taskId);
            await TryReportTaskAsync(taskId, TaskOutcomeKind.Cancelled, null, null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A failed task (unreachable source, bad object, provider error) must never kill the node: report it
            // terminal (best-effort) and continue.
            LogTaskError(taskId, SecretHygiene.RedactedMessage(ex));
            await TryReportTaskAsync(taskId, TaskOutcomeKind.Failed, SecretHygiene.RedactedMessage(ex), null).ConfigureAwait(false);
        }
    }

    private async Task TryReportTaskAsync(Guid taskId, TaskOutcomeKind outcome, string? error, string? resultJson)
    {
        try
        {
            // The original token may be tripped (or the failure a control-plane blip): an independent deadline
            // bounds the retries, so the task is still reported terminal wherever the dispatcher is reachable.
            using var cts = new CancellationTokenSource(TerminalReportBudget);
            await ReportTaskOutcomeAsync(taskId, new TaskOutcomeRequest(_node, outcome, error, resultJson), cts.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogTaskOutcomeUndeliverable(taskId, outcome.ToString(), SecretHygiene.RedactedMessage(ex));
        }
    }

    /// <param name="scope">The run's own DI scope, never shared with another run.</param>
    /// <param name="handout">The run's id (the orchestrator-assigned id the trigger returned), the hand-out's
    /// attempt (the fencing token every call for the run presents, so if the lease lapses and the dispatcher
    /// requeues this run out from under a node presumed dead, that node's late reports are dropped instead of
    /// clobbering the successor execution's), and the spec the dispatcher resolved from the catalog.</param>
    /// <param name="held">The node's registration of the run, which records whether its lease was revoked.</param>
    /// <param name="shutdownCt">The abort token: it trips only when a stopping node's drain window expired, and the
    /// run is then left for the lease expiry (never reported terminal), so severed work is never lost.</param>
    /// <param name="runCt">The per-run token (linked to shutdown): an operator cancel trips this alone, aborting the
    /// flow's in-flight statement so the run is reported <c>cancelled</c> rather than requeued.</param>
    private async Task RunHandedAsync(
        IServiceProvider scope, RunHandout handout, HeldRunState held, CancellationToken shutdownCt, CancellationToken runCt)
    {
        var (runId, attempt, run) = (handout.RunId, handout.Attempt, handout.Spec);
        var ct = shutdownCt;
        try
        {
            if (run.RepoId is not { } repoId)
            {
                await FailAsync(runId, attempt, "the run is not attributed to a repository.", ct).ConfigureAwait(false);
                return;
            }

            // Repo.Name and Pipeline.RelativePath are required columns on their tables, so a null in the spec can
            // only mean the control plane's left join found no row: the repo or pipeline has since left the catalog.
            if (run.RepoName is not { } repoName || run.PipelineRelativePath is not { } relativePath)
            {
                await FailAsync(runId, attempt, "the run's repository or pipeline is no longer in the catalog.", ct).ConfigureAwait(false);
                return;
            }

            string flowRoot;
            // Where the executed document came from, said once as the first event of the run's trace: which commit (or
            // snapshot, or synced copy) and which folder its sibling files are read from. A run that reads a data file
            // out of the repository reads the copy in that folder, so this is what tells an operator why a file they
            // just edited was or was not the one the run saw.
            string origin;
            // Snapshot-first: the enqueue stamped the run with the content hash of the exact YAML to execute and
            // staged that version in the catalog, so the node fetches it once through the protocol, writes it into
            // its local version cache and runs it with no git access at all. This is what keeps a schedule fanning
            // out a whole batch from storming the git remote with clones (the failure mode: the remote answers a
            // burst of authenticated fetches with throttling, which libgit2 surfaces as "too many redirects or
            // authentication replays"). The git materialization below remains the fallback for a run that carries no
            // snapshot (enqueued before the snapshot model, or its flow embeds a literal credential), a pruned
            // version, and a document that needs the surrounding repo tree (a relative local source/target/repository
            // path, or SQL module files).
            var snapshotRoot = !string.IsNullOrWhiteSpace(run.FlowVersionHash)
                ? await TryStageSnapshotAsync(scope, runId, run.FlowVersionHash, relativePath, ct).ConfigureAwait(false)
                : null;
            // (The stage, the context call below and the outcome report all retry a refusal from a replica that does
            // not own dispatch, so a control plane behind a load balancer is transparent to the run.)
            if (snapshotRoot is not null)
            {
                flowRoot = snapshotRoot;
                var version = run.FlowVersionHash![..Math.Min(12, run.FlowVersionHash!.Length)];
                origin = string.IsNullOrWhiteSpace(run.CommitSha)
                    ? $"executing repository '{repoName}' from the catalog's snapshot of the flow file (version {version})"
                    : $"executing commit {run.CommitSha} of repository '{repoName}' from the catalog's snapshot of the flow file (version {version})";
            }
            else if (!string.IsNullOrWhiteSpace(run.CommitSha))
            {
                // SHA-pinned: run the exact committed version, materialized from the repo's remote (reproducible,
                // and works even on a node with no locally synced copy of this flow).
                if (string.IsNullOrWhiteSpace(run.RepoRemoteUrl))
                {
                    await FailAsync(runId, attempt,
                        $"run is pinned to commit '{run.CommitSha}' but repository '{repoName}' has no remote URL to materialize from.", ct).ConfigureAwait(false);
                    return;
                }

                // The git credential comes from the repo's registered source (matched by name in the spec), whose
                // stored ${...} reference points at the vault/env holding the token; a repo synced by the CLI with
                // no source falls back to the host environment. The node fetches the secret itself: it is the
                // mobile execution engine that resolves what it needs, and only the reference travelled through
                // the protocol.
                var resolver = scope.GetRequiredService<ISecretResolver>();
                var credentials = await GitMaterializer
                    .ResolveCredentialsAsync(resolver, run.CredentialReference, run.CredentialUsername, run.RepoRemoteUrl, GitAccess.Read, ct)
                    .ConfigureAwait(false);
                flowRoot = _materializer.Materialize(run.RepoRemoteUrl, run.CommitSha, credentials, ct);
                LogMaterialized(runId, repoName, run.CommitSha);
                origin = $"executing commit {run.CommitSha} of repository '{repoName}', checked out at {flowRoot}";
            }
            else
            {
                // Unpinned: run from the node's locally synced repo path (the default).
                if (string.IsNullOrWhiteSpace(run.RepoRootPath))
                {
                    await FailAsync(runId, attempt, $"repository '{repoName}' has no synced root path on this node.", ct).ConfigureAwait(false);
                    return;
                }

                flowRoot = run.RepoRootPath;
                origin = $"executing repository '{repoName}' as it stands in {flowRoot} (no commit pinned)";
            }

            var flowFile = Path.GetFullPath(Path.Combine(flowRoot, relativePath));
            if (!File.Exists(flowFile))
            {
                await FailAsync(runId, attempt, $"the flow file for '{run.FlowName}' was not found on this node.", ct).ConfigureAwait(false);
                return;
            }

            LogStarting(runId, run.FlowName, repoName);

            var documents = scope.GetRequiredService<YamlDocumentLoader>();
            var document = DocumentLoader.Load(documents, flowFile, message => LogHygiene(runId, message));

            // The handed-out run id is the orchestrator-assigned id: the engine stamps it on the run and its
            // artifact, so the run records under exactly the id the trigger returned. Run-log echo stays null
            // (server side). The run's substitution parameters (the built-in backfill) travel from the spec into
            // the engine here: the one handoff point, shared by every flow kind.
            var parameters = run.Parameters;
            if (!parameters.IsDefault)
            {
                LogParameters(runId, parameters.Describe());
            }

            // Downstream-anchored watermark (the default for every incremental flow): the flow reads its
            // high-water MAX from the next durable table in the lineage chain (the ods/silver table it feeds), not
            // its own target, so deleting rows there re-opens the window and the source is re-pulled. Bronze is
            // driven by what silver holds. Whether the flow participates is decided here, next to the parsed
            // document; the table itself is resolved by the control plane, where the catalog's lineage graph is
            // available (neither the engine tier nor this node has a catalog). A null result (no lineage, an
            // ambiguous chain, or a direct CLI run) leaves the probe on the flow's own target. Both flow kinds that
            // carry an incremental watermark participate: file flows (FlowRunner) and relational ingestion flows
            // (IngestionFlowRunner).
            var (incrementalWatermark, ownSchema, ownName) = document switch
            {
                IngestionFlowDocument ing when ing.Document.Flow.Incremental.IsIncremental
                    => (true, ing.Document.Flow.Target.Table.Schema, ing.Document.Flow.Target.Table.Name),
                FileFlowDocument fileDoc when fileDoc.Flow.Incremental is { FullLoad: false }
                    => (true, fileDoc.Flow.Target.Schema, fileDoc.Flow.Target.Table),
                _ => (false, string.Empty, string.Empty),
            };

            // Landing-reset verdict (load.resetWhenConsolidated, on by default): a chained landing (bronze)
            // table is pure staging, so once every flow that directly reads its typed view has completed a
            // successful run after this flow's last successful load, the engine may truncate it before this
            // run's load. One hop only, by design: delivery to the NEXT phase (silver) frees the landing table;
            // whether anything further downstream ran is irrelevant. The verdict needs the catalog's lineage graph
            // and run ledger, so the control plane computes it; null (no consumers in the lineage, or a
            // non-participating flow) leaves the landing table alone without comment.
            var landingResetCandidate = document is FileFlowDocument landingDoc
                && landingDoc.Flow.Load is { Mode: LoadMode.Append, ResetWhenConsolidated: true }
                && landingDoc.Flow.Inference.GeneratesView;
            var (targetSchema, targetTable) = document is FileFlowDocument targetDoc
                ? (targetDoc.Flow.Target.Schema, targetDoc.Flow.Target.Table)
                : (ownSchema, ownName);

            // Whether the landing flow is declared incremental (for a file document, the same fact that makes it
            // a watermark participant above). A plain run of such a flow lands only its delta, so a bounded
            // backfill of it may reset under the normal gate; a flow that re-lands its whole selection on every
            // run keeps its rows through a bounded run.
            var incrementalLanding = landingResetCandidate && incrementalWatermark;

            RelationalObject? watermarkSourceTable = null;
            LandingReset? landingReset = null;
            if (incrementalWatermark || landingResetCandidate)
            {
                var context = await CallDispatcherAsync(
                    runId, "context", DispatcherRetry.SupportWaits,
                    token => _transport.ResolveRunContextAsync(
                        runId,
                        new RunContextRequest(_node, attempt, targetSchema, targetTable, incrementalWatermark, landingResetCandidate, incrementalLanding),
                        token),
                    ct).ConfigureAwait(false);
                if (!context.Held)
                {
                    // The dispatcher no longer honors this node's lease (it lapsed and the run was requeued): there
                    // is nothing to execute on its behalf, and nothing to report, because the fence would drop it.
                    held.Revoked = true;
                    LogRevokedAborted(runId, attempt);
                    return;
                }

                watermarkSourceTable = context.WatermarkSourceTable;
                if (watermarkSourceTable is not null)
                {
                    LogDownstreamWatermark(runId, watermarkSourceTable.QualifiedName);
                }

                landingReset = context.LandingReset;
                if (landingReset is not null)
                {
                    LogLandingReset(runId, landingReset.Authorized ? "authorized" : "blocked", landingReset.Reason);
                }
            }

            // The node streams the run's generated SQL and its canonical events to the control plane live: as each
            // statement executes and as each event is published (a file read, a resolved watermark, a stage
            // summary) the feed batches them and posts them under the hand-out's fence, so the Statements and
            // Events views update while the run is still running and both streams survive even a mid-run crash.
            // The feed is disposed at the end of this block (posting every queued batch) BEFORE the outcome report
            // below, whose projection keeps these live rows and appends only the tail they missed: the artifact
            // stays authoritative.
            DocumentExecutionResult exec;
            await using (var trace = new NodeTraceFeed(_transport, runId, _node, attempt, _logger, shutdownCt))
            {
                var options = new DocumentExecutionOptions
                {
                    RunId = runId, Echo = null, Parameters = parameters, StatementSink = trace,
                    EventSink = trace, WatermarkSourceTable = watermarkSourceTable, LandingReset = landingReset,
                    Origin = origin,
                    // The commit the run is pinned to, which both the snapshot and the checkout above are that commit's.
                    Commit = string.IsNullOrWhiteSpace(run.CommitSha) ? null : run.CommitSha,
                    // The handed-out run's flow name selects WHICH flow of the document executes: for an ingestion
                    // document with an embedded healthCheck: block, the derived hc pipeline runs from the same file.
                    FlowName = run.FlowName,
                    // Who asked for the run (a person, or the schedule that fired it), so an executor can attribute
                    // what it does.
                    Actor = run.RequestedBy,
                    // Member runs beside this one, enqueued, read and cancelled under this hand-out's fence.
                    FanOut = new NodeRunFanOut(_transport, runId, _node, attempt, _logger),
                };
                // The executor runs under the per-run token: an operator cancel aborts the in-flight statement here
                // (and only here), while the surrounding bookkeeping stays on the shutdown token so a late cancel
                // never corrupts the outcome report.
                exec = await _executor.ExecuteAsync(document, flowFile, options, runCt).ConfigureAwait(false);
            }

            if (exec.RunDirectory is { } runDirectory)
            {
                var runJson = Path.Combine(runDirectory, "run.json");
                var artifact = await ReadArtifactAsync(runJson, ct).ConfigureAwait(false);
                var report = artifact.Json is not null
                    ? new RunOutcomeRequest(_node, attempt, RunOutcomeKind.Completed, null, artifact.Json)
                    : new RunOutcomeRequest(_node, attempt, RunOutcomeKind.Failed,
                        $"the run executed but its result could not be recorded: {artifact.Error}.", null);
                await ReportRunOutcomeAsync(runId, report, ct).ConfigureAwait(false);
            }
            else
            {
                // No artifact was written (an IO failure while writing the run history): report the outcome
                // directly so the run still reaches a terminal state.
                await FailAsync(runId, attempt, SecretHygiene.RedactedMessage(exec.Error ?? "the run produced no artifact."), ct).ConfigureAwait(false);
            }

            if (exec.Success)
            {
                LogSucceeded(runId, run.FlowName, exec.DurationSeconds);
            }
            else
            {
                LogFailed(runId, run.FlowName, SecretHygiene.RedactedMessage(exec.Error ?? "(no error message)"));
            }
        }
        catch (OperationCanceledException) when (shutdownCt.IsCancellationRequested)
        {
            // Shutdown cancelled this run mid-flight: leave it for the dispatcher's lease expiry to requeue.
            throw;
        }
        catch (Exception) when (runCt.IsCancellationRequested && !shutdownCt.IsCancellationRequested)
        {
            if (held.Revoked)
            {
                // The dispatcher revoked the lease (it lapsed and the run was requeued): there is nothing to report,
                // because the fence would drop it; the successor execution is authoritative.
                LogRevokedAborted(runId, attempt);
                return;
            }

            // The operator cancelled this run: the per-run token tripped and aborted the in-flight statement (which
            // SqlClient may surface as OperationCanceledException or a SqlException), so its transaction rolled back.
            // Report it 'cancelled' - not 'failed' - and continue.
            LogCancelled(runId);
            await TryReportRunAsync(runId, attempt, RunOutcomeKind.Cancelled, null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A failed run (bad flow, unreachable database, IO) must never kill the node: report it terminal
            // (best-effort) and continue.
            LogRunError(runId, SecretHygiene.RedactedMessage(ex));
            await TryReportRunAsync(runId, attempt, RunOutcomeKind.Failed, SecretHygiene.RedactedMessage(ex)).ConfigureAwait(false);
        }
    }

    /// <summary>Reads the run's artifact for the outcome report, refusing one over the protocol's size bound with a
    /// precise reason rather than shipping it.</summary>
    private static async Task<(string? Json, string? Error)> ReadArtifactAsync(string runJsonPath, CancellationToken ct)
    {
        try
        {
            var length = new FileInfo(runJsonPath).Length;
            if (length > NodeProtocol.MaxArtifactBytes)
            {
                return (null, $"the run artifact is {length} bytes, over the {NodeProtocol.MaxArtifactBytes}-byte limit");
            }

            return (await File.ReadAllTextAsync(runJsonPath, ct).ConfigureAwait(false), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, SecretHygiene.RedactedMessage(ex));
        }
    }

    // The staged-YAML version cache: one immutable directory per content hash, under the same per-user node cache
    // the git materializer writes its checkouts to. The "yaml" namespace can never collide with a repo directory
    // (those are keyed by a 16-char remote-URL hash). Stability matters: runs of the same version share the
    // directory, so the run history written next to the flow file accumulates across runs exactly as it does in a
    // per-commit git checkout.
    private static readonly string SnapshotCacheRoot = Path.Combine(GitMaterializer.DefaultCacheRoot, "yaml");

    /// <summary>
    /// Stages the run's snapshotted YAML version into the local version cache and returns the directory to execute
    /// from (the flow file lands at its repo-relative path beneath it, so the run-history anchor matches a git
    /// checkout's layout). The cache is content-addressed and consulted first, so a version this node has already
    /// staged costs no call at all; otherwise the text is fetched from the control plane over the node protocol.
    /// Returns null, sending the caller to the git materialization path, when the control plane has no such
    /// version, the document cannot execute from a bare snapshot (it references sibling repo files through a
    /// relative local path), the stored text does not parse (the git path reproduces the same load error the run
    /// would have reported before snapshots), or the cache directory cannot be written (logged; the git path is
    /// the still-correct degradation).
    /// </summary>
    private async Task<string?> TryStageSnapshotAsync(
        IServiceProvider scope, Guid runId, string contentHash, string relativePath, CancellationToken ct)
    {
        var versionRoot = Path.Combine(SnapshotCacheRoot, contentHash);
        var flowFile = Path.GetFullPath(Path.Combine(versionRoot, relativePath));

        string yaml;
        var cached = File.Exists(flowFile);
        if (cached)
        {
            try
            {
                yaml = await File.ReadAllTextAsync(flowFile, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogSnapshotStageFailed(runId, contentHash, SecretHygiene.RedactedMessage(ex));
                return null;
            }
        }
        else
        {
            var fetched = await CallDispatcherAsync(
                runId, "flow version", DispatcherRetry.SupportWaits,
                token => _transport.GetFlowVersionAsync(contentHash, token), ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(fetched))
            {
                return null; // the version is not staged; the commit pin still identifies the exact content in git
            }

            yaml = fetched;
        }

        // One probing parse decides executability from a bare snapshot; the run itself still loads through the
        // same DocumentLoader.Load path as every other execution mode (CLI file, git checkout).
        try
        {
            var documents = scope.GetRequiredService<YamlDocumentLoader>();
            if (RequiresRepoTree(documents.Parse(yaml, flowFile)))
            {
                return null;
            }
        }
        catch (SqlFlowException)
        {
            return null;
        }

        if (cached)
        {
            return versionRoot;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(flowFile)!);
            if (!File.Exists(flowFile))
            {
                // Content-addressed, so concurrent runs of the same version race benignly (identical bytes):
                // publish with a private temp write + move, so a torn write is never observed and a move that
                // loses the race just means a sibling run staged it first.
                var temp = flowFile + ".staging-" + Guid.NewGuid().ToString("N");
                try
                {
                    await File.WriteAllTextAsync(temp, yaml, ct).ConfigureAwait(false);
                    File.Move(temp, flowFile);
                }
                catch (IOException) when (File.Exists(flowFile))
                {
                    // A concurrent run published this version between the existence check and the move.
                }
                finally
                {
                    if (File.Exists(temp))
                    {
                        File.Delete(temp);
                    }
                }
            }

            LogSnapshotStaged(runId, contentHash);
            return versionRoot;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The local cache is unwritable (disk pressure, permissions): degrade to the git path, which needs no
            // pre-staged file, and say why so the slower clone is explainable from the log.
            LogSnapshotStageFailed(runId, contentHash, SecretHygiene.RedactedMessage(ex));
            return null;
        }
    }

    /// <summary>True when the document cannot execute from a bare single-file snapshot because it addresses
    /// sibling files in the repo tree: a relative local source location (a file flow reading committed sample
    /// data), a relative export target path, a copy flow's relative location, a relative source-control working directory, or
    /// the SQL module files a flow lists under <c>sqlModules:</c> (read beside the document when it loads). These resolve
    /// against the flow file's own directory, which only a full git materialization populates. Cloud URIs
    /// (<c>scheme://</c>) and absolute local paths resolve identically under either root and stay snapshot-safe.
    /// Internal for the test suite; only the staging path above calls it in production.</summary>
    internal static bool RequiresRepoTree(FlowDocument document)
        => document.SqlModules.Count > 0 || document switch
        {
            FileFlowDocument doc => IsLocalRelative(doc.Flow.Source.Location),
            ExportFlowDocument doc => IsLocalRelative(doc.Document.Flow.TrgPath),
            CopyFlowDocument doc => doc.Flow.Steps.Any(s => IsLocalRelative(s.Source.Location) || IsLocalRelative(s.Target.Location)),
            SourceControlFlowDocument doc => IsLocalRelative(doc.Document.Flow.Repository.WorkingDirectory),
            RegisteredFlowDocument doc => doc.RequiresRepoTree,
            _ => false,
        };

    private static bool IsLocalRelative(string? path)
        => !string.IsNullOrWhiteSpace(path)
           && !path.Contains("://", StringComparison.Ordinal)
           && !Path.IsPathRooted(path);

    // Every outcome report below presents the hand-out's fence (this node's name + the attempt): if the lease lapsed
    // and the dispatcher requeued the run in the meantime (this node was presumed dead), the report is dropped and the
    // successor execution's outcome stands - a stale report must lose to the fence, never race it.
    private Task FailAsync(Guid runId, int attempt, string error, CancellationToken ct)
        => ReportRunOutcomeAsync(runId, new RunOutcomeRequest(_node, attempt, RunOutcomeKind.Failed, error, null), ct);

    private async Task TryReportRunAsync(Guid runId, int attempt, RunOutcomeKind outcome, string? error)
    {
        try
        {
            // The original cancellation token may be tripped (or the failure may have been a transport blip): an
            // independent deadline bounds the retries, so the run is still reported terminal wherever the dispatcher
            // is reachable.
            using var cts = new CancellationTokenSource(TerminalReportBudget);
            await ReportRunOutcomeAsync(runId, new RunOutcomeRequest(_node, attempt, outcome, error, null), cts.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogOutcomeUndeliverable(runId, attempt, outcome.ToString(), SecretHygiene.RedactedMessage(ex));
        }
    }

    public void Dispose() => _slotFreed.Dispose();

    /// <summary>A run this node holds: the attempt its hand-out carried, its cancellation, and whether the dispatcher
    /// revoked its lease (so an abort is not reported as an operator cancel).</summary>
    private sealed class HeldRunState(int attempt, CancellationTokenSource cancellation)
    {
        public int Attempt { get; } = attempt;

        public CancellationTokenSource Cancellation { get; } = cancellation;

        public bool Revoked { get; set; }
    }

    /// <summary>Raised inside the poll loop when a slot freed while a saturated poll was parked, so the loop re-polls
    /// with the new capacity at once. Never escapes <see cref="RunAsync"/>.</summary>
    private sealed class SlotFreedException : Exception
    {
        public SlotFreedException()
            : base("a slot freed while the poll was parked.")
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId}: materialized repo '{Repo}' at commit {CommitSha}.")]
    private partial void LogMaterialized(Guid runId, string repo, string commitSha);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId}: staged flow version {ContentHash} from the control plane's snapshot (no git access needed).")]
    private partial void LogSnapshotStaged(Guid runId, string contentHash);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {RunId}: could not stage flow version {ContentHash} into the local cache ({Error}); falling back to git materialization.")]
    private partial void LogSnapshotStageFailed(Guid runId, string contentHash, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {RunId}: the {What} call could not reach the dispatcher ({Error}); retrying in about {WaitSeconds}s.")]
    private partial void LogSupportRetry(Guid runId, string what, string error, int waitSeconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId}: substitution parameters applied: {Parameters}.")]
    private partial void LogParameters(Guid runId, string parameters);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId}: watermark anchored to downstream table {Table} (incremental.watermarkFromDownstream).")]
    private partial void LogDownstreamWatermark(Guid runId, string table);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId}: landing reset {Verdict} (load.resetWhenConsolidated): {Reason}.")]
    private partial void LogLandingReset(Guid runId, string verdict, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId} starting: flow '{FlowName}' in repo '{Repo}'.")]
    private partial void LogStarting(Guid runId, string flowName, string repo);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId} succeeded: flow '{FlowName}' in {DurationSeconds}s.")]
    private partial void LogSucceeded(Guid runId, string flowName, double durationSeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {RunId} failed: flow '{FlowName}': {Error}")]
    private partial void LogFailed(Guid runId, string flowName, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId}: operator cancel observed; aborting the in-flight statement.")]
    private partial void LogCancelling(Guid runId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {RunId}: lease at attempt {Attempt} revoked by the dispatcher (it lapsed and the run was requeued); aborting this execution.")]
    private partial void LogRevoked(Guid runId, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {RunId}: execution at attempt {Attempt} aborted after its lease was revoked; no outcome reported, the successor execution is authoritative.")]
    private partial void LogRevokedAborted(Guid runId, int attempt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId} cancelled by operator; reported cancelled.")]
    private partial void LogCancelled(Guid runId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run {RunId} threw and was reported failed: {Error}")]
    private partial void LogRunError(Guid runId, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Dispatcher poll error: {Error} (retrying in about {BackoffSeconds}s)")]
    private partial void LogPollError(string error, int backoffSeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dispatcher unavailable for polling: {Error} (retrying in about {BackoffSeconds}s)")]
    private partial void LogPollRetry(string error, int backoffSeconds);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run {RunId}: the {Outcome} outcome at attempt {Attempt} could not be delivered to the dispatcher after retries ({Error}). Nothing was reported: the lease lapses, the dispatcher requeues the run, and the next execution's result stands.")]
    private partial void LogOutcomeUndeliverable(Guid runId, int attempt, string outcome, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Compute task {TaskId}: the {Outcome} outcome could not be delivered to the dispatcher after retries ({Error}). Nothing was reported: the lease lapses and the dispatcher requeues the task.")]
    private partial void LogTaskOutcomeUndeliverable(Guid taskId, string outcome, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stopping: no longer taking work; draining {Count} in-flight item(s) so each reports its own outcome (up to {DrainSeconds}s).")]
    private partial void LogDraining(int count, int drainSeconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Drained: every in-flight item finished and reported its outcome.")]
    private partial void LogDrained();

    [LoggerMessage(Level = LogLevel.Information, Message = "Told the dispatcher this node is leaving; it comes off the fleet view rather than being listed offline.")]
    private partial void LogLeft();

    [LoggerMessage(Level = LogLevel.Information, Message = "Dispatcher unavailable for the leaving poll: {Error} (retrying in about {WaitSeconds}s)")]
    private partial void LogLeaveRetry(string error, int waitSeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not tell the dispatcher this node is leaving ({Error}); it stays listed offline until the control plane's Dispatch:NodeRetentionHours prunes it.")]
    private partial void LogLeaveFailed(string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Drain window of {DrainSeconds}s expired with work still in flight; cancelling it. Each severed run's lease lapses and the dispatcher requeues it, which consumes one of its execution attempts. Raise the drain window, or the platform's termination grace period, if this recurs.")]
    private partial void LogDrainTimedOut(int drainSeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {RunId}: outcome report dropped by the fence (attempt {Attempt}): the run was requeued out from under this node while it executed, so the successor execution's outcome is authoritative. This node's polls went unanswered for the whole lease; check for control-plane connectivity gaps or a paused container.")]
    private partial void LogStaleClaim(Guid runId, int attempt);

    [LoggerMessage(Level = LogLevel.Information, Message = "The control plane asked this node to stop (an operator restart, or a managed worker leaving); draining in-flight work and exiting.")]
    private partial void LogRestartRequested();

    [LoggerMessage(Level = LogLevel.Information, Message = "Compute task {TaskId} starting: {Operation} against {SourceRef}.")]
    private partial void LogTaskStarting(Guid taskId, string operation, string sourceRef);

    [LoggerMessage(Level = LogLevel.Information, Message = "Compute task {TaskId} succeeded ({Operation}).")]
    private partial void LogTaskSucceeded(Guid taskId, string operation);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Compute task {TaskId}: outcome report dropped; the task no longer belonged to this node.")]
    private partial void LogTaskStale(Guid taskId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Compute task {TaskId}: operator cancel observed; aborting the in-flight query.")]
    private partial void LogTaskCancelling(Guid taskId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Compute task {TaskId}: lease revoked by the dispatcher; aborting this execution.")]
    private partial void LogTaskRevoked(Guid taskId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Compute task {TaskId} cancelled by operator; reported cancelled.")]
    private partial void LogTaskCancelled(Guid taskId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Compute task {TaskId} threw and was reported failed: {Error}")]
    private partial void LogTaskError(Guid taskId, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {RunId}: {Message}")]
    private partial void LogHygiene(Guid runId, string message);
}
