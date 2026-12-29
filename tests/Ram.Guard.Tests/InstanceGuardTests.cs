using Ram.Core;
using Ram.Guard;

namespace Ram.Guard.Tests;

public sealed class InstanceGuardTests
{
    [Fact]
    public void MissingGuardMutexIsNotRunning()
    {
        RobloxConfig config = GuardTestData.Config();
        var fake = new FakeRobloxProcesses();
        using var instance = new InstanceGuard(config, fake, () => true, GuardTestData.InstanceName());
        Assert.Equal(GuardState.NotRunning, instance.GetState());
    }

    [Fact]
    public void MutexesForEveryNameAreActive()
    {
        RobloxConfig config = GuardTestData.Config();
        string instanceName = GuardTestData.InstanceName();
        using var guardMutex = new Mutex(false, GuardTestData.GuardName(instanceName));
        Mutex[] nameMutexes = config.SingletonNames.Select(name => new Mutex(false, name)).ToArray();
        try
        {
            var fake = new FakeRobloxProcesses();
            using var instance = new InstanceGuard(config, fake, () => true, instanceName);
            Assert.Equal(GuardState.Active, instance.GetState());
        }
        finally
        {
            foreach (Mutex mutex in nameMutexes)
                mutex.Dispose();
        }
    }

    [Fact]
    public void EventWithVisibleClientIsBlockedByOpenClient()
    {
        RobloxConfig config = GuardTestData.Config();
        string instanceName = GuardTestData.InstanceName();
        using var guardMutex = new Mutex(false, GuardTestData.GuardName(instanceName));
        using var eventHandle = new EventWaitHandle(false, EventResetMode.ManualReset, config.SingletonNames[0]);
        var fake = new FakeRobloxProcesses
        {
            Clients = [GuardTestData.Client(isTrayClient: true, hasVisibleWindow: true)],
        };
        using var instance = new InstanceGuard(config, fake, () => true, instanceName);
        Assert.Equal(GuardState.BlockedByOpenClient, instance.GetState());
    }

    [Fact]
    public void EventWithOnlyInvisibleTrayClientIsBlockedByTrayClient()
    {
        RobloxConfig config = GuardTestData.Config();
        string instanceName = GuardTestData.InstanceName();
        using var guardMutex = new Mutex(false, GuardTestData.GuardName(instanceName));
        using var eventHandle = new EventWaitHandle(false, EventResetMode.ManualReset, config.SingletonNames[0]);
        var fake = new FakeRobloxProcesses
        {
            Clients = [GuardTestData.Client(isTrayClient: true, hasVisibleWindow: false)],
        };
        using var instance = new InstanceGuard(config, fake, () => true, instanceName);
        Assert.Equal(GuardState.BlockedByTrayClient, instance.GetState());
    }

    [Fact]
    public async Task EnsureActiveDoesNotCloseVisibleClient()
    {
        RobloxConfig config = GuardTestData.Config();
        string instanceName = GuardTestData.InstanceName();
        using var guardMutex = new Mutex(false, GuardTestData.GuardName(instanceName));
        using var eventHandle = new EventWaitHandle(false, EventResetMode.ManualReset, config.SingletonNames[0]);
        RobloxProcess visible = GuardTestData.Client(isTrayClient: true, hasVisibleWindow: true);
        var fake = new FakeRobloxProcesses { Clients = [visible] };
        using var instance = new InstanceGuard(config, fake, () => true, instanceName);

        GuardState state = await instance.EnsureActiveAsync();

        Assert.Equal(GuardState.BlockedByOpenClient, state);
        Assert.Equal(0, fake.CloseCount);
    }

    [Fact]
    public async Task EnsureActiveClosesOnlyInvisibleTrayClient()
    {
        RobloxConfig config = GuardTestData.Config();
        string instanceName = GuardTestData.InstanceName();
        using var guardMutex = new Mutex(false, GuardTestData.GuardName(instanceName));
        var eventHandle = new EventWaitHandle(false, EventResetMode.ManualReset, config.SingletonNames[0]);
        RobloxProcess tray = GuardTestData.Client(isTrayClient: true, hasVisibleWindow: false);
        var fake = new FakeRobloxProcesses { Clients = [tray] };
        Mutex[]? replacements = null;
        fake.CloseHandler = (_, _) =>
        {
            eventHandle.Dispose();
            replacements = config.SingletonNames.Select(name => new Mutex(false, name)).ToArray();
            fake.Clients = Array.Empty<RobloxProcess>();
            return Task.CompletedTask;
        };
        using var instance = new InstanceGuard(config, fake, () => true, instanceName);
        try
        {
            GuardState state = await instance.EnsureActiveAsync();
            Assert.Equal(GuardState.Active, state);
            Assert.Equal(tray.Pid, Assert.Single(fake.ClosedPids));
        }
        finally
        {
            eventHandle.Dispose();
            if (replacements is not null)
                foreach (Mutex mutex in replacements)
                    mutex.Dispose();
        }
    }

    [Fact]
    public async Task TenParallelEnsureCallsStartOnlyOneGuard()
    {
        RobloxConfig config = GuardTestData.Config();
        string instanceName = GuardTestData.InstanceName();
        var fake = new FakeRobloxProcesses();
        using var cts = new CancellationTokenSource();
        var guardTasks = new List<Task<int>>();
        int starts = 0;

        bool StartGuard()
        {
            Interlocked.Increment(ref starts);
            var options = new GuardOptions(config, fake)
            {
                InstanceName = instanceName,
                RobloxFolder = Path.GetTempPath(),
                PollInterval = TimeSpan.FromMilliseconds(20),
                IdleExit = TimeSpan.FromMilliseconds(100),
            };
            guardTasks.Add(Task.Run(() => GuardHost.Run(options, cts.Token)));
            return true;
        }

        using var instance = new InstanceGuard(config, fake, StartGuard, instanceName);
        try
        {
            GuardState[] states = await Task.WhenAll(
                Enumerable.Range(0, 10).Select(_ => instance.EnsureActiveAsync()));
            Assert.All(states, state => Assert.Equal(GuardState.Active, state));
            Assert.Equal(1, Volatile.Read(ref starts));
            _ = Assert.Single(guardTasks);
        }
        finally
        {
            cts.Cancel();
            foreach (Task<int> guardTask in guardTasks)
                await GuardTestData.WaitForTaskAsync(guardTask);
        }
    }
}
