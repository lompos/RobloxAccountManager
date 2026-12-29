using System.Collections.Concurrent;
using Ram.Core;
using Ram.Guard;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Ram.Guard.Tests;

internal static class GuardTestData
{
    internal static string Name() => "RamGuardTests_" + Guid.NewGuid().ToString("N");

    internal static string InstanceName() => "RamGuardTests_" + Guid.NewGuid().ToString("N");

    internal static RobloxConfig Config()
    {
        return new RobloxConfig
        {
            PlayerProcessName = "RamGuardNoSuchProcess_" + Guid.NewGuid().ToString("N"),
            SingletonNames = [Name(), Name()],
            SharedStorageFiles = ["cookies.dat", "storage.json"],
        };
    }

    internal static string AppName(string instanceName) => $"Local\\{instanceName}.App";
    internal static string GuardName(string instanceName) => $"Local\\{instanceName}.Guard";
    internal static string StopName(string instanceName) => $"Local\\{instanceName}.GuardStop";

    internal static RobloxProcess Client(
        bool isTrayClient = false,
        bool hasVisibleWindow = false,
        int? pid = null) => new(
            pid ?? Random.Shared.Next(100000, 2000000000),
            DateTimeOffset.UtcNow,
            hasVisibleWindow,
            isTrayClient,
            123456,
            789);

    internal static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(3);
        var start = DateTimeOffset.UtcNow;
        while (DateTimeOffset.UtcNow - start < limit)
        {
            if (condition())
                return;
            await Task.Delay(20);
        }
        Assert.True(condition(), "The expected condition was not reached before the timeout.");
    }

    internal static async Task WaitForTaskAsync(Task task, TimeSpan? timeout = null)
    {
        Task completed = await Task.WhenAny(task, Task.Delay(timeout ?? TimeSpan.FromSeconds(3)));
        Assert.Same(task, completed);
        await task;
    }
}

internal sealed class FakeRobloxProcesses : IRobloxProcesses
{
    private readonly object _gate = new();
    private IReadOnlyList<RobloxProcess> _clients = Array.Empty<RobloxProcess>();

    internal IReadOnlyList<RobloxProcess> Clients
    {
        get
        {
            lock (_gate)
                return _clients.ToArray();
        }
        set
        {
            lock (_gate)
                _clients = value.ToArray();
        }
    }

    internal Func<IReadOnlyList<RobloxProcess>>? ListHandler { get; set; }
    internal Func<RobloxProcess, CancellationToken, Task>? CloseHandler { get; set; }
    internal ConcurrentQueue<int> ClosedPids { get; } = new();
    internal int CloseCount => ClosedPids.Count;

    public IReadOnlyList<RobloxProcess> List() =>
        ListHandler?.Invoke() ?? Clients;

    public void Start(string launchUri) => throw new NotSupportedException();

    public Task CloseAsync(RobloxProcess process, CancellationToken ct = default)
    {
        ClosedPids.Enqueue(process.Pid);
        if (CloseHandler is not null)
            return CloseHandler(process, ct);

        lock (_gate)
            _clients = _clients.Where(client => client.Pid != process.Pid).ToArray();
        return Task.CompletedTask;
    }
}
