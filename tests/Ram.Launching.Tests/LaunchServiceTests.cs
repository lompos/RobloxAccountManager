using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;
using Ram.Core;

namespace Ram.Launching.Tests;

public sealed class LaunchServiceTests
{
    [Fact]
    public async Task GuardBlockedDoesNotStartAnyClient()
    {
        using var harness = new Harness(TestData.Account());
        harness.Guard.State = GuardState.BlockedByOpenClient;
        var changes = new List<AccountStateChange>();
        harness.Service.StateChanged += changes.Add;

        harness.Service.Enqueue([harness.Account.Id], null);

        await WaitForAsync(() => changes.Any(c => c.AccountId == harness.Account.Id && c.Status == AccountStatus.Error));
        Assert.Empty(harness.Processes.StartUris);
        Assert.Contains(changes, c => c.Hint?.Contains("Close Roblox and continue", StringComparison.Ordinal) == true);

        harness.Guard.State = GuardState.Active;
        harness.Service.Enqueue([harness.Account.Id], null);
        await harness.AdvanceUntilAsync(() => harness.Processes.StartCount == 1, TimeSpan.FromSeconds(5));
        Assert.Single(harness.Processes.StartUris);
    }

    [Fact]
    public async Task SameAccountTwiceStartsOnlyOnce()
    {
        using var harness = new Harness(TestData.Account());
        harness.Service.Enqueue([harness.Account.Id], null);
        harness.Service.Enqueue([harness.Account.Id], null);

        await WaitForAsync(() => harness.Processes.StartUris.Count == 1);
        await harness.AdvanceUntilAsync(() => harness.ServiceRunning(harness.Account.Id), TimeSpan.FromSeconds(20));
        Assert.Single(harness.Processes.StartUris);
    }

    [Fact]
    public async Task RamErrorOnlyFailsItsAccount()
    {
        var first = TestData.Account(userId: 1001);
        var second = TestData.Account(userId: 1002);
        using var harness = new Harness(first, second);
        harness.Api.TicketErrors[first.Id] = new Queue<Exception>([
            new RamException(ErrorCode.RobloxNotInstalled, "Roblox fehlt.", "Installieren Sie Roblox."),
        ]);

        harness.Service.Enqueue([first.Id, second.Id], null);

        await WaitForAsync(() => harness.Processes.StartUris.Count == 1);
        await harness.AdvanceUntilAsync(() => harness.ServiceRunning(second.Id), TimeSpan.FromSeconds(30));
        Assert.Equal(AccountStatus.Error, harness.LastStatus(first.Id));
        Assert.Equal(AccountStatus.ClientOpen, harness.LastStatus(second.Id));
    }

    internal static async Task WaitForAsync(Func<bool> condition)
    {
        var limit = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > limit) throw new TimeoutException("Condition was not reached.");
            await Task.Delay(10);
        }
    }

    internal sealed class Harness : IDisposable
    {
        public Harness(params Account[] accounts)
        {
            Accounts = accounts;
            Account = accounts[0];
            Source = new FakeAccountSource(accounts);
            Api = new FakeRobloxApi();
            UriBuilder = new FakeLaunchUriBuilder();
            Guard = new FakeInstanceGuard();
            Processes = new FakeRobloxProcesses();
            Logs = new FakeClientLogWatcher();
            Config = new RobloxConfig();
            Time = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
            Service = new LaunchService(Source, Api, UriBuilder, Guard, Processes, Logs, Config, Time, () => BeforeStart?.Invoke());
            Service.StateChanged += change =>
            {
                Changes.Enqueue(change);
                _last[change.AccountId] = change;
            };
        }

        public Account[] Accounts { get; }
        public Account Account { get; }
        public FakeAccountSource Source { get; }
        public FakeRobloxApi Api { get; }
        public FakeLaunchUriBuilder UriBuilder { get; }
        public FakeInstanceGuard Guard { get; }
        public FakeRobloxProcesses Processes { get; }
        public FakeClientLogWatcher Logs { get; }
        public RobloxConfig Config { get; }
        public FakeTimeProvider Time { get; }
        public Action? BeforeStart { get; set; }
        public LaunchService Service { get; }
        private readonly ConcurrentDictionary<Guid, AccountStateChange> _last = new();
        public ConcurrentQueue<AccountStateChange> Changes { get; } = new();

        public bool ServiceRunning(Guid id) => Service.IsRunning(id);
        public AccountStateChange? LastChange(Guid id) => _last.TryGetValue(id, out var change) ? change : null;
        public AccountStatus LastStatus(Guid id) => _last.TryGetValue(id, out var change) ? change.Status : AccountStatus.NotSignedIn;

        public async Task AdvanceFake(TimeSpan duration)
        {
            var elapsed = TimeSpan.Zero;
            while (elapsed < duration)
            {
                var step = TimeSpan.FromMilliseconds(500);
                if (elapsed + step > duration) step = duration - elapsed;
                Time.Advance(step);
                elapsed += step;
                await Task.Delay(5);
            }
        }

        public async Task AdvanceUntilAsync(Func<bool> condition, TimeSpan maximum)
        {
            var elapsed = TimeSpan.Zero;
            while (!condition() && elapsed < maximum)
            {
                Time.Advance(TimeSpan.FromMilliseconds(500));
                elapsed += TimeSpan.FromMilliseconds(500);
                await Task.Delay(10);
            }
            await WaitForAsync(condition);
        }

        public void Dispose() => Service.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
