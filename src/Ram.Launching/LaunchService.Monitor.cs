using Ram.Core;

namespace Ram.Launching;

public sealed partial class LaunchService
{
    private static readonly TimeSpan ProcessMonitorInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan PresenceMonitorInterval = TimeSpan.FromSeconds(30);

    private async Task MonitorLoopAsync()
    {
        var nextProcessCheck = _time.GetUtcNow() + ProcessMonitorInterval;
        var nextPresenceCheck = _time.GetUtcNow() + PresenceMonitorInterval;
        while (true)
        {
            try
            {
                var now = _time.GetUtcNow();
                var next = nextProcessCheck < nextPresenceCheck ? nextProcessCheck : nextPresenceCheck;
                var delay = next - now;
                if (delay > TimeSpan.Zero) await Task.Delay(delay, _time, _lifetime.Token).ConfigureAwait(false);
                now = _time.GetUtcNow();
                if (now >= nextProcessCheck)
                {
                    try
                    {
                        ResetStableInGamePeriods();
                        await CheckProcessesAndLogsAsync().ConfigureAwait(false);
                        DropDisabledRejoins();
                    }
                    catch
                    {
                        // A provider or event failure only skips this monitor pass.
                    }
                    nextProcessCheck = now + ProcessMonitorInterval;
                }
                if (now >= nextPresenceCheck)
                {
                    try
                    {
                        ResetStableInGamePeriods();
                        await CheckPresenceAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // Presence failures deliberately leave the last state untouched.
                    }
                    nextPresenceCheck = now + PresenceMonitorInterval;
                }
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                nextProcessCheck = _time.GetUtcNow() + ProcessMonitorInterval;
                nextPresenceCheck = _time.GetUtcNow() + PresenceMonitorInterval;
            }
        }
    }

    private async Task CheckProcessesAndLogsAsync()
    {
        IReadOnlyList<RobloxProcess> processes;
        try
        {
            processes = _processes.List();
        }
        catch
        {
            return;
        }

        RobloxProcess[] clients;
        lock (_sync)
        {
            clients = _states.Values
                .Where(state => state.Process is not null && state.Status is AccountStatus.ClientOpen or AccountStatus.InGame &&
                    !state.WaitingRejoin && !state.StopRequested)
                .Select(state => state.Process!)
                .Where(process => processes.Any(candidate => SameProcess(candidate, process)))
                .ToArray();
        }

        IReadOnlyList<ClientEvent> events;
        try
        {
            events = _logs.Poll(clients);
        }
        catch
        {
            events = [];
        }
        for (var i = 0; i < events.Count; i++)
        {
            var clientEvent = events[i];
            // Already connected again, for example through the button in the Roblox error message.
            if (clientEvent.Signal == ClientSignal.Disconnected && events.Skip(i + 1).Any(e => e.Pid == clientEvent.Pid && e.Signal == ClientSignal.Joined)) continue;
            await HandleClientEventAsync(clientEvent).ConfigureAwait(false);
        }

        var ended = new List<(ClientState State, long Generation, bool WasInGame)>();
        lock (_sync)
        {
            foreach (var state in _states.Values)
            {
                if (state.Process is null || state.Status is not (AccountStatus.ClientOpen or AccountStatus.InGame) ||
                    state.WaitingRejoin || state.RejoinClosing || state.StopRequested) continue;
                var current = state.Process;
                var running = processes.FirstOrDefault(process => SameProcess(process, current));
                if (running is not null)
                {
                    state.Process = running;
                    state.MissingSince = null;
                    continue;
                }
                // The replacement grace period belongs only to startup. After a
                // confirmed client disappears, its last state determines the action.
                ended.Add((state, state.Generation, state.Status == AccountStatus.InGame));
            }
        }
        foreach (var (state, generation, wasInGame) in ended)
            await HandleProcessEndedAsync(state, generation, wasInGame).ConfigureAwait(false);
    }

    private async Task HandleClientEventAsync(ClientEvent clientEvent)
    {
        ClientState? state = null;
        long generation = 0;
        lock (_sync)
        {
            state = _states.Values.FirstOrDefault(candidate => candidate.Process?.Pid == clientEvent.Pid &&
                candidate.Status is AccountStatus.ClientOpen or AccountStatus.InGame);
            if (state is not null) generation = state.Generation;
        }
        if (state is null) return;

        switch (clientEvent.Signal)
        {
            case ClientSignal.Joined:
                HandleJoinedEvent(state, generation, clientEvent.PlaceId);
                break;
            case ClientSignal.Teleporting:
                HandleTeleportingEvent(state, generation);
                break;
            case ClientSignal.LeftByUser:
                HandleLeftByUserEvent(state, generation);
                break;
            case ClientSignal.Disconnected:
                await HandleDisconnectAsync(state, generation, clientEvent.ReasonCode).ConfigureAwait(false);
                break;
        }
    }

    private void HandleJoinedEvent(ClientState state, long generation, long? placeId)
    {
        AccountStateChange? publication = null;
        var now = _time.GetUtcNow();
        lock (_sync)
        {
            if (state.Generation != generation || state.StopRequested) return;
            if (placeId is long joinedPlace) state.LastJoinedPlaceId = joinedPlace;
            if ((state.IsRestored || !state.OriginalTargetKnown) && state.LastJoinedPlaceId is long place)
            {
                state.RejoinTarget = new LaunchTarget { Kind = LaunchTargetKind.Place, PlaceId = place };
                state.HasRejoinTarget = true;
            }
            state.WasInGame = true;
            state.LeftByUser = false;
            state.Teleporting = false;
            state.SuppressRejoin = false;
            state.NotInGameChecks = 0;
            state.InGameSince ??= now;
            publication = SetStateLocked(state, AccountStatus.InGame);
        }
        Publish(publication);
    }

    private void HandleTeleportingEvent(ClientState state, long generation)
    {
        AccountStateChange? publication = null;
        lock (_sync)
        {
            if (state.Generation != generation || state.StopRequested || state.LeftByUser || state.SuppressRejoin) return;
            state.Teleporting = true;
            state.WasInGame = true;
            state.NotInGameChecks = 0;
            // Teleporting is intentional and does not break the InGame period.
            publication = SetStateLocked(state, AccountStatus.InGame);
        }
        Publish(publication);
    }

    private void HandleLeftByUserEvent(ClientState state, long generation)
    {
        AccountStateChange? publication = null;
        lock (_sync)
        {
            if (state.Generation != generation || state.StopRequested) return;
            state.LeftByUser = true;
            state.SuppressRejoin = true;
            state.Teleporting = false;
            state.InGameSince = null;
            state.NotInGameChecks = 0;
            publication = SetStateLocked(state, AccountStatus.ClientOpen);
        }
        Publish(publication);
    }

    private async Task HandleDisconnectAsync(ClientState state, long generation, int? reasonCode)
    {
        if (reasonCode is int reason && _config.NoRejoinReasons.Contains(reason))
        {
            RobloxProcess? terminalProcess = null;
            AccountStateChange? terminalPublication = null;
            lock (_sync)
            {
                if (state.Generation != generation || state.StopRequested || state.LeftByUser) return;
                state.NoRejoin = true;
                state.SuppressRejoin = true;
                state.RejoinClosing = false;
                state.InGameSince = null;
                state.NotInGameChecks = 0;
                terminalProcess = state.Process;
                SetStateLocked(state, AccountStatus.Error, NoRejoinReasonMessage, NoRejoinReasonHint);
                terminalPublication = CurrentChange(state);
            }
            Publish(terminalPublication);
            if (terminalProcess is not null) _ = CloseProcessForRejoinAsync(state, generation, terminalProcess);
            return;
        }

        Account? account;
        bool suppress;
        bool failedRejoinAttempt;
        lock (_sync)
        {
            if (state.Generation != generation || state.StopRequested || state.WaitingRejoin) return;
            // The log watcher already ignores the short gap of a teleport, so what arrives here is a real loss.
            suppress = state.LeftByUser || state.SuppressRejoin || state.NoRejoin;
            failedRejoinAttempt = state.RejoinLaunch && state.RejoinAttempt > 0;
            account = SafeGetAccount(state.Id);
        }
        if (suppress) return;
        if (failedRejoinAttempt)
        {
            await HandleRejoinAttemptFailedAsync(state, generation).ConfigureAwait(false);
            return;
        }
        await BeginRejoinWaitAsync(state, generation, account, false).ConfigureAwait(false);
    }

    private async Task HandleProcessEndedAsync(ClientState state, long generation, bool wasInGame)
    {
        Account? account;
        bool suppress;
        bool failedRejoinAttempt;
        bool noRejoin;
        AccountStatus oldStatus;
        lock (_sync)
        {
            if (state.Generation != generation || state.StopRequested || state.Process is null) return;
            oldStatus = state.Status;
            suppress = state.LeftByUser || state.SuppressRejoin;
            noRejoin = state.NoRejoin;
            failedRejoinAttempt = state.RejoinLaunch && state.RejoinAttempt > 0;
            state.Process = null;
            state.MissingSince = null;
            state.ClientOpenSince = null;
            state.InGameSince = null;
            state.NotInGameChecks = 0;
            account = SafeGetAccount(state.Id);
            state.Account = account;
        }

        if (noRejoin && oldStatus == AccountStatus.Error) return;
        if (account is null || suppress || noRejoin)
        {
            SetBaseForMonitor(state, generation, account);
            return;
        }
        if (failedRejoinAttempt)
        {
            if (!_source.Settings.AutoRejoin)
            {
                SetBaseForMonitor(state, generation, account);
                return;
            }
            await HandleRejoinAttemptFailedAsync(state, generation).ConfigureAwait(false);
            return;
        }
        if (!wasInGame)
        {
            SetBaseForMonitor(state, generation, account);
            return;
        }
        if (!_source.Settings.AutoRejoin)
        {
            SetDisconnectedWithoutRejoin(state, generation);
            return;
        }
        await BeginRejoinWaitAsync(state, generation, account, false).ConfigureAwait(false);
    }

    private async Task CheckPresenceAsync()
    {
        List<(ClientState State, RobloxSession Session)> candidates;
        long[] userIds;
        lock (_sync)
        {
            candidates = _states.Values
                .Where(state => state.Process is not null && state.Status is AccountStatus.ClientOpen or AccountStatus.InGame &&
                    state.Session is not null && !state.WaitingRejoin && !state.StopRequested)
                .Select(state => (state, state.Session!))
                .ToList();
            userIds = _states.Values
                .Where(state => state.Process is not null && state.Status is AccountStatus.ClientOpen or AccountStatus.InGame &&
                    state.Account?.RobloxUserId is not null && !state.WaitingRejoin && !state.StopRequested)
                .Select(state => state.Account!.RobloxUserId!.Value)
                .Distinct()
                .ToArray();
        }
        if (candidates.Count == 0 || userIds.Length == 0) return;
        IReadOnlyList<UserPresence>? presence = null;
        foreach (var candidate in candidates)
        {
            try
            {
                presence = await _api.GetPresenceAsync(candidate.Session, userIds, _lifetime.Token).WaitAsync(_lifetime.Token).ConfigureAwait(false);
                break;
            }
            catch (RamException exception) when (exception.Code == ErrorCode.SessionExpired)
            {
                // Try the next running account without changing any account state.
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                return;
            }
        }
        if (presence is null) return;

        var now = _time.GetUtcNow();
        var publications = new List<AccountStateChange>();
        var disconnectRequests = new List<(ClientState State, long Generation)>();
        foreach (var (state, _) in candidates)
        {
            int pid;
            long generation;
            lock (_sync)
            {
                if (state.Process is null || state.StopRequested || state.WaitingRejoin ||
                    state.Status is not (AccountStatus.ClientOpen or AccountStatus.InGame)) continue;
                pid = state.Process.Pid;
                generation = state.Generation;
            }
            var watched = IsWatching(pid);
            var userId = state.Account?.RobloxUserId;
            if (userId is null) continue;
            var userPresence = presence.FirstOrDefault(item => item.UserId == userId.Value);
            var inGame = userPresence?.Kind == PresenceKind.InGame;
            AccountStateChange? publication = null;
            lock (_sync)
            {
                if (state.Generation != generation || state.Process?.Pid != pid || state.StopRequested || state.WaitingRejoin) continue;
                if (state.LeftByUser || state.Teleporting) continue;
                if (state.SuppressRejoin && state.Message == DisconnectedMessage) continue;
                if (inGame)
                {
                    state.WasInGame = state.PresenceConfirmed = true;
                    state.NotInGameChecks = 0;
                    state.InGameSince ??= now;
                    if (state.RejoinClosing) state.RejoinClosing = false;
                    publication = SetStateLocked(state, AccountStatus.InGame);
                }
                else if (watched)
                {
                    // The log decides. Only if Roblox first confirmed the game and then denies it for two
                    // minutes, the log probably uses unknown wording and the connection is really gone.
                    if (state.Status == AccountStatus.InGame && state.PresenceConfirmed && !state.SuppressRejoin)
                    {
                        if (++state.NotInGameChecks >= 4 && !state.RejoinClosing)
                        {
                            state.RejoinClosing = true;
                            disconnectRequests.Add((state, generation));
                        }
                    }
                    else state.NotInGameChecks = 0;
                    if (state.Status == AccountStatus.ClientOpen)
                    {
                        var message = ShouldShowSecurityMessage(state, now) ? SecurityMessage : null;
                        publication = SetStateLocked(state, AccountStatus.ClientOpen, message);
                    }
                }
                else
                {
                    state.InGameSince = null;
                    // A client that never was in a game may still be loading or waiting for a captcha.
                    if (!state.SuppressRejoin && state.WasInGame)
                    {
                        state.NotInGameChecks++;
                        if (state.NotInGameChecks >= 3 && !state.RejoinClosing)
                        {
                            state.RejoinClosing = true;
                            disconnectRequests.Add((state, generation));
                        }
                    }
                    else
                    {
                        state.NotInGameChecks = 0;
                    }
                    var message = ShouldShowSecurityMessage(state, now) ? SecurityMessage : null;
                    publication = SetStateLocked(state, AccountStatus.ClientOpen, message);
                }
                if (publication is not null) publications.Add(publication);
            }
        }
        foreach (var publication in publications) Publish(publication);
        foreach (var (state, generation) in disconnectRequests)
            await HandleDisconnectAsync(state, generation, null).ConfigureAwait(false);
    }

    private bool IsWatching(int pid)
    {
        try
        {
            return _logs.IsWatching(pid);
        }
        catch
        {
            // If trust cannot be established, use the conservative watched path.
            return true;
        }
    }

    private static bool ShouldShowSecurityMessage(ClientState state, DateTimeOffset now)
    {
        if (state.ClientOpenSince is null || now - state.ClientOpenSince <= SecurityMessageAfter) return false;
        return GetRejoinTarget(state) is not null;
    }

    private void ResetStableInGamePeriods()
    {
        var now = _time.GetUtcNow();
        lock (_sync)
        {
            foreach (var state in _states.Values)
            {
                if (state.Status != AccountStatus.InGame || state.InGameSince is null ||
                    now - state.InGameSince < RejoinResetAfterInGame) continue;
                state.Policy.Reset();
                state.RejoinAttempt = 0;
                state.RejoinLaunch = false;
            }
        }
    }

    private void DropDisabledRejoins()
    {
        List<(ClientState State, long Generation)> waiting;
        lock (_sync)
        {
            waiting = _states.Values.Where(state => state.WaitingRejoin)
                .Select(state => (state, state.Generation)).ToList();
        }
        foreach (var (state, generation) in waiting)
        {
            var account = SafeGetAccount(state.Id);
            if (!_source.Settings.AutoRejoin || account is null || account.SessionExpired)
                CancelWaitingRejoin(state, generation, account);
        }
    }

    private async Task BeginRejoinWaitAsync(ClientState state, long generation, Account? account, bool failedAttempt)
    {
        var settings = _source.Settings;
        if (!settings.AutoRejoin)
        {
            SetDisconnectedWithoutRejoin(state, generation);
            return;
        }
        if (account is null || account.SessionExpired)
        {
            RobloxProcess? processToClose = null;
            lock (_sync)
            {
                if (state.Generation == generation && !state.StopRequested) processToClose = state.Process;
            }
            if (processToClose is not null) _ = CloseProcessForRejoinAsync(state, generation, processToClose);
            SetBaseForMonitor(state, generation, account);
            return;
        }

        LaunchTarget? target;
        lock (_sync) target = GetRejoinTarget(state);
        if (target is null)
        {
            SetDisconnectedWithoutRejoin(state, generation);
            return;
        }

        AccountStateChange? publication = null;
        var schedule = false;
        var attempt = 0;
        var delay = TimeSpan.Zero;
        Task? closeTask = null;
        CancellationToken token = default;
        lock (_sync)
        {
            if (state.Generation != generation || state.StopRequested || state.WaitingRejoin) return;
            if (failedAttempt) state.Policy.RecordFailure();
            if (!state.Policy.CanRejoin(settings.RejoinMaxAttempts))
            {
                state.Launching = false;
                state.Queued = false;
                state.WaitingRejoin = false;
                state.RejoinClosing = false;
                state.NoRejoin = true;
                state.SuppressRejoin = true;
                state.RejoinCancellation?.Cancel();
                SetStateLocked(state, AccountStatus.Error, RejoinStoppedMessage, RejoinStoppedHint);
                publication = CurrentChange(state);
                if (state.Process is not null) closeTask = CloseProcessForRejoinAsync(state, generation, state.Process);
            }
            else
            {
                attempt = state.Policy.FailedAttempts + 1;
                delay = state.Policy.DelayForNextAttempt(settings.RejoinDelaySeconds);
                state.Launching = false;
                state.Queued = true;
                state.WaitingRejoin = true;
                state.RejoinAttempt = attempt;
                state.RejoinTarget = target;
                state.HasRejoinTarget = true;
                state.RejoinClosing = false;
                state.RejoinCancellation?.Cancel();
                state.RejoinCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                token = state.RejoinCancellation.Token;
                if (state.Process is not null)
                {
                    state.RejoinClosing = true;
                    closeTask = CloseProcessForRejoinAsync(state, generation, state.Process);
                }
                state.CloseTask = closeTask;
                var seconds = Math.Max(0, (long)Math.Ceiling(delay.TotalSeconds));
                SetStateLocked(state, AccountStatus.Queued, $"Verbindung getrennt. Verbindet in {seconds} Sekunden neu.");
                publication = CurrentChange(state);
                schedule = true;
            }
        }
        Publish(publication);
        if (schedule) _ = ScheduleRejoinAsync(state.Id, generation, attempt, target, delay, closeTask, token);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private async Task HandleRejoinAttemptFailedAsync(ClientState state, WorkItem item) =>
        await HandleRejoinAttemptFailedAsync(state, item.Generation).ConfigureAwait(false);

    private async Task HandleRejoinAttemptFailedAsync(ClientState state, long generation)
    {
        lock (_sync)
        {
            if (state.Generation != generation || state.StopRequested || state.WaitingRejoin) return;
        }
        var account = SafeGetAccount(state.Id);
        await BeginRejoinWaitAsync(state, generation, account, true).ConfigureAwait(false);
    }

    private async Task ScheduleRejoinAsync(
        Guid accountId,
        long generation,
        int attempt,
        LaunchTarget originalTarget,
        TimeSpan delay,
        Task? closeTask,
        CancellationToken token)
    {
        try
        {
            await Task.Delay(delay, _time, token).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        ClientState? state;
        LaunchTarget target = originalTarget;
        lock (_sync)
        {
            if (!_states.TryGetValue(accountId, out state) || state.Generation != generation ||
                !state.WaitingRejoin || state.RejoinAttempt != attempt || state.StopRequested) return;
            if (target.Kind == LaunchTargetKind.Server && attempt >= 2)
                target = new LaunchTarget { Kind = LaunchTargetKind.Place, PlaceId = target.PlaceId, DisplayName = target.DisplayName };
            else if (target.Kind == LaunchTargetKind.FollowUser && attempt >= 2 && state.LastJoinedPlaceId is long lastPlace)
                target = new LaunchTarget { Kind = LaunchTargetKind.Place, PlaceId = lastPlace, DisplayName = target.DisplayName };
        }
        var account = SafeGetAccount(accountId);
        if (!_source.Settings.AutoRejoin || account is null || account.SessionExpired)
        {
            CancelWaitingRejoin(state, generation, account);
            return;
        }
        EnqueueWorkItem(new WorkItem(accountId, generation, true, attempt, target, closeTask, token), true);
    }

    private async Task CloseProcessForRejoinAsync(ClientState state, long generation, RobloxProcess process)
    {
        try
        {
            await _processes.CloseAsync(process, _lifetime.Token).WaitAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch
        {
            // The rejoin still proceeds; closing is best effort.
        }
        lock (_sync)
        {
            if (state.Generation == generation && state.Process is not null && SameProcess(state.Process, process))
                state.Process = null;
            if (state.Generation == generation) state.RejoinClosing = false;
        }
    }

    private void SetDisconnectedWithoutRejoin(ClientState state, long generation)
    {
        AccountStateChange? publication = null;
        lock (_sync)
        {
            if (state.Generation != generation || state.StopRequested || state.WaitingRejoin) return;
            state.SuppressRejoin = true;
            state.RejoinClosing = false;
            state.InGameSince = null;
            state.NotInGameChecks = 0;
            // Without a client the account has to be startable again.
            publication = SetStateLocked(state, state.Process is null ? BaseStatus(SafeGetAccount(state.Id)) : AccountStatus.ClientOpen, DisconnectedMessage);
        }
        Publish(publication);
    }

    private void CancelWaitingRejoin(ClientState state, long generation, Account? account)
    {
        AccountStateChange? publication = null;
        lock (_sync)
        {
            if (state.Generation != generation || !state.WaitingRejoin) return;
            state.Generation++;
            state.Queued = false;
            state.WaitingRejoin = false;
            state.StopRequested = true;
            state.NoRejoin = true;
            state.CloseTask = null;
            state.RejoinCancellation?.Cancel();
            state.Account = account;
            SetStateLocked(state, BaseStatus(account));
            publication = CurrentChange(state);
        }
        Publish(publication);
    }

    private void SetBaseForMonitor(ClientState state, long generation, Account? account)
    {
        AccountStateChange? publication = null;
        lock (_sync)
        {
            if (state.Generation != generation || state.StopRequested || state.WaitingRejoin) return;
            if (state.NoRejoin && state.Status is AccountStatus.Error or AccountStatus.SessionExpired)
            {
                state.Process = null;
                return;
            }
            state.Process = null;
            state.Queued = false;
            state.WaitingRejoin = false;
            state.Account = account;
            state.MissingSince = null;
            state.ClientOpenSince = null;
            state.InGameSince = null;
            SetStateLocked(state, BaseStatus(account));
            publication = CurrentChange(state);
        }
        Publish(publication);
    }

    private static LaunchTarget? GetRejoinTarget(ClientState state)
    {
        if (state.IsRestored || !state.OriginalTargetKnown)
        {
            return state.LastJoinedPlaceId is long placeId
                ? new LaunchTarget { Kind = LaunchTargetKind.Place, PlaceId = placeId }
                : null;
        }
        return state.OriginalTarget;
    }
}
