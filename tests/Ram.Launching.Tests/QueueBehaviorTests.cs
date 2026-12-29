using Ram.Core;
using Harness = Ram.Launching.Tests.LaunchServiceTests.Harness;

namespace Ram.Launching.Tests;

public sealed class QueueBehaviorTests
{
    [Fact]
    public async Task FiveAccountsAreSerialAndRespectLaunchPause()
    {
        var accounts = Enumerable.Range(0, 5).Select(i => TestData.Account(userId: 3000 + i)).ToArray();
        using var harness = NewHarness(accounts);
        harness.Service.Enqueue(accounts.Select(account => account.Id).ToArray(), null);

        await harness.AdvanceUntilAsync(() => harness.Processes.StartCount == 5 && accounts.All(account => harness.Service.IsRunning(account.Id)),
            TimeSpan.FromSeconds(90));
        var starts = harness.UriBuilder.Calls;
        Assert.Equal(5, starts.Count);
        for (var i = 1; i < starts.Count; i++)
            Assert.True(starts[i].LaunchTimeMs - starts[i - 1].LaunchTimeMs >= 3000);
    }

    [Fact]
    public async Task OneFailureDoesNotStopFollowingAccounts()
    {
        var first = TestData.Account(userId: 1001);
        var second = TestData.Account(userId: 1002);
        using var harness = NewHarness(first, second);
        harness.Api.TicketErrors[first.Id] = new Queue<Exception>([
            new RamException(ErrorCode.RobloxNotInstalled, "Roblox fehlt.", "Installieren Sie Roblox."),
        ]);
        harness.Service.Enqueue([first.Id, second.Id], null);

        await harness.AdvanceUntilAsync(() => harness.Service.IsRunning(second.Id), TimeSpan.FromSeconds(30));
        Assert.Equal(AccountStatus.Error, harness.LastStatus(first.Id));
        Assert.Equal("Roblox fehlt.", harness.LastChange(first.Id)?.Message);
        Assert.Equal(AccountStatus.ClientOpen, harness.LastStatus(second.Id));
    }

    [Fact]
    public async Task SessionExpiredVerificationAndUnknownErrorsAreMapped()
    {
        var expired = TestData.Account(userId: 1001);
        var verification = TestData.Account(userId: 1002);
        var unknown = TestData.Account(userId: 1003);
        using var harness = NewHarness(expired, verification, unknown);
        harness.Api.TicketErrors[expired.Id] = Errors(new RamException(ErrorCode.SessionExpired, "Sitzung abgelaufen.", "Erneut anmelden."));
        harness.Api.TicketErrors[verification.Id] = Errors(new RamException(ErrorCode.VerificationRequired, "Bestätigung nötig.", "Bestätigen Sie die Anfrage."));
        harness.Api.TicketErrors[unknown.Id] = Errors(new RamException(ErrorCode.InvalidTarget, "Ziel ungültig.", "Anderes Ziel wählen."));
        harness.Service.Enqueue([expired.Id, verification.Id, unknown.Id], null);

        await harness.AdvanceUntilAsync(() => harness.LastStatus(unknown.Id) == AccountStatus.Error, TimeSpan.FromSeconds(70));
        Assert.Equal(AccountStatus.SessionExpired, harness.LastStatus(expired.Id));
        Assert.Equal(AccountStatus.Error, harness.LastStatus(verification.Id));
        Assert.Equal("Bestätigung nötig.", harness.LastChange(verification.Id)?.Message);
        Assert.Equal("Ziel ungültig.", harness.LastChange(unknown.Id)?.Message);
        Assert.Equal("Anderes Ziel wählen.", harness.LastChange(unknown.Id)?.Hint);
    }

    [Fact]
    public async Task NetworkUnavailableRetriesOnceAndUnexpectedErrorsAreGeneric()
    {
        var network = TestData.Account(userId: 1001);
        var unexpected = TestData.Account(userId: 1002);
        using var harness = NewHarness(network, unexpected);
        harness.Api.TicketErrors[network.Id] = Errors(
            new RamException(ErrorCode.NetworkUnavailable, "Netzwerk fehlt.", "Verbinden Sie sich."),
            new RamException(ErrorCode.NetworkUnavailable, "Netzwerk weiterhin fehlt.", "Später versuchen."));
        harness.Api.TicketErrors[unexpected.Id] = Errors(new InvalidOperationException("invented-ticket invented-cookie"));
        harness.Service.Enqueue([network.Id, unexpected.Id], null);

        await harness.AdvanceUntilAsync(() => harness.LastStatus(unexpected.Id) == AccountStatus.Error, TimeSpan.FromSeconds(20));
        Assert.Equal(2, harness.Api.TicketRequests.Count(id => id == network.Id));
        Assert.Equal("Netzwerk weiterhin fehlt.", harness.LastChange(network.Id)?.Message);
        Assert.DoesNotContain(harness.Changes, change => change.Message?.Contains("invented-ticket", StringComparison.Ordinal) == true ||
            change.Message?.Contains("invented-cookie", StringComparison.Ordinal) == true);
        Assert.Equal("Ein unerwarteter Fehler ist beim Starten des Clients aufgetreten.", harness.LastChange(unexpected.Id)?.Message);
    }

    [Fact]
    public async Task RateLimitWaitsAndRetriesThreeTimes()
    {
        var account = TestData.Account(userId: 1001);
        using var harness = NewHarness(account);
        harness.Api.TicketErrors[account.Id] = Errors(
            new RamException(ErrorCode.RateLimited, "Langsam.", "Warten.") { RetryAfter = TimeSpan.FromSeconds(2) },
            new RamException(ErrorCode.RateLimited, "Langsam.", "Warten.") { RetryAfter = TimeSpan.FromSeconds(2) },
            new RamException(ErrorCode.RateLimited, "Langsam.", "Warten.") { RetryAfter = TimeSpan.FromSeconds(2) });
        var requestTimes = new List<DateTimeOffset>();
        harness.Api.TicketRequested = _ => requestTimes.Add(harness.Time.GetUtcNow());
        harness.Service.Enqueue([account.Id], null);

        await harness.AdvanceUntilAsync(() => harness.Service.IsRunning(account.Id), TimeSpan.FromSeconds(30));
        Assert.Equal(4, harness.Api.TicketRequests.Count(id => id == account.Id));
        Assert.True(requestTimes.Count >= 4);
        for (var i = 1; i < 4; i++) Assert.True(requestTimes[i] - requestTimes[i - 1] >= TimeSpan.FromSeconds(2));
        Assert.Contains(harness.Changes, change => change.Message?.Contains("Roblox bremst gerade", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task TicketIsRequestedOnlyAfterPreviousClientIsConfirmed()
    {
        var first = TestData.Account(userId: 1001);
        var second = TestData.Account(userId: 1002);
        using var harness = NewHarness(first, second);
        var firstWasRunning = new List<bool>();
        harness.Api.TicketRequested = id =>
        {
            if (id == second.Id) firstWasRunning.Add(harness.Service.IsRunning(first.Id)); // The event itself may arrive later.
        };
        harness.Service.Enqueue([first.Id, second.Id], null);

        await harness.AdvanceUntilAsync(() => harness.Service.IsRunning(second.Id), TimeSpan.FromSeconds(30));
        Assert.True(Assert.Single(firstWasRunning));
    }

    [Fact]
    public async Task MatchingUsesLaunchTimeAndIgnoresInterleavedForeignProcess()
    {
        var account = TestData.Account(userId: 1001);
        using var harness = NewHarness(account);
        harness.Processes.AutoAdd = false;
        harness.Service.Enqueue([account.Id], null);
        await LaunchServiceTests.WaitForAsync(() => harness.Processes.StartCount == 1);
        var launchTime = harness.UriBuilder.Calls[0].LaunchTimeMs;
        var foreign = TestData.Process(launchTime + 1, account.BrowserTrackerId);
        var expected = TestData.Process(launchTime, account.BrowserTrackerId);
        harness.Processes.AddProcess(foreign);
        harness.Processes.AddProcess(expected);

        await harness.AdvanceUntilAsync(() => harness.Service.IsRunning(account.Id), TimeSpan.FromSeconds(15));
        Assert.Equal(expected.Pid, harness.Service.RunningClients[account.Id]);
    }

    [Fact]
    public async Task FallbackAcceptsExactlyOneNewProcess()
    {
        var account = TestData.Account(userId: 1001);
        using var harness = NewHarness(account);
        harness.Processes.AutoAdd = false;
        harness.Service.Enqueue([account.Id], null);
        await LaunchServiceTests.WaitForAsync(() => harness.Processes.StartCount == 1);
        var expected = TestData.Process(null, account.BrowserTrackerId);
        harness.Processes.AddProcess(expected);

        await harness.AdvanceUntilAsync(() => harness.Service.IsRunning(account.Id), TimeSpan.FromSeconds(15));
        Assert.Equal(expected.Pid, harness.Service.RunningClients[account.Id]);
    }

    [Fact]
    public async Task FallbackRejectsTwoCandidatesAndClientNeverAppearsFails()
    {
        var account = TestData.Account(userId: 1001);
        using var harness = NewHarness(account);
        harness.Processes.AutoAdd = false;
        harness.Service.Enqueue([account.Id], null);
        await LaunchServiceTests.WaitForAsync(() => harness.Processes.StartCount == 1);
        harness.Processes.AddProcess(TestData.Process(null, account.BrowserTrackerId));
        harness.Processes.AddProcess(TestData.Process(null, account.BrowserTrackerId));

        await harness.AdvanceUntilAsync(() => harness.LastStatus(account.Id) == AccountStatus.Error, TimeSpan.FromSeconds(130));
        Assert.Equal("Der Roblox-Client ist nicht gestartet oder sein Fenster ist nicht erschienen.", harness.LastChange(account.Id)?.Message);
        Assert.False(harness.Service.IsRunning(account.Id));
    }

    [Fact]
    public async Task ProcessReplacedDuringStartupIsAccepted()
    {
        var account = TestData.Account(userId: 1001);
        using var harness = NewHarness(account);
        harness.Processes.AutoAdd = false;
        harness.Service.Enqueue([account.Id], null);
        await LaunchServiceTests.WaitForAsync(() => harness.Processes.StartCount == 1);
        var launchTime = harness.UriBuilder.Calls[0].LaunchTimeMs;
        var oldProcess = TestData.Process(launchTime, account.BrowserTrackerId, visible: false);
        harness.Processes.AddProcess(oldProcess);
        await harness.AdvanceFake(TimeSpan.FromSeconds(1));
        harness.Processes.Remove(oldProcess.Pid);
        var replacement = TestData.Process(launchTime, account.BrowserTrackerId, visible: true);
        harness.Processes.AddProcess(replacement);

        await harness.AdvanceUntilAsync(() => harness.Service.IsRunning(account.Id), TimeSpan.FromSeconds(20));
        Assert.Equal(replacement.Pid, harness.Service.RunningClients[account.Id]);
    }

    [Fact]
    public async Task ClosedClientAndPresenceUpdateStatuses()
    {
        var account = TestData.Account(defaultTarget: new LaunchTarget { Kind = LaunchTargetKind.Place, PlaceId = 42 }, userId: 1001);
        using var harness = NewHarness(account);
        harness.Source.Settings.AutoRejoin = true;
        await StartConfirmedAsync(harness, account, 1);
        var pid = harness.Service.RunningClients[account.Id];
        harness.Processes.Remove(pid);
        await harness.AdvanceUntilAsync(() => harness.LastStatus(account.Id) == AccountStatus.SignedIn, TimeSpan.FromSeconds(3));
        Assert.False(harness.Service.IsRunning(account.Id));
        Assert.Equal(1, harness.Processes.StartCount);

        harness.Service.Enqueue([account.Id], null);
        await LaunchServiceTests.WaitForAsync(() => harness.Processes.StartCount == 2);
        await harness.AdvanceUntilAsync(() => harness.Service.IsRunning(account.Id), TimeSpan.FromSeconds(15));
        harness.Api.PresenceHandler = (_, _) => Task.FromResult<IReadOnlyList<UserPresence>>([
            new UserPresence(1001, PresenceKind.InGame, null, null),
        ]);
        await harness.AdvanceUntilAsync(() => harness.LastStatus(account.Id) == AccountStatus.InGame, TimeSpan.FromSeconds(35));
    }

    [Fact]
    public async Task StopWorksForQueuedLaunchingAndRunningAccounts()
    {
        var queued = TestData.Account(userId: 1001);
        var current = TestData.Account(userId: 1002);
        using (var harness = NewHarness(queued, current))
        {
            var gate = new TaskCompletionSource<GuardState>(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Guard.EnsureHandler = _ => gate.Task;
            harness.Service.Enqueue([current.Id, queued.Id], null);
            await LaunchServiceTests.WaitForAsync(() => harness.Guard.EnsureCalls == 1);
            await harness.Service.StopAsync(queued.Id);
            await LaunchServiceTests.WaitForAsync(() => harness.LastStatus(queued.Id) == AccountStatus.SignedIn);
            gate.SetResult(GuardState.Active);
            await harness.AdvanceUntilAsync(() => harness.Service.IsRunning(current.Id), TimeSpan.FromSeconds(15));
            Assert.Equal(1, harness.Processes.StartCount);
        }

        var launching = TestData.Account(userId: 2001);
        using (var harness = NewHarness(launching))
        {
            harness.Processes.AutoAdd = false;
            harness.Service.Enqueue([launching.Id], null);
            await LaunchServiceTests.WaitForAsync(() => harness.Processes.StartCount == 1);
            await harness.Service.StopAsync(launching.Id);
            var process = TestData.Process(harness.UriBuilder.Calls[0].LaunchTimeMs, launching.BrowserTrackerId);
            harness.Processes.AddProcess(process);
            await harness.AdvanceUntilAsync(() => harness.Processes.Closed.Any(closed => closed.Pid == process.Pid), TimeSpan.FromSeconds(5));
            Assert.False(harness.Service.IsRunning(launching.Id));
        }

        var running = TestData.Account(userId: 3001);
        using (var harness = NewHarness(running))
        {
            await StartConfirmedAsync(harness, running, 1);
            var pid = harness.Service.RunningClients[running.Id];
            await harness.Service.StopAsync(running.Id);
            Assert.Contains(harness.Processes.Closed, process => process.Pid == pid);
            Assert.False(harness.Service.IsRunning(running.Id));
            await harness.AdvanceFake(TimeSpan.FromSeconds(10));
            Assert.Equal(1, harness.Processes.StartCount);
        }
    }

    [Fact]
    public async Task StopDuringVerificationPauseReleasesTheQueue()
    {
        var first = TestData.Account(userId: 1001);
        var second = TestData.Account(userId: 1002);
        using var harness = NewHarness(first, second);
        harness.Api.TicketErrors[first.Id] = Errors(new RamException(ErrorCode.VerificationRequired, "Bestätigung.", "Bestätigen."));
        harness.Service.Enqueue([first.Id, second.Id], null);
        await LaunchServiceTests.WaitForAsync(() => harness.LastStatus(first.Id) == AccountStatus.Error);
        await harness.Service.StopAsync(first.Id);
        await harness.AdvanceUntilAsync(() => harness.Service.IsRunning(second.Id), TimeSpan.FromSeconds(15));
        Assert.Equal(1, harness.Processes.StartCount);
    }

    [Fact]
    public async Task CancelQueueAndThrowingHandlerDoNotBreakService()
    {
        var accounts = Enumerable.Range(0, 3).Select(i => TestData.Account(userId: 4000 + i)).ToArray();
        using var harness = NewHarness(accounts);
        var gate = new TaskCompletionSource<GuardState>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Guard.EnsureHandler = _ => gate.Task;
        var handled = 0;
        harness.Service.StateChanged += _ => throw new InvalidOperationException("handler");
        harness.Service.StateChanged += _ => Interlocked.Increment(ref handled);
        harness.Service.Enqueue(accounts.Select(account => account.Id).ToArray(), null);
        await LaunchServiceTests.WaitForAsync(() => harness.Guard.EnsureCalls == 1);
        harness.Service.CancelQueue();
        await LaunchServiceTests.WaitForAsync(() => harness.LastStatus(accounts[1].Id) == AccountStatus.SignedIn &&
            harness.LastStatus(accounts[2].Id) == AccountStatus.SignedIn);
        gate.SetResult(GuardState.Active);
        await harness.AdvanceUntilAsync(() => harness.Service.IsRunning(accounts[0].Id), TimeSpan.FromSeconds(15));
        Assert.Equal(1, harness.Processes.StartCount);
        Assert.True(handled > 0);
    }

    [Fact]
    public async Task HundredQueuedAccountsAreStartedOnceEach()
    {
        var accounts = Enumerable.Range(0, 100).Select(i => TestData.Account(userId: 5000 + i)).ToArray();
        using var harness = NewHarness(accounts);
        harness.Service.Enqueue(accounts.Select(account => account.Id).ToArray(), null);
        await harness.AdvanceUntilAsync(() => harness.Processes.StartCount == 100 && accounts.All(account => harness.Service.IsRunning(account.Id)),
            TimeSpan.FromSeconds(700));
        Assert.Equal(100, harness.UriBuilder.Calls.Select(call => call.LaunchTimeMs).Distinct().Count());
        Assert.Equal(100, harness.Processes.StartCount);
    }

    [Fact]
    public async Task DisposeCancelsEvenANonCooperativeGuardCall()
    {
        var account = TestData.Account();
        using var harness = NewHarness(account);
        var never = new TaskCompletionSource<GuardState>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Guard.EnsureHandler = _ => never.Task;
        harness.Service.Enqueue([account.Id], null);
        await LaunchServiceTests.WaitForAsync(() => harness.Guard.EnsureCalls == 1);
        var disposal = harness.Service.DisposeAsync().AsTask();
        var completed = await Task.WhenAny(disposal, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.Same(disposal, completed);
        await disposal;
    }

    [Fact]
    public async Task RestoreUsesNewestMatchingProcess()
    {
        var account = TestData.Account();
        using var harness = NewHarness(account);
        var older = new RobloxProcess(10, DateTimeOffset.UnixEpoch.AddMinutes(1), true, false, null, account.BrowserTrackerId);
        var newer = new RobloxProcess(11, DateTimeOffset.UnixEpoch.AddMinutes(2), true, false, null, account.BrowserTrackerId);
        var tray = new RobloxProcess(12, DateTimeOffset.UnixEpoch.AddMinutes(3), true, true, null, account.BrowserTrackerId);
        harness.Processes.AddProcess(older);
        harness.Processes.AddProcess(newer);
        harness.Processes.AddProcess(tray);

        await harness.Service.RestoreAsync([account]);
        Assert.Equal(newer.Pid, harness.Service.RunningClients[account.Id]);
        await LaunchServiceTests.WaitForAsync(() => harness.LastStatus(account.Id) == AccountStatus.ClientOpen);
        await ((ILaunchService)harness.Service).RestoreAsync();
    }

    private static Harness NewHarness(params Account[] accounts)
    {
        var harness = new Harness(accounts);
        harness.Source.Settings.AutoRejoin = false;
        return harness;
    }

    private static Queue<Exception> Errors(params Exception[] errors) => new(errors);

    private static async Task StartConfirmedAsync(Harness harness, Account account, int expectedStarts)
    {
        harness.Service.Enqueue([account.Id], null);
        await LaunchServiceTests.WaitForAsync(() => harness.Processes.StartCount >= expectedStarts);
        await harness.AdvanceUntilAsync(() => harness.Service.IsRunning(account.Id), TimeSpan.FromSeconds(15));
    }
}
