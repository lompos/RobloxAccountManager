using Ram.Core;

namespace Ram.Launching.Tests;

/// <summary>
/// When a Roblox window closes, Roblox starts itself again without a window ("--launch-to-tray").
/// That client takes over the next launch, and the process we started ends at once.
/// </summary>
public sealed class TrayClientTests
{
    private static LaunchTarget Place(long id) => new() { Kind = LaunchTargetKind.Place, PlaceId = id };

    [Fact]
    public async Task Idle_tray_client_is_closed_before_the_launch()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var h = new LaunchServiceTests.Harness(account);
        var tray = h.Processes.AddProcess(visible: false, tray: true);
        h.Processes.Started = _ => Assert.DoesNotContain(h.Processes.Snapshot(), p => p.Pid == tray.Pid);
        h.Service.Enqueue([account.Id], null);
        await h.AdvanceUntilAsync(() => h.Service.IsRunning(account.Id), TimeSpan.FromSeconds(30));
        Assert.Equal(tray.Pid, Assert.Single(h.Processes.Closed).Pid);
        Assert.NotEqual(tray.Pid, h.Service.RunningClients[account.Id]);
    }

    [Fact]
    public async Task Tray_client_with_a_window_is_a_running_game_and_stays_open()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var h = new LaunchServiceTests.Harness(account);
        var game = h.Processes.AddProcess(visible: true, tray: true);
        h.Service.Enqueue([account.Id], null);
        await h.AdvanceUntilAsync(() => h.Service.IsRunning(account.Id), TimeSpan.FromSeconds(30));
        Assert.Empty(h.Processes.Closed);
        Assert.NotEqual(game.Pid, h.Service.RunningClients[account.Id]);
    }

    [Fact]
    public async Task Launch_that_a_late_tray_client_took_over_is_recognised()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var h = new LaunchServiceTests.Harness(account);
        h.Processes.AutoAdd = false;
        var foreign = h.Processes.AddProcess(visible: true, tray: true);
        h.Processes.Started = _ => h.Processes.AddProcess(visible: true, tray: true);
        h.Service.Enqueue([account.Id], null);
        await h.AdvanceUntilAsync(() => h.Service.IsRunning(account.Id), TimeSpan.FromSeconds(30));
        Assert.NotEqual(foreign.Pid, h.Service.RunningClients[account.Id]);
        Assert.Equal(AccountStatus.ClientOpen, h.LastStatus(account.Id));
        Assert.Empty(h.Processes.Closed);
    }

    [Fact]
    public async Task Launch_is_recognised_although_the_started_process_was_seen_before_it_handed_over()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var h = new LaunchServiceTests.Harness(account);
        h.Processes.VisibleOnStart = false;
        h.Service.Enqueue([account.Id], null);
        await h.AdvanceUntilAsync(() => h.Processes.StartCount == 1, TimeSpan.FromSeconds(30));
        // The process we started has been seen without a window. Now it ends and a tray client opens the game.
        await h.AdvanceFake(TimeSpan.FromSeconds(1));
        var started = Assert.Single(h.Processes.Snapshot());
        h.Processes.Remove(started.Pid);
        await h.AdvanceFake(TimeSpan.FromSeconds(10));
        var tray = h.Processes.AddProcess(visible: true, tray: true);
        await h.AdvanceUntilAsync(() => h.Service.IsRunning(account.Id), TimeSpan.FromSeconds(30));
        Assert.Equal(tray.Pid, h.Service.RunningClients[account.Id]);
        Assert.Equal(AccountStatus.ClientOpen, h.LastStatus(account.Id));
    }
    [Fact]
    public async Task Tray_client_that_could_not_be_closed_is_recognised_when_its_window_opens()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var h = new LaunchServiceTests.Harness(account);
        h.Processes.AutoAdd = false;
        h.Processes.CloseHandler = (_, _) => throw new InvalidOperationException("Access denied.");
        var tray = h.Processes.AddProcess(visible: false, tray: true);
        h.Processes.Started = _ =>
        {
            h.Processes.Remove(tray.Pid);
            h.Processes.AddProcess(tray with { HasVisibleWindow = true });
        };
        h.Service.Enqueue([account.Id], null);
        await h.AdvanceUntilAsync(() => h.Service.IsRunning(account.Id), TimeSpan.FromSeconds(30));
        Assert.Equal(tray.Pid, h.Service.RunningClients[account.Id]);
    }

    [Fact]
    public async Task Settings_are_written_after_the_tray_client_closed_and_an_error_there_does_not_stop_the_launch()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var h = new LaunchServiceTests.Harness(account);
        h.Processes.AddProcess(visible: false, tray: true);
        var clientsBefore = -1;
        h.BeforeStart = () => { clientsBefore = h.Processes.Snapshot().Count; throw new InvalidOperationException(); };
        h.Service.Enqueue([account.Id], null);
        await h.AdvanceUntilAsync(() => h.Service.IsRunning(account.Id), TimeSpan.FromSeconds(30));
        Assert.Equal(0, clientsBefore);
    }

    [Fact]
    public async Task Rejoin_works_although_the_closed_client_leaves_a_tray_client_behind()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var h = new LaunchServiceTests.Harness(account);
        h.Service.Enqueue([account.Id], null);
        await h.AdvanceUntilAsync(() => h.Service.IsRunning(account.Id), TimeSpan.FromSeconds(30));
        var first = h.Service.RunningClients[account.Id];
        h.Logs.Enqueue(new ClientEvent(first, ClientSignal.Joined, 42));
        await h.AdvanceUntilAsync(() => h.LastStatus(account.Id) == AccountStatus.InGame, TimeSpan.FromSeconds(2));
        h.Processes.CloseHandler = (process, _) =>
        {
            h.Processes.Remove(process.Pid);
            if (process.Pid == first) h.Processes.AddProcess(visible: false, tray: true);
            return Task.CompletedTask;
        };
        h.Logs.Enqueue(new ClientEvent(first, ClientSignal.Disconnected, null, 277));
        await h.AdvanceUntilAsync(() => h.Processes.StartCount == 2, TimeSpan.FromSeconds(8));
        Assert.DoesNotContain(h.Processes.Snapshot(), p => p.IsTrayClient);
        await h.AdvanceUntilAsync(() => h.Service.IsRunning(account.Id) && h.Service.RunningClients[account.Id] != first, TimeSpan.FromSeconds(30));
    }
}