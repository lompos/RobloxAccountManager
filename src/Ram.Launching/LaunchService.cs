using Ram.Core;

namespace Ram.Launching;

/// <summary>Runs the serialized client launch queue and coordinates client monitoring.</summary>
public sealed partial class LaunchService : ILaunchService
{
    private static readonly TimeSpan ProcessPollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan ProcessGracePeriod = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TrayTakeoverPeriod = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan VisibleWindowRequired = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan VerificationPause = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan NetworkRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultRateLimitDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaximumRateLimitDelay = TimeSpan.FromSeconds(300);
    private static readonly TimeSpan SecurityMessageAfter = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan RejoinResetAfterInGame = TimeSpan.FromMinutes(2);
    private static string DisconnectedMessage => L.T("Disconnected.");
    private static string NoRejoinReasonMessage => L.T("This account was opened on another device or in another window.");
    private static string NoRejoinReasonHint => L.T("End the other session and launch the account again.");
    private static string SecurityMessage => L.T("Not in a game yet. Look at the Roblox window, a security check may be waiting there.");
    private static string UnexpectedMessage => L.T("An unexpected error occurred while starting the client.");
    private static string UnexpectedHint => L.T("Try again or restart the app.");
    private static string ClientDidNotStartMessage => L.T("The Roblox client did not start or its window did not appear.");
    private static string ClientDidNotStartHint => L.T("Try again. If that does not help, open Roblox once from the website so it can update.");
    private static string GuardMessage => L.T("A Roblox window opened outside the app blocks launching several accounts.");
    private static string GuardHint => L.T("Close the window yourself or click “Close Roblox and continue” at the top. Then launch again.");
    private static string GuardMissingMessage => L.T("The guard for launching several accounts is not running.");
    private static string GuardMissingHint => L.T("Restart the app. If that does not help, check whether antivirus software is blocking it.");
    private static string RejoinStoppedMessage => L.T("Auto-rejoin stopped: too many failed attempts in a row.");
    private static string RejoinStoppedHint => L.T("Check your internet connection and then launch the account yourself.");

    private readonly ILaunchAccountSource _source;
    private readonly IRobloxApi _api;
    private readonly ILaunchUriBuilder _uriBuilder;
    private readonly IInstanceGuard _guard;
    private readonly IRobloxProcesses _processes;
    private readonly IClientLogWatcher _logs;
    private readonly RobloxConfig _config;
    private readonly TimeProvider _time;
    /// <summary>Runs right before a client starts, when no idle client can overwrite the Roblox settings any more.</summary>
    private readonly Action? _beforeStart;
    private readonly Queue<WorkItem> _frontQueue = new();
    private readonly Queue<WorkItem> _queue = new();
    private readonly object _queueSync = new();
    private readonly SemaphoreSlim _queueSignal = new(0);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _sync = new();
    private readonly object _eventSync = new();
    private Task _eventTail = Task.CompletedTask;
    private readonly Dictionary<Guid, ClientState> _states = new();
    private readonly Task _workerTask;
    private readonly Task _monitorTask;
    private long _lastLaunchTimeMs = long.MinValue;
    private DateTimeOffset? _lastStartAt;
    private int _disposed;

    public LaunchService(
        ILaunchAccountSource source,
        IRobloxApi api,
        ILaunchUriBuilder uriBuilder,
        IInstanceGuard guard,
        IRobloxProcesses processes,
        IClientLogWatcher logs,
        RobloxConfig config,
        TimeProvider? time = null,
        Action? beforeStart = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _uriBuilder = uriBuilder ?? throw new ArgumentNullException(nameof(uriBuilder));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _processes = processes ?? throw new ArgumentNullException(nameof(processes));
        _logs = logs ?? throw new ArgumentNullException(nameof(logs));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _time = time ?? TimeProvider.System;
        _beforeStart = beforeStart;
        _workerTask = Task.Run(WorkerLoopAsync);
        _monitorTask = Task.Run(MonitorLoopAsync);
    }

    public event Action<AccountStateChange>? StateChanged;

    public IReadOnlyDictionary<Guid, int> RunningClients
    {
        get
        {
            lock (_sync)
            {
                return _states.Values
                    .Where(state => state.Process is not null && state.Status is AccountStatus.ClientOpen or AccountStatus.InGame)
                    .ToDictionary(state => state.Id, state => state.Process!.Pid);
            }
        }
    }

    public void Enqueue(IReadOnlyList<Guid> accountIds, LaunchTarget? target)
    {
        ArgumentNullException.ThrowIfNull(accountIds);
        if (Volatile.Read(ref _disposed) != 0) return;

        var publications = new List<AccountStateChange>();
        var items = new List<WorkItem>();
        lock (_sync)
        {
            foreach (var accountId in accountIds)
            {
                if (!_states.TryGetValue(accountId, out var state))
                {
                    state = new ClientState(accountId);
                    _states.Add(accountId, state);
                }

                var running = state.Process is not null && state.Status is AccountStatus.ClientOpen or AccountStatus.InGame;
                if (state.Queued || state.Launching || state.WaitingRejoin || running)
                {
                    if (state.Status is AccountStatus.ClientOpen or AccountStatus.InGame)
                        publications.Add(CurrentChange(state));
                    continue;
                }

                state.Generation++;
                var generation = state.Generation;
                state.Account = SafeGetAccount(accountId);
                state.Session = null;
                state.Process = null;
                state.RejoinTarget = null;
                state.HasRejoinTarget = false;
                state.LaunchTimeMs = null;
                state.Queued = true;
                state.Launching = false;
                state.WaitingRejoin = false;
                state.StopRequested = false;
                state.NoRejoin = false;
                state.RejoinClosing = false;
                state.WasInGame = state.PresenceConfirmed = false;
                state.NotInGameChecks = 0;
                state.MissingSince = null;
                state.ClientOpenSince = null;
                state.InGameSince = null;
                state.RejoinAttempt = 0;
                state.IsRestored = false;
                state.LeftByUser = false;
                state.Teleporting = false;
                state.SuppressRejoin = false;
                state.LastJoinedPlaceId = null;
                state.RejoinLaunch = false;
                state.CloseTask = null;
                state.OriginalTarget = null;
                state.OriginalTargetKnown = false;
                state.Policy.Reset();
                state.RejoinCancellation?.Cancel();
                SetStateLocked(state, AccountStatus.Queued);
                publications.Add(CurrentChange(state));
                items.Add(new WorkItem(accountId, generation, false, 0, target));
            }
        }

        foreach (var item in items) EnqueueWorkItem(item, false);
        foreach (var publication in publications) Publish(publication);
    }

    public void CancelQueue()
    {
        var publications = new List<AccountStateChange>();
        lock (_sync)
        {
            foreach (var state in _states.Values)
            {
                if (!state.Queued && !state.WaitingRejoin) continue;
                if (state.Launching) continue;
                state.Generation++;
                state.Queued = false;
                state.WaitingRejoin = false;
                state.StopRequested = true;
                state.NoRejoin = true;
                state.RejoinCancellation?.Cancel();
                state.Account = SafeGetAccount(state.Id);
                SetStateLocked(state, BaseStatus(state.Account));
                publications.Add(CurrentChange(state));
            }
        }
        foreach (var publication in publications) Publish(publication);
    }

    public async Task StopAsync(Guid accountId)
    {
        RobloxProcess? processToClose = null;
        AccountStateChange? publication = null;
        lock (_sync)
        {
            if (!_states.TryGetValue(accountId, out var state)) return;
            state.Generation++;
            state.Queued = false;
            state.WaitingRejoin = false;
            state.StopRequested = true;
            state.NoRejoin = true;
            state.RejoinClosing = false;
            state.RejoinCancellation?.Cancel();
            state.LaunchCancellation?.Cancel();
            state.Launching = false;
            state.LaunchCancellation = null;
            state.CloseTask = null;
            processToClose = state.Process;
            state.Process = null;
            state.MissingSince = null;
            state.Account = SafeGetAccount(accountId);
            SetStateLocked(state, BaseStatus(state.Account));
            publication = CurrentChange(state);
        }

        if (processToClose is not null) await CloseSafelyAsync(processToClose).ConfigureAwait(false);
        Publish(publication);
    }

    public bool IsRunning(Guid accountId)
    {
        lock (_sync)
        {
            return _states.TryGetValue(accountId, out var state) &&
                   state.Process is not null && state.Status is AccountStatus.ClientOpen or AccountStatus.InGame;
        }
    }

    /// <summary>The interface has no account list; use the overload below for restoration.</summary>
    public Task RestoreAsync(CancellationToken ct = default) => Task.CompletedTask;

    public async Task RestoreAsync(IReadOnlyList<Account> accounts, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        ct.ThrowIfCancellationRequested();
        IReadOnlyList<RobloxProcess> processes;
        try
        {
            processes = _processes.List();
        }
        catch
        {
            return;
        }

        var publications = new List<AccountStateChange>();
        foreach (var account in accounts)
        {
            ct.ThrowIfCancellationRequested();
            var matches = processes
                .Where(process => !process.IsTrayClient && process.BrowserTrackerId == account.BrowserTrackerId)
                .OrderByDescending(process => process.StartedAt)
                .ThenByDescending(process => process.Pid)
                .ToArray();
            if (matches.Length == 0) continue;
            var process = matches[0];
            RobloxSession? session = null;
            var sessionExpired = false;
            try
            {
                session = await _source.GetSessionAsync(account.Id, ct).WaitAsync(ct).ConfigureAwait(false);
            }
            catch (RamException exception) when (exception.Code == ErrorCode.SessionExpired)
            {
                sessionExpired = true;
            }
            catch
            {
                // A restored window is still useful without a presence session.
            }

            lock (_sync)
            {
                if (!_states.TryGetValue(account.Id, out var state))
                {
                    state = new ClientState(account.Id);
                    _states.Add(account.Id, state);
                }
                if (state.Launching || state.Queued || state.WaitingRejoin) continue;
                if (state.Process is not null && SameProcess(state.Process, process) &&
                    state.Status is AccountStatus.ClientOpen or AccountStatus.InGame)
                {
                    state.Account = account.Clone();
                    if (session is not null) state.Session = session;
                    continue;
                }
                state.Generation++;
                state.Account = account.Clone();
                state.Session = session;
                state.Process = process;
                state.LaunchTimeMs = process.LaunchTimeMs;
                state.OriginalTarget = null;
                state.OriginalTargetKnown = false;
                state.IsRestored = true;
                state.RejoinTarget = null;
                state.HasRejoinTarget = false;
                state.LastJoinedPlaceId = null;
                state.Queued = false;
                state.Launching = false;
                state.WaitingRejoin = false;
                state.StopRequested = false;
                state.NoRejoin = sessionExpired;
                state.RejoinClosing = false;
                state.WasInGame = state.PresenceConfirmed = false;
                state.NotInGameChecks = 0;
                state.MissingSince = null;
                state.ClientOpenSince = _time.GetUtcNow();
                state.InGameSince = null;
                state.RejoinAttempt = 0;
                state.RejoinLaunch = false;
                state.LeftByUser = false;
                state.Teleporting = false;
                state.SuppressRejoin = false;
                state.CloseTask = null;
                state.Policy.Reset();
                state.RejoinCancellation?.Cancel();
                var change = SetStateLocked(state, AccountStatus.ClientOpen);
                if (change is not null) publications.Add(change);
            }
        }
        foreach (var publication in publications) Publish(publication);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel();
        try
        {
            await Task.WhenAll(_workerTask, _monitorTask).ConfigureAwait(false);
        }
        catch
        {
            // Disposal is best effort; individual loops already contain their failures.
        }
        _lifetime.Dispose();
        _queueSignal.Dispose();
    }

    private async Task WorkerLoopAsync()
    {
        while (true)
        {
            WorkItem? item = null;
            try
            {
                await _queueSignal.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                lock (_queueSync)
                {
                    if (_frontQueue.Count > 0) item = _frontQueue.Dequeue();
                    else if (_queue.Count > 0) item = _queue.Dequeue();
                }
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                continue;
            }
            if (item is null) continue;

            try
            {
                await ProcessItemAsync(item).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // ProcessItemAsync normally handles account errors. This is a final guard
                // so that an unexpected failure cannot terminate the queue loop.
                await FailItemUnexpectedAsync(item).ConfigureAwait(false);
            }
        }
    }

    private async Task ProcessItemAsync(WorkItem item)
    {
        ClientState? state;
        lock (_sync)
        {
            if (!_states.TryGetValue(item.AccountId, out state) || state == null) return;
        }

        // The disconnect delay and closing the old client run in parallel. A due
        // rejoin still waits for that close before it can call Start.
        if (item.CloseTask is not null)
        {
            try
            {
                using var closeWaitCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, item.CancellationToken);
                await item.CloseTask.WaitAsync(closeWaitCancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                return;
            }
        }

        lock (_sync)
        {
            if (state.Generation != item.Generation || state.StopRequested) return;
            if (item.IsRejoin)
            {
                if (!state.WaitingRejoin || state.RejoinAttempt != item.Attempt) return;
                state.WaitingRejoin = false;
                state.RejoinCancellation?.Cancel();
                state.RejoinLaunch = true;
            }
            else if (!state.Queued)
            {
                return;
            }
            state.Queued = false;
            state.Launching = true;
            state.CloseTask = null;
        }

        using var launchCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        lock (_sync)
        {
            if (state.Generation == item.Generation) state.LaunchCancellation = launchCancellation;
        }
        var launchToken = launchCancellation.Token;
        var rateLimitRetries = 0;
        var networkRetried = false;
        try
        {
            while (true)
            {
                try
                {
                    await LaunchCoreAsync(state, item, launchToken).ConfigureAwait(false);
                    return;
                }
                catch (GuardBlockedException exception)
                {
                    HandleGuardBlocked(state, exception.State);
                    return;
                }
                catch (RamException exception) when (exception.Code == ErrorCode.RateLimited && rateLimitRetries < 3)
                {
                    rateLimitRetries++;
                    var delay = RateLimitDelay(exception.RetryAfter);
                    await PublishRateLimitWaitAsync(state, item, delay).ConfigureAwait(false);
                    await Task.Delay(delay, _time, launchToken).ConfigureAwait(false);
                }
                catch (RamException exception) when (exception.Code == ErrorCode.NetworkUnavailable && !networkRetried && !item.IsRejoin)
                {
                    networkRetried = true;
                    await PublishNetworkRetryAsync(state, item).ConfigureAwait(false);
                    await Task.Delay(NetworkRetryDelay, _time, launchToken).ConfigureAwait(false);
                }
                catch (RamException exception)
                {
                    await HandleLaunchErrorAsync(state, item, exception, launchToken).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (IsStale(state, item) || launchToken.IsCancellationRequested || _lifetime.IsCancellationRequested)
                {
                    return;
                }
                catch
                {
                    await HandleUnexpectedLaunchErrorAsync(state, item).ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (OperationCanceledException) when (launchToken.IsCancellationRequested || IsStale(state, item))
        {
            return;
        }
        catch
        {
            await HandleUnexpectedLaunchErrorAsync(state, item).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                if (state.Generation == item.Generation)
                {
                    state.Launching = false;
                    state.LaunchCancellation = null;
                }
            }
        }
    }

    private async Task LaunchCoreAsync(ClientState state, WorkItem item, CancellationToken launchToken)
    {
        var account = SafeGetAccount(state.Id);
        if (account is null)
        {
            SetBaseFromSource(state, item);
            return;
        }
        if (item.IsRejoin && (!_source.Settings.AutoRejoin || account.SessionExpired))
        {
            SetBaseFromSource(state, item);
            return;
        }

        var guardState = await _guard.EnsureActiveAsync(launchToken).WaitAsync(launchToken).ConfigureAwait(false);
        if (guardState != GuardState.Active) throw new GuardBlockedException(guardState);
        ThrowIfStale(state, item, launchToken);

        AccountStateChange? launchingChange;
        lock (_sync)
        {
            if (state.Generation != item.Generation || state.StopRequested) throw new OperationCanceledException(launchToken);
            state.Account = account;
            launchingChange = SetStateLocked(state, AccountStatus.Launching);
        }
        Publish(launchingChange);

        var session = await _source.GetSessionAsync(state.Id, launchToken).WaitAsync(launchToken).ConfigureAwait(false);
        ThrowIfStale(state, item, launchToken);
        lock (_sync) state.Session = session;

        var target = item.IsRejoin ? item.Target : item.Target ?? account.DefaultTarget;
        if (target is not null) target = await _api.ResolveTargetAsync(session, target, launchToken).WaitAsync(launchToken).ConfigureAwait(false);
        ThrowIfStale(state, item, launchToken);
        lock (_sync)
        {
            if (!item.IsRejoin)
            {
                state.OriginalTarget = target;
                state.OriginalTargetKnown = target is not null;
            }
            state.RejoinTarget = item.IsRejoin ? item.Target : target;
            state.HasRejoinTarget = state.RejoinTarget is not null;
        }

        await WaitForLaunchPauseAsync(launchToken).ConfigureAwait(false);
        ThrowIfStale(state, item, launchToken);
        await CloseIdleTrayClientsAsync(launchToken).ConfigureAwait(false);
        try { _beforeStart?.Invoke(); }
        catch (Exception) { } // Optional settings never stop a launch.
        ThrowIfStale(state, item, launchToken);

        // No await is allowed between the one-time ticket and Start. The process
        // snapshot is synchronous and is still taken before the client starts.
        var ticket = await _api.GetAuthTicketAsync(session, launchToken).WaitAsync(launchToken).ConfigureAwait(false);
        var beforeStart = _processes.List();
        var launchTime = NextLaunchTimeMs();
        var launchUri = _uriBuilder.Build(ticket, target, account.BrowserTrackerId, launchTime);
        lock (_sync)
        {
            ThrowIfStale(state, item, launchToken);
            state.LaunchTimeMs = launchTime;
            _lastStartAt = _time.GetUtcNow();
        }
        _processes.Start(launchUri);
        ticket = null;
        launchUri = null;

        await WaitForClientAsync(state, item, launchTime, beforeStart, _lifetime.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// When its window closes, Roblox starts itself again without a window. That client would take over the
    /// next launch, so there would be no process of our own. It is idle, and Roblox needs it for nothing else.
    /// </summary>
    private async Task CloseIdleTrayClientsAsync(CancellationToken ct)
    {
        var assigned = AssignedProcesses(Guid.Empty);
        var idle = _processes.List().Where(process =>
            process.IsTrayClient && !process.HasVisibleWindow && !assigned.Pids.Contains(process.Pid)).ToArray();
        await Task.WhenAll(idle.Select(CloseSafelyAsync)).WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task WaitForClientAsync(
        ClientState state,
        WorkItem item,
        long launchTime,
        IReadOnlyList<RobloxProcess> beforeStart,
        CancellationToken ct)
    {
        var startedAt = _time.GetUtcNow();
        var deadline = startedAt + StartupTimeout;
        var beforeKeys = beforeStart.Select(ProcessKey).ToHashSet();
        var visibleBefore = beforeStart.Where(process => process.HasVisibleWindow).Select(ProcessKey).ToHashSet();
        var assigned = AssignedProcesses(state.Id);
        RobloxProcess? current = null;
        var hadMatch = false;
        DateTimeOffset? missingSince = null;
        DateTimeOffset? visibleSince = null;
        DateTimeOffset? stoppedAt = null;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var now = _time.GetUtcNow();
            // A new generation also means that this launch was stopped, even if the account was queued again since.
            bool stopRequested;
            lock (_sync) stopRequested = state.StopRequested || state.Generation != item.Generation;
            if (stopRequested)
            {
                stoppedAt ??= now;
                // Do not hold up the other accounts for long when no client shows up any more.
                if (current is null && now - stoppedAt > ProcessGracePeriod) return;
            }

            var list = _processes.List();
            var exact = current is not null && current.LaunchTimeMs is null
                ? list.FirstOrDefault(process => SameProcess(process, current))
                : list.FirstOrDefault(process =>
                    process.LaunchTimeMs == launchTime && !assigned.Contains(ProcessKey(process)) && !assigned.Pids.Contains(process.Pid));
            if (exact is not null)
            {
                if (current is null || !SameProcess(current, exact)) visibleSince = null;
                current = exact;
                hadMatch = true;
                missingSince = null;
            }
            else if (current is not null)
            {
                visibleSince = null;
                missingSince ??= now;
                // A tray client may still be opening the window for this launch, so give it more time.
                var trayWaiting = list.Any(process =>
                    process.IsTrayClient && !process.HasVisibleWindow && !assigned.Pids.Contains(process.Pid));
                if (now - missingSince > (trayWaiting ? TrayTakeoverPeriod : ProcessGracePeriod)) break;
            }

            if (current is null || missingSince is not null)
            {
                var candidates = hadMatch ? [] : list.Where(process =>
                    process.LaunchTimeMs is null && !process.IsTrayClient &&
                    !beforeKeys.Contains(ProcessKey(process)) &&
                    !assigned.Contains(ProcessKey(process)) && !assigned.Pids.Contains(process.Pid))
                    .ToArray();
                // A tray client that appeared at the last moment took over the launch and has opened its window.
                // The process we started then ends, whether or not it was seen before.
                if (candidates.Length == 0)
                    candidates = list.Where(process =>
                        process.IsTrayClient && process.HasVisibleWindow && !visibleBefore.Contains(ProcessKey(process)) &&
                        !assigned.Contains(ProcessKey(process)) && !assigned.Pids.Contains(process.Pid))
                        .ToArray();
                if (candidates.Length == 1)
                {
                    current = candidates[0];
                    hadMatch = true;
                    visibleSince = null;
                    missingSince = null;
                }
            }

            // Once Start has been called, Stop keeps watching briefly so that a
            // late-appearing child process is closed rather than left untracked.
            if (stopRequested && current is not null)
            {
                await CloseSafelyAsync(current).ConfigureAwait(false);
                return;
            }
            if (!stopRequested && current is not null)
            {
                if (current.HasVisibleWindow)
                {
                    visibleSince ??= now;
                    if (now - visibleSince >= VisibleWindowRequired)
                    {
                        ConfirmClient(state, item, current);
                        return;
                    }
                }
                else
                {
                    visibleSince = null;
                }
            }
            else
            {
                visibleSince = null;
            }

            if (now >= deadline) break;
            var remaining = deadline - now;
            var delay = remaining < ProcessPollInterval ? remaining : ProcessPollInterval;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, _time, ct).ConfigureAwait(false);
        }

        bool stopped;
        lock (_sync)
        {
            stopped = state.StopRequested || state.Generation != item.Generation;
        }
        if (stopped)
        {
            if (current is not null) await CloseSafelyAsync(current).ConfigureAwait(false);
            return;
        }
        if (current is not null) await CloseSafelyAsync(current).ConfigureAwait(false);
        await FailClientDidNotStartAsync(state, item).ConfigureAwait(false);
    }

    private void ConfirmClient(ClientState state, WorkItem item, RobloxProcess process)
    {
        AccountStateChange? publication = null;
        lock (_sync)
        {
            if (state.Generation != item.Generation || state.StopRequested) return;
            state.Process = process;
            state.MissingSince = null;
            state.ClientOpenSince = _time.GetUtcNow();
            state.InGameSince = null;
            state.WasInGame = state.PresenceConfirmed = false;
            state.NotInGameChecks = 0;
            state.LeftByUser = false;
            state.Teleporting = false;
            state.SuppressRejoin = false;
            state.NoRejoin = false;
            publication = SetStateLocked(state, AccountStatus.ClientOpen);
        }
        Publish(publication);
    }

    private async Task FailClientDidNotStartAsync(ClientState state, WorkItem item)
    {
        if (item.IsRejoin)
        {
            await HandleRejoinAttemptFailedAsync(state, item).ConfigureAwait(false);
            return;
        }
        AccountStateChange? publication = null;
        lock (_sync)
        {
            if (state.Generation != item.Generation || state.StopRequested) return;
            state.Process = null;
            SetStateLocked(state, AccountStatus.Error, ClientDidNotStartMessage, ClientDidNotStartHint);
            state.NoRejoin = true;
            publication = CurrentChange(state);
        }
        Publish(publication);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private async Task HandleLaunchErrorAsync(ClientState state, WorkItem item, RamException exception, CancellationToken cancellationToken)
    {
        if (IsStale(state, item) || state.StopRequested) return;
        if (item.IsRejoin && exception.Code is not (ErrorCode.SessionExpired or ErrorCode.VerificationRequired))
        {
            await HandleRejoinAttemptFailedAsync(state, item).ConfigureAwait(false);
            return;
        }
        AccountStateChange? publication;
        lock (_sync)
        {
            if (state.Generation != item.Generation || state.StopRequested) return;
            state.Process = null;
            state.NoRejoin = true;
            if (exception.Code == ErrorCode.SessionExpired)
                SetStateLocked(state, AccountStatus.SessionExpired, exception.Message, exception.Hint);
            else
                SetStateLocked(state, AccountStatus.Error, exception.Message, exception.Hint);
            publication = CurrentChange(state);
        }
        Publish(publication);
        if (exception.Code == ErrorCode.VerificationRequired)
            await Task.Delay(VerificationPause, _time, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleUnexpectedLaunchErrorAsync(ClientState state, WorkItem item)
    {
        if (IsStale(state, item) || state.StopRequested || _lifetime.IsCancellationRequested) return;
        if (item.IsRejoin)
        {
            await HandleRejoinAttemptFailedAsync(state, item).ConfigureAwait(false);
            return;
        }
        AccountStateChange? publication;
        lock (_sync)
        {
            if (state.Generation != item.Generation || state.StopRequested) return;
            state.Process = null;
            state.NoRejoin = true;
            SetStateLocked(state, AccountStatus.Error, UnexpectedMessage, UnexpectedHint);
            publication = CurrentChange(state);
        }
        Publish(publication);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private async Task FailItemUnexpectedAsync(WorkItem item)
    {
        ClientState? state;
        lock (_sync) _states.TryGetValue(item.AccountId, out state);
        if (state is not null) await HandleUnexpectedLaunchErrorAsync(state, item).ConfigureAwait(false);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private void HandleGuardBlocked(ClientState current, GuardState guardState)
    {
        var (message, hint) = guardState == GuardState.NotRunning ? (GuardMissingMessage, GuardMissingHint) : (GuardMessage, GuardHint);
        var publications = new List<AccountStateChange>();
        lock (_sync)
        {
            foreach (var state in _states.Values)
            {
                if (!ReferenceEquals(state, current) && !state.Queued && !state.WaitingRejoin) continue;
                if (state.Status is AccountStatus.ClientOpen or AccountStatus.InGame && !ReferenceEquals(state, current)) continue;
                state.Generation++;
                state.Queued = false;
                state.WaitingRejoin = false;
                state.StopRequested = true;
                state.NoRejoin = true;
                state.Launching = false;
                state.LaunchCancellation = null;
                state.RejoinCancellation?.Cancel();
                SetStateLocked(state, AccountStatus.Error, message, hint);
                publications.Add(CurrentChange(state));
            }
        }
        foreach (var publication in publications) Publish(publication);
    }

    private async Task PublishRateLimitWaitAsync(ClientState state, WorkItem item, TimeSpan delay)
    {
        if (IsStale(state, item) || state.StopRequested) return;
        var seconds = Math.Max(1, (long)Math.Ceiling(delay.TotalSeconds));
        AccountStateChange? publication;
        lock (_sync)
        {
            if (state.Generation != item.Generation || state.StopRequested) return;
            SetStateLocked(state, AccountStatus.Launching,
                L.F($"Roblox is limiting requests. The next attempt starts in {seconds} seconds."),
                L.T("You do not have to do anything."));
            publication = CurrentChange(state);
        }
        Publish(publication);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private async Task PublishNetworkRetryAsync(ClientState state, WorkItem item)
    {
        if (IsStale(state, item) || state.StopRequested) return;
        AccountStateChange? publication;
        lock (_sync)
        {
            if (state.Generation != item.Generation || state.StopRequested) return;
            SetStateLocked(state, AccountStatus.Launching,
                L.T("The network is not available. The next attempt starts in 5 seconds."),
                L.T("Check your internet connection."));
            publication = CurrentChange(state);
        }
        Publish(publication);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private async Task WaitForLaunchPauseAsync(CancellationToken ct)
    {
        var settings = _source.Settings;
        var minimumDelay = TimeSpan.FromSeconds(Math.Max(3, settings.LaunchDelaySeconds));
        DateTimeOffset? lastStart;
        lock (_sync) lastStart = _lastStartAt;
        if (lastStart is null) return;
        var elapsed = _time.GetUtcNow() - lastStart.Value;
        if (elapsed >= minimumDelay) return;
        await Task.Delay(minimumDelay - elapsed, _time, ct).ConfigureAwait(false);
    }

    private long NextLaunchTimeMs()
    {
        lock (_sync)
        {
            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            if (now <= _lastLaunchTimeMs) now = _lastLaunchTimeMs + 1;
            _lastLaunchTimeMs = now;
            return now;
        }
    }

    private void SetBaseFromSource(ClientState state, WorkItem item)
    {
        AccountStateChange? publication = null;
        lock (_sync)
        {
            if (state.Generation != item.Generation || state.StopRequested) return;
            state.Account = SafeGetAccount(state.Id);
            state.Process = null;
            state.Queued = false;
            state.WaitingRejoin = false;
            state.NoRejoin = true;
            SetStateLocked(state, BaseStatus(state.Account));
            publication = CurrentChange(state);
        }
        Publish(publication);
    }

    private static AccountStatus BaseStatus(Account? account)
    {
        if (account?.SessionExpired == true) return AccountStatus.SessionExpired;
        if (account is null || !account.HasSession) return AccountStatus.NotSignedIn;
        return AccountStatus.SignedIn;
    }

    private static TimeSpan RateLimitDelay(TimeSpan? retryAfter)
    {
        var delay = retryAfter is null || retryAfter.Value <= TimeSpan.Zero ? DefaultRateLimitDelay : retryAfter.Value;
        return delay > MaximumRateLimitDelay ? MaximumRateLimitDelay : delay;
    }

    private void ThrowIfStale(ClientState state, WorkItem item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (IsStale(state, item) || state.StopRequested) throw new OperationCanceledException(ct);
    }

    private bool IsStale(ClientState state, WorkItem item)
    {
        lock (_sync) return state.Generation != item.Generation;
    }

    private bool IsStopped(ClientState state, WorkItem item)
    {
        lock (_sync) return state.Generation != item.Generation || state.StopRequested;
    }

    private void EnqueueWorkItem(WorkItem item, bool front)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            lock (_queueSync)
            {
                if (front) _frontQueue.Enqueue(item);
                else _queue.Enqueue(item);
            }
            _queueSignal.Release();
        }
        catch (ObjectDisposedException)
        {
            // Disposal won the race with a late rejoin notification.
        }
    }

    private Account? SafeGetAccount(Guid accountId)
    {
        try
        {
            return _source.GetAccount(accountId);
        }
        catch
        {
            return null;
        }
    }

    private static (int Pid, DateTimeOffset StartedAt) ProcessKey(RobloxProcess process) => (process.Pid, process.StartedAt);

    private static bool SameProcess(RobloxProcess left, RobloxProcess right) => ProcessKey(left) == ProcessKey(right);

    private AssignedProcessSet AssignedProcesses(Guid exceptAccountId)
    {
        lock (_sync)
        {
            var keys = new HashSet<(int Pid, DateTimeOffset StartedAt)>();
            var pids = new HashSet<int>();
            foreach (var state in _states.Values)
            {
                if (state.Id == exceptAccountId || state.Process is null) continue;
                keys.Add(ProcessKey(state.Process));
                pids.Add(state.Process.Pid);
            }
            return new AssignedProcessSet(keys, pids);
        }
    }

    private static AccountStateChange CurrentChange(ClientState state) =>
        new(state.Id, state.Status, state.Message, state.Hint);

    private static AccountStateChange? SetStateLocked(ClientState state, AccountStatus status, string? message = null, string? hint = null)
    {
        if (state.Status == status && state.Message == message && state.Hint == hint) return null;
        state.Status = status;
        state.Message = message;
        state.Hint = hint;
        return CurrentChange(state);
    }

    private void Publish(AccountStateChange? change)
    {
        if (change is null) return;
        // Keep notifications ordered but never run user code on the caller's thread.
        lock (_eventSync)
        {
            _eventTail = _eventTail.ContinueWith(
                _ => InvokeHandlers(change),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }
    }

    private void InvokeHandlers(AccountStateChange change)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var handlers = StateChanged;
        if (handlers is null) return;
        foreach (Action<AccountStateChange> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(change);
            }
            catch
            {
                // A UI or test handler must not break the launch or monitor loops.
            }
        }
    }

    private async Task CloseSafelyAsync(RobloxProcess process)
    {
        try
        {
            await _processes.CloseAsync(process, _lifetime.Token).WaitAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch
        {
            // Closing is best effort and must not terminate a worker loop.
        }
    }

    private sealed class WorkItem
    {
        public WorkItem(Guid accountId, long generation, bool isRejoin, int attempt, LaunchTarget? target, Task? closeTask = null, CancellationToken cancellationToken = default)
        {
            AccountId = accountId;
            Generation = generation;
            IsRejoin = isRejoin;
            Attempt = attempt;
            Target = target;
            CloseTask = closeTask;
            CancellationToken = cancellationToken;
        }

        public Guid AccountId { get; }
        public long Generation { get; }
        public bool IsRejoin { get; }
        public int Attempt { get; }
        public LaunchTarget? Target { get; }
        public Task? CloseTask { get; }
        public CancellationToken CancellationToken { get; }
    }

    private sealed class ClientState
    {
        public ClientState(Guid id) => Id = id;

        public Guid Id { get; }
        public Account? Account { get; set; }
        public RobloxSession? Session { get; set; }
        public LaunchTarget? RejoinTarget { get; set; }
        public LaunchTarget? OriginalTarget { get; set; }
        public bool OriginalTargetKnown { get; set; }
        public bool HasRejoinTarget { get; set; }
        public bool IsRestored { get; set; }
        public long? LastJoinedPlaceId { get; set; }
        public bool LeftByUser { get; set; }
        public bool Teleporting { get; set; }
        public bool SuppressRejoin { get; set; }
        public bool RejoinLaunch { get; set; }
        public Task? CloseTask { get; set; }
        public RobloxProcess? Process { get; set; }
        public long? LaunchTimeMs { get; set; }
        public AccountStatus Status { get; set; } = AccountStatus.NotSignedIn;
        public string? Message { get; set; }
        public string? Hint { get; set; }
        public bool Queued { get; set; }
        public bool Launching { get; set; }
        public bool WaitingRejoin { get; set; }
        public bool StopRequested { get; set; }
        public bool NoRejoin { get; set; }
        public bool RejoinClosing { get; set; }
        public long Generation { get; set; }
        public int RejoinAttempt { get; set; }
        public RejoinPolicy Policy { get; } = new();
        public CancellationTokenSource? LaunchCancellation { get; set; }
        public CancellationTokenSource? RejoinCancellation { get; set; }
        public DateTimeOffset? MissingSince { get; set; }
        public DateTimeOffset? ClientOpenSince { get; set; }
        public DateTimeOffset? InGameSince { get; set; }
        public bool WasInGame { get; set; }
        /// <summary>Roblox itself reported this client as playing, so a later "not playing" can be trusted.</summary>
        public bool PresenceConfirmed { get; set; }
        public int NotInGameChecks { get; set; }
    }

    private sealed class GuardBlockedException(GuardState state) : Exception
    {
        public GuardState State { get; } = state;
    }

    private readonly record struct AssignedProcessSet(HashSet<(int Pid, DateTimeOffset StartedAt)> Keys, HashSet<int> Pids)
    {
        public bool Contains((int Pid, DateTimeOffset StartedAt) key) => Keys.Contains(key);
    }
}
