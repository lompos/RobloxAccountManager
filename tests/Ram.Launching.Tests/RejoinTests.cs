using Ram.Core;

namespace Ram.Launching.Tests;

public sealed class RejoinTests
{
    [Fact]
    public async Task DisconnectedRejoinsAfterThreeSecondsWhenLastStartWasLongAgo()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var harness = new LaunchServiceTests.Harness(account);
        harness.Source.Settings.AutoRejoin = true;
        harness.Source.Settings.RejoinDelaySeconds = 3;
        await StartConfirmedAsync(harness, account, 1);
        var oldPid = harness.Service.RunningClients[account.Id];
        await JoinAsync(harness, oldPid, 42);
        await harness.AdvanceFake(TimeSpan.FromSeconds(10));
        var disconnectedAt = harness.Time.GetUtcNow();

        harness.Logs.Enqueue(new ClientEvent(oldPid, ClientSignal.Disconnected));
        await harness.AdvanceUntilAsync(() => harness.LastStatus(account.Id) == AccountStatus.Queued, TimeSpan.FromSeconds(2));
        Assert.Equal("Verbindung getrennt. Verbindet in 3 Sekunden neu.", harness.LastChange(account.Id)?.Message);

        await harness.AdvanceUntilAsync(() => harness.Processes.StartCount == 2, TimeSpan.FromSeconds(5));
        var startedAt = DateTimeOffset.FromUnixTimeMilliseconds(harness.UriBuilder.Calls[^1].LaunchTimeMs);
        Assert.InRange(startedAt - disconnectedAt, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3.5));
        Assert.Contains(harness.Processes.Closed, process => process.Pid == oldPid);
    }

    [Fact]
    public async Task CrashWhileInGameRejoinsWithoutReplacementGracePeriod()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var harness = new LaunchServiceTests.Harness(account);
        await StartConfirmedAsync(harness, account, 1);
        var oldPid = harness.Service.RunningClients[account.Id];
        await JoinAsync(harness, oldPid, 42);
        var crashedAt = harness.Time.GetUtcNow();
        harness.Processes.Remove(oldPid);

        await harness.AdvanceUntilAsync(() => harness.LastStatus(account.Id) == AccountStatus.Queued, TimeSpan.FromSeconds(2));
        Assert.True(harness.Time.GetUtcNow() - crashedAt <= TimeSpan.FromSeconds(1));
        await harness.AdvanceUntilAsync(() => harness.Processes.StartCount == 2, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task LeftByUserAndTeleportingSuppressRejoin()
    {
        var leftAccount = TestData.Account(defaultTarget: Place(1), userId: 1001);
        var teleportAccount = TestData.Account(defaultTarget: Place(2), userId: 1002);
        using var harness = new LaunchServiceTests.Harness(leftAccount, teleportAccount);
        await StartConfirmedAsync(harness, leftAccount, 1);
        await StartConfirmedAsync(harness, teleportAccount, 2);
        var leftPid = harness.Service.RunningClients[leftAccount.Id];
        var teleportPid = harness.Service.RunningClients[teleportAccount.Id];
        await JoinAsync(harness, leftPid, 1);
        await JoinAsync(harness, teleportPid, 2);

        harness.Logs.Enqueue(new ClientEvent(leftPid, ClientSignal.LeftByUser));
        harness.Logs.Enqueue(new ClientEvent(leftPid, ClientSignal.Disconnected));
        harness.Logs.Enqueue(new ClientEvent(teleportPid, ClientSignal.Teleporting));
        harness.Processes.Remove(leftPid);
        await harness.AdvanceFake(TimeSpan.FromSeconds(20));

        Assert.Equal(2, harness.Processes.StartCount);
        Assert.DoesNotContain(harness.Changes, change => change.Status == AccountStatus.Queued && change.Message is not null &&
            (change.AccountId == leftAccount.Id || change.AccountId == teleportAccount.Id));
    }

    [Fact]
    public async Task NoRejoinReasonShowsErrorAndDoesNotRestart()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var harness = new LaunchServiceTests.Harness(account);
        await StartConfirmedAsync(harness, account, 1);
        var pid = harness.Service.RunningClients[account.Id];
        await JoinAsync(harness, pid, 42);

        harness.Logs.Enqueue(new ClientEvent(pid, ClientSignal.Disconnected, ReasonCode: 273));
        await harness.AdvanceUntilAsync(() => harness.LastStatus(account.Id) == AccountStatus.Error, TimeSpan.FromSeconds(2));
        Assert.Equal("Dieser Account wurde auf einem anderen Gerät oder in einem anderen Fenster geöffnet.", harness.LastChange(account.Id)?.Message);
        await harness.AdvanceFake(TimeSpan.FromSeconds(20));
        Assert.Equal(1, harness.Processes.StartCount);
    }

    [Fact]
    public async Task TenSimultaneousDisconnectionsReturnOneAfterAnother()
    {
        var accounts = Enumerable.Range(0, 10).Select(i => TestData.Account(defaultTarget: Place(i + 1), userId: 2000 + i)).ToArray();
        using var harness = new LaunchServiceTests.Harness(accounts);
        harness.Api.PresenceHandler = (_, ids) => Task.FromResult<IReadOnlyList<UserPresence>>(
            ids.Select(id => new UserPresence(id, PresenceKind.InGame, null, null)).ToArray());
        for (var i = 0; i < accounts.Length; i++) await StartConfirmedAsync(harness, accounts[i], i + 1);
        var disconnectedAt = harness.Time.GetUtcNow();
        foreach (var account in accounts)
        {
            var pid = harness.Service.RunningClients[account.Id];
            harness.Logs.Enqueue(new ClientEvent(pid, ClientSignal.Disconnected));
        }

        await harness.AdvanceUntilAsync(() => harness.Processes.StartCount == 20, TimeSpan.FromSeconds(180));
        await harness.AdvanceUntilAsync(() => accounts.All(account => harness.Service.IsRunning(account.Id)), TimeSpan.FromSeconds(30));
        Assert.Equal(10, accounts.Count(account => harness.Service.IsRunning(account.Id)));
        var rejoinStarts = harness.UriBuilder.Calls.Skip(10).ToArray();
        Assert.InRange(DateTimeOffset.FromUnixTimeMilliseconds(rejoinStarts[0].LaunchTimeMs) - disconnectedAt,
            TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3.5));
        for (var i = 1; i < rejoinStarts.Length; i++)
        {
            var pause = DateTimeOffset.FromUnixTimeMilliseconds(rejoinStarts[i].LaunchTimeMs) -
                DateTimeOffset.FromUnixTimeMilliseconds(rejoinStarts[i - 1].LaunchTimeMs);
            Assert.True(pause >= TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task SwitchOffBeforeAndWhileWaitingPreventsRejoin()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var harness = new LaunchServiceTests.Harness(account);
        await StartConfirmedAsync(harness, account, 1);
        var pid = harness.Service.RunningClients[account.Id];
        await JoinAsync(harness, pid, 42);
        harness.Source.Settings.AutoRejoin = false;
        harness.Logs.Enqueue(new ClientEvent(pid, ClientSignal.Disconnected));
        await harness.AdvanceUntilAsync(() => harness.LastChange(account.Id)?.Message == "Verbindung getrennt.", TimeSpan.FromSeconds(2));
        Assert.Empty(harness.Processes.Closed);
        await harness.AdvanceFake(TimeSpan.FromSeconds(10));
        Assert.Equal(1, harness.Processes.StartCount);

        harness.Source.Settings.AutoRejoin = true;
        await JoinAsync(harness, pid, 42);
        harness.Logs.Enqueue(new ClientEvent(pid, ClientSignal.Disconnected));
        await harness.AdvanceUntilAsync(() => harness.LastStatus(account.Id) == AccountStatus.Queued, TimeSpan.FromSeconds(2));
        harness.Source.Settings.AutoRejoin = false;
        await harness.AdvanceUntilAsync(() => harness.LastStatus(account.Id) == AccountStatus.SignedIn, TimeSpan.FromSeconds(2));
        await harness.AdvanceFake(TimeSpan.FromSeconds(10));
        Assert.Equal(1, harness.Processes.StartCount);
    }

    [Fact]
    public async Task FailedRejoinAttemptsUseBackoffAndStopAfterFive()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var harness = new LaunchServiceTests.Harness(account);
        await StartConfirmedAsync(harness, account, 1);
        var pid = harness.Service.RunningClients[account.Id];
        await JoinAsync(harness, pid, 42);
        harness.Processes.Started = _ =>
        {
            if (harness.Processes.StartCount > 1)
                throw new RamException(ErrorCode.ClientDidNotStart, "Start fehlgeschlagen.", "Erneut versuchen.");
        };
        harness.Logs.Enqueue(new ClientEvent(pid, ClientSignal.Disconnected));

        var expectedDelays = new[] { 3, 10, 30, 60, 120 };
        for (var i = 0; i < expectedDelays.Length; i++)
        {
            var expectedStarts = i + 2;
            await harness.AdvanceUntilAsync(() => harness.Processes.StartCount >= expectedStarts,
                TimeSpan.FromSeconds(expectedDelays[i] + 3));
            Assert.Equal(expectedStarts, harness.Processes.StartCount);
        }
        await LaunchServiceTests.WaitForAsync(() => harness.LastStatus(account.Id) == AccountStatus.Error);
        Assert.StartsWith("Auto-Rejoin gestoppt:", harness.LastChange(account.Id)?.Message);
        var startTimes = harness.UriBuilder.Calls.Select(call => call.LaunchTimeMs).ToArray();
        for (var i = 1; i < expectedDelays.Length; i++)
        {
            var actual = TimeSpan.FromMilliseconds(startTimes[i + 1] - startTimes[i]);
            Assert.Equal(TimeSpan.FromSeconds(expectedDelays[i]), actual);
        }
        await harness.AdvanceFake(TimeSpan.FromSeconds(300));
        Assert.Equal(6, harness.Processes.StartCount);
    }

    [Fact]
    public async Task TwoMinutesInGameResetsBackoff()
    {
        var account = TestData.Account(defaultTarget: Place(42), userId: 1001);
        using var harness = new LaunchServiceTests.Harness(account);
        harness.Api.PresenceHandler = (_, _) => Task.FromResult<IReadOnlyList<UserPresence>>([
            new UserPresence(1001, PresenceKind.InGame, 42, null),
        ]);
        await StartConfirmedAsync(harness, account, 1);
        var firstPid = harness.Service.RunningClients[account.Id];
        await JoinAsync(harness, firstPid, 42);
        harness.Logs.Enqueue(new ClientEvent(firstPid, ClientSignal.Disconnected));
        await harness.AdvanceUntilAsync(() => harness.Processes.StartCount == 2 && harness.Service.RunningClients.ContainsKey(account.Id), TimeSpan.FromSeconds(15));
        var secondPid = harness.Service.RunningClients[account.Id];
        await JoinAsync(harness, secondPid, 42);
        await harness.AdvanceFake(TimeSpan.FromMinutes(2));
        harness.Logs.Enqueue(new ClientEvent(secondPid, ClientSignal.Disconnected));
        await harness.AdvanceUntilAsync(() => harness.LastChange(account.Id)?.Message == "Verbindung getrennt. Verbindet in 3 Sekunden neu.", TimeSpan.FromSeconds(2));
        await harness.AdvanceUntilAsync(() => harness.Processes.StartCount == 3, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task HomeScreenRejoinsLastJoinedPlace()
    {
        var account = TestData.Account();
        using var harness = new LaunchServiceTests.Harness(account);
        await StartConfirmedAsync(harness, account, 1);
        var pid = harness.Service.RunningClients[account.Id];
        await JoinAsync(harness, pid, 987654);
        harness.Logs.Enqueue(new ClientEvent(pid, ClientSignal.Disconnected));
        await harness.AdvanceUntilAsync(() => harness.Processes.StartCount == 2, TimeSpan.FromSeconds(5));
        var target = harness.UriBuilder.Calls[^1].Target;
        Assert.Equal(LaunchTargetKind.Place, target?.Kind);
        Assert.Equal(987654, target?.PlaceId);
    }

    [Fact]
    public async Task UnwatchedClientUsesPresenceFallbackButWatchedClientIgnoresIt()
    {
        var unwatched = TestData.Account(defaultTarget: Place(42), userId: 1001);
        var watched = TestData.Account(defaultTarget: Place(43), userId: 1002);
        using var harness = new LaunchServiceTests.Harness(unwatched, watched);
        var online = true;
        harness.Api.PresenceHandler = (_, ids) => Task.FromResult<IReadOnlyList<UserPresence>>(
            ids.Select(id => new UserPresence(id, online && id == 1001 ? PresenceKind.InGame : PresenceKind.Offline, null, null)).ToArray());
        await StartConfirmedAsync(harness, unwatched, 1);
        await StartConfirmedAsync(harness, watched, 2);
        var unwatchedPid = harness.Service.RunningClients[unwatched.Id];
        var watchedPid = harness.Service.RunningClients[watched.Id];
        await JoinAsync(harness, watchedPid, 43);
        harness.Logs.Watch(watchedPid);
        await harness.AdvanceUntilAsync(() => harness.LastStatus(unwatched.Id) == AccountStatus.InGame, TimeSpan.FromSeconds(40));
        online = false;

        await harness.AdvanceUntilAsync(() => harness.Processes.StartCount >= 3, TimeSpan.FromSeconds(100));
        Assert.Equal(AccountStatus.InGame, harness.LastStatus(watched.Id));
        Assert.DoesNotContain(harness.Processes.Closed, process => process.Pid == watchedPid);
        Assert.Contains(harness.Processes.Closed, process => process.Pid == unwatchedPid);
    }

    [Fact]
    public async Task StopEndsWaitingRejoin()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var harness = new LaunchServiceTests.Harness(account);
        await StartConfirmedAsync(harness, account, 1);
        var pid = harness.Service.RunningClients[account.Id];
        await JoinAsync(harness, pid, 42);
        harness.Logs.Enqueue(new ClientEvent(pid, ClientSignal.Disconnected));
        await harness.AdvanceUntilAsync(() => harness.LastStatus(account.Id) == AccountStatus.Queued, TimeSpan.FromSeconds(2));
        await harness.Service.StopAsync(account.Id);
        await harness.AdvanceUntilAsync(() => harness.LastStatus(account.Id) == AccountStatus.SignedIn, TimeSpan.FromSeconds(2));
        await harness.AdvanceFake(TimeSpan.FromSeconds(10));
        Assert.Equal(1, harness.Processes.StartCount);
    }

    [Fact]
    public async Task CancelQueueEndsWaitingRejoin()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var harness = new LaunchServiceTests.Harness(account);
        await StartConfirmedAsync(harness, account, 1);
        var pid = harness.Service.RunningClients[account.Id];
        await JoinAsync(harness, pid, 42);
        harness.Logs.Enqueue(new ClientEvent(pid, ClientSignal.Disconnected));
        await harness.AdvanceUntilAsync(() => harness.LastStatus(account.Id) == AccountStatus.Queued, TimeSpan.FromSeconds(2));
        harness.Service.CancelQueue();
        await harness.AdvanceUntilAsync(() => harness.LastStatus(account.Id) == AccountStatus.SignedIn, TimeSpan.FromSeconds(2));
        await harness.AdvanceFake(TimeSpan.FromSeconds(10));
        Assert.Equal(1, harness.Processes.StartCount);
    }

    [Fact]
    public void RejoinPolicyUsesConsecutiveFailureDelays()
    {
        var policy = new RejoinPolicy();
        Assert.Equal(TimeSpan.FromSeconds(3), policy.DelayForNextAttempt(3));
        policy.RecordFailure();
        Assert.Equal(TimeSpan.FromSeconds(10), policy.DelayForNextAttempt(3));
        policy.RecordFailure();
        Assert.Equal(TimeSpan.FromSeconds(30), policy.DelayForNextAttempt(3));
        policy.RecordFailure();
        Assert.Equal(TimeSpan.FromSeconds(60), policy.DelayForNextAttempt(3));
        policy.RecordFailure();
        Assert.Equal(TimeSpan.FromSeconds(120), policy.DelayForNextAttempt(3));
        policy.Reset();
        Assert.Equal(TimeSpan.FromSeconds(3), policy.DelayForNextAttempt(3));
    }

    [Fact]
    public async Task ServerTargetFallsBackToPlaceFromSecondAttempt()
    {
        var account = TestData.Account(defaultTarget: new LaunchTarget { Kind = LaunchTargetKind.Server, PlaceId = 42, JobId = "invented-job" }, userId: 1001);
        using var harness = new LaunchServiceTests.Harness(account);
        harness.Api.PresenceHandler = (_, _) => Task.FromResult<IReadOnlyList<UserPresence>>([
            new UserPresence(1001, PresenceKind.InGame, 42, null),
        ]);
        await StartConfirmedAsync(harness, account, 1);
        var firstPid = harness.Service.RunningClients[account.Id];
        await JoinAsync(harness, firstPid, 42);
        harness.Logs.Enqueue(new ClientEvent(firstPid, ClientSignal.Disconnected));
        await harness.AdvanceUntilAsync(() => harness.Processes.StartCount == 2 && harness.Service.RunningClients.ContainsKey(account.Id), TimeSpan.FromSeconds(15));
        Assert.Equal(LaunchTargetKind.Server, harness.UriBuilder.Calls[^1].Target?.Kind);
        var secondPid = harness.Service.RunningClients[account.Id];
        await JoinAsync(harness, secondPid, 42);
        harness.Logs.Enqueue(new ClientEvent(secondPid, ClientSignal.Disconnected));
        await harness.AdvanceUntilAsync(() => harness.Processes.StartCount == 3 && harness.Service.RunningClients.ContainsKey(account.Id), TimeSpan.FromSeconds(25));
        Assert.Equal(LaunchTargetKind.Place, harness.UriBuilder.Calls[^1].Target?.Kind);
        Assert.Equal(42, harness.UriBuilder.Calls[^1].Target?.PlaceId);
    }

    [Fact]
    public async Task RejoinWaitsForOldClientCloseButDelayRunsInParallel()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var harness = new LaunchServiceTests.Harness(account);
        await StartConfirmedAsync(harness, account, 1);
        var pid = harness.Service.RunningClients[account.Id];
        await JoinAsync(harness, pid, 42);
        var releaseClose = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Processes.CloseHandler = (process, _) => releaseClose.Task.ContinueWith(_ =>
        {
            harness.Processes.Remove(process.Pid);
        }, TaskContinuationOptions.ExecuteSynchronously);
        harness.Logs.Enqueue(new ClientEvent(pid, ClientSignal.Disconnected));
        await harness.AdvanceUntilAsync(() => harness.LastStatus(account.Id) == AccountStatus.Queued, TimeSpan.FromSeconds(2));
        await harness.AdvanceFake(TimeSpan.FromSeconds(4));
        Assert.Equal(1, harness.Processes.StartCount);
        releaseClose.SetResult(true);
        await harness.AdvanceUntilAsync(() => harness.Processes.StartCount == 2, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RestoredClientUsesJoinedPlaceInsteadOfDefaultTarget()
    {
        var account = TestData.Account(defaultTarget: Place(999));
        using var harness = new LaunchServiceTests.Harness(account);
        var process = TestData.Process(null, account.BrowserTrackerId);
        harness.Processes.AddProcess(process);
        await harness.Service.RestoreAsync([account]);
        await JoinAsync(harness, process.Pid, 555);
        harness.Logs.Enqueue(new ClientEvent(process.Pid, ClientSignal.Disconnected));
        await harness.AdvanceUntilAsync(() => harness.Processes.StartCount == 1, TimeSpan.FromSeconds(5));
        Assert.Equal(LaunchTargetKind.Place, harness.UriBuilder.Calls[^1].Target?.Kind);
        Assert.Equal(555, harness.UriBuilder.Calls[^1].Target?.PlaceId);
    }

    private static LaunchTarget Place(long id) => new() { Kind = LaunchTargetKind.Place, PlaceId = id };

    private static async Task StartConfirmedAsync(LaunchServiceTests.Harness harness, Account account, int expectedStarts)
    {
        harness.Service.Enqueue([account.Id], null);
        await LaunchServiceTests.WaitForAsync(() => harness.Processes.StartCount >= expectedStarts);
        await harness.AdvanceUntilAsync(() => harness.Service.IsRunning(account.Id), TimeSpan.FromSeconds(30));
    }

    private static async Task JoinAsync(LaunchServiceTests.Harness harness, int pid, long placeId)
    {
        var accountId = harness.Service.RunningClients.First(pair => pair.Value == pid).Key;
        harness.Logs.Enqueue(new ClientEvent(pid, ClientSignal.Joined, placeId));
        await harness.AdvanceUntilAsync(() => harness.LastStatus(accountId) == AccountStatus.InGame, TimeSpan.FromSeconds(2));
    }
}
