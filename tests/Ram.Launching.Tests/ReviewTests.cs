using Ram.Core;

namespace Ram.Launching.Tests;

/// <summary>Everyday situations that went wrong in review.</summary>
public sealed class ReviewTests
{
    private static LaunchTarget Place(long id) => new() { Kind = LaunchTargetKind.Place, PlaceId = id };

    private static async Task<int> StartAsync(LaunchServiceTests.Harness h, Account account)
    {
        h.Service.Enqueue([account.Id], null);
        await h.AdvanceUntilAsync(() => h.Service.IsRunning(account.Id), TimeSpan.FromSeconds(30));
        return h.Service.RunningClients[account.Id];
    }

    private static async Task JoinAsync(LaunchServiceTests.Harness h, Account account, int pid)
    {
        h.Logs.Enqueue(new ClientEvent(pid, ClientSignal.Joined, 42));
        await h.AdvanceUntilAsync(() => h.LastStatus(account.Id) == AccountStatus.InGame, TimeSpan.FromSeconds(2));
    }

    private static void SetPresence(LaunchServiceTests.Harness h, PresenceKind kind) =>
        h.Api.PresenceHandler = (_, ids) => Task.FromResult<IReadOnlyList<UserPresence>>([.. ids.Select(id => new UserPresence(id, kind, null, null))]);

    [Fact]
    public async Task Client_waiting_for_a_captcha_is_never_closed()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var h = new LaunchServiceTests.Harness(account);
        SetPresence(h, PresenceKind.Website);
        await StartAsync(h, account);
        await h.AdvanceFake(TimeSpan.FromMinutes(5));
        Assert.Empty(h.Processes.Closed);
        Assert.Equal(1, h.Processes.StartCount);
        Assert.Contains("Sicherheitsabfrage", h.LastChange(account.Id)?.Message);
    }

    [Fact]
    public async Task Account_can_be_started_again_after_a_crash_without_rejoin()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var h = new LaunchServiceTests.Harness(account);
        h.Source.Settings.AutoRejoin = false;
        var pid = await StartAsync(h, account);
        await JoinAsync(h, account, pid);
        h.Processes.Remove(pid);
        await h.AdvanceUntilAsync(() => h.LastStatus(account.Id) == AccountStatus.SignedIn, TimeSpan.FromSeconds(3));
        await StartAsync(h, account);
        Assert.Equal(2, h.Processes.StartCount);
    }

    [Fact]
    public async Task Stopping_a_start_does_not_hold_up_the_next_account()
    {
        var (first, second) = (TestData.Account(userId: 1), TestData.Account(userId: 2));
        using var h = new LaunchServiceTests.Harness(first, second);
        h.Processes.AutoAdd = false;
        h.Service.Enqueue([first.Id, second.Id], null);
        await LaunchServiceTests.WaitForAsync(() => h.Processes.StartCount == 1);
        await h.Service.StopAsync(first.Id);
        h.Processes.AutoAdd = true;
        await h.AdvanceUntilAsync(() => h.Processes.StartCount == 2, TimeSpan.FromSeconds(25));
    }

    [Fact]
    public async Task Stop_and_start_again_leaves_only_one_client()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var h = new LaunchServiceTests.Harness(account);
        h.Processes.VisibleOnStart = false;
        h.Service.Enqueue([account.Id], null);
        await LaunchServiceTests.WaitForAsync(() => h.Processes.StartCount == 1);
        await h.Service.StopAsync(account.Id);
        h.Processes.VisibleOnStart = true;
        await StartAsync(h, account);
        Assert.Single(h.Processes.Snapshot());
        Assert.Equal(2, h.Processes.StartCount);
    }

    [Fact]
    public async Task Connection_loss_after_a_failed_teleport_rejoins()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var h = new LaunchServiceTests.Harness(account);
        var pid = await StartAsync(h, account);
        await JoinAsync(h, account, pid);
        h.Logs.Enqueue(new ClientEvent(pid, ClientSignal.Teleporting));
        h.Logs.Enqueue(new ClientEvent(pid, ClientSignal.Disconnected));
        await h.AdvanceUntilAsync(() => h.Processes.StartCount == 2, TimeSpan.FromSeconds(6));
    }

    [Fact]
    public async Task Reconnecting_inside_roblox_needs_no_rejoin()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var h = new LaunchServiceTests.Harness(account);
        var pid = await StartAsync(h, account);
        var sent = false;
        h.Logs.PollHandler = _ =>
        {
            if (sent) return [];
            sent = true;
            return [new ClientEvent(pid, ClientSignal.Joined, 42), new ClientEvent(pid, ClientSignal.Disconnected), new ClientEvent(pid, ClientSignal.Joined, 42)];
        };
        await h.AdvanceFake(TimeSpan.FromSeconds(15));
        Assert.Equal(AccountStatus.InGame, h.LastStatus(account.Id));
        Assert.Equal(1, h.Processes.StartCount);
    }

    [Fact]
    public async Task Unknown_log_wording_is_covered_by_the_online_status()
    {
        var account = TestData.Account(defaultTarget: Place(42));
        using var h = new LaunchServiceTests.Harness(account);
        SetPresence(h, PresenceKind.InGame);
        var pid = await StartAsync(h, account);
        h.Logs.Watch(pid);
        await JoinAsync(h, account, pid);
        await h.AdvanceFake(TimeSpan.FromSeconds(65));
        SetPresence(h, PresenceKind.Website);
        await h.AdvanceFake(TimeSpan.FromSeconds(80));
        Assert.Equal(1, h.Processes.StartCount);
        await h.AdvanceUntilAsync(() => h.Processes.StartCount == 2, TimeSpan.FromSeconds(80));
    }

    [Fact]
    public async Task Missing_guard_is_not_blamed_on_a_roblox_window()
    {
        var account = TestData.Account();
        using var h = new LaunchServiceTests.Harness(account);
        h.Guard.State = GuardState.NotRunning;
        h.Service.Enqueue([account.Id], null);
        await LaunchServiceTests.WaitForAsync(() => h.LastStatus(account.Id) == AccountStatus.Error);
        Assert.Contains("Wächter", h.LastChange(account.Id)?.Message);
    }
}