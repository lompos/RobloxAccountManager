using System.Diagnostics;
using Ram.Core;
using Ram.Guard;

namespace Ram.Guard.Tests;

public sealed class GuardHostTests
{
    [Fact]
    public async Task RunHoldsNamesAndSecondGuardReturnsImmediately()
    {
        RobloxConfig config = GuardTestData.Config();
        string instance = GuardTestData.InstanceName();
        var fake = new FakeRobloxProcesses();
        using var appMutex = new Mutex(false, GuardTestData.AppName(instance));
        using var cts = new CancellationTokenSource();
        var options = Options(config, fake, instance);
        Task<int> guard = Task.Run(() => GuardHost.Run(options, cts.Token));
        try
        {
            await GuardTestData.WaitUntilAsync(() =>
                config.SingletonNames.All(name => SingletonNames.Probe(name) != SingletonNameState.Free));

            var stopwatch = Stopwatch.StartNew();
            int secondResult = GuardHost.Run(options, CancellationToken.None);
            stopwatch.Stop();
            Assert.Equal(0, secondResult);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1));
        }
        finally
        {
            cts.Cancel();
            await GuardTestData.WaitForTaskAsync(guard);
        }
    }

    [Fact]
    public async Task RunEndsAfterAppMutexIsGoneAndNoClientsRemain()
    {
        RobloxConfig config = GuardTestData.Config();
        string instance = GuardTestData.InstanceName();
        var fake = new FakeRobloxProcesses();
        var appMutex = new Mutex(false, GuardTestData.AppName(instance));
        using var cts = new CancellationTokenSource();
        GuardOptions options = Options(config, fake, instance, idleExit: TimeSpan.FromMilliseconds(100));
        Task<int> guard = Task.Run(() => GuardHost.Run(options, cts.Token));
        try
        {
            await GuardTestData.WaitUntilAsync(() =>
                config.SingletonNames.All(name => SingletonNames.Probe(name) != SingletonNameState.Free));
            appMutex.Dispose();
            await GuardTestData.WaitForTaskAsync(guard);
            Assert.Equal(0, await guard);
        }
        finally
        {
            appMutex.Dispose();
            cts.Cancel();
            await GuardTestData.WaitForTaskAsync(guard);
        }
    }

    [Fact]
    public async Task RunStaysWhileANonTrayClientIsRunning()
    {
        RobloxConfig config = GuardTestData.Config();
        string instance = GuardTestData.InstanceName();
        var fake = new FakeRobloxProcesses { Clients = [GuardTestData.Client()] };
        var appMutex = new Mutex(false, GuardTestData.AppName(instance));
        using var cts = new CancellationTokenSource();
        GuardOptions options = Options(config, fake, instance, idleExit: TimeSpan.FromMilliseconds(80));
        Task<int> guard = Task.Run(() => GuardHost.Run(options, cts.Token));
        try
        {
            await GuardTestData.WaitUntilAsync(() =>
                config.SingletonNames.All(name => SingletonNames.Probe(name) != SingletonNameState.Free));
            appMutex.Dispose();
            await Task.Delay(300);
            Assert.False(guard.IsCompleted);

            fake.Clients = Array.Empty<RobloxProcess>();
            await GuardTestData.WaitForTaskAsync(guard);
        }
        finally
        {
            appMutex.Dispose();
            cts.Cancel();
            await GuardTestData.WaitForTaskAsync(guard);
        }
    }

    [Fact]
    public async Task RunEndsWhenGuardStopEventIsSet()
    {
        RobloxConfig config = GuardTestData.Config();
        string instance = GuardTestData.InstanceName();
        var fake = new FakeRobloxProcesses();
        using var appMutex = new Mutex(false, GuardTestData.AppName(instance));
        using var cts = new CancellationTokenSource();
        GuardOptions options = Options(config, fake, instance);
        Task<int> guard = Task.Run(() => GuardHost.Run(options, cts.Token));
        try
        {
            await GuardTestData.WaitUntilAsync(() =>
                config.SingletonNames.All(name => SingletonNames.Probe(name) != SingletonNameState.Free));
            using (var stop = new EventWaitHandle(false, EventResetMode.AutoReset, GuardTestData.StopName(instance)))
                stop.Set();
            await GuardTestData.WaitForTaskAsync(guard);
        }
        finally
        {
            cts.Cancel();
            await GuardTestData.WaitForTaskAsync(guard);
        }
    }

    [Fact]
    public async Task RunSurvivesAnExceptionFromProcessInspection()
    {
        RobloxConfig config = GuardTestData.Config();
        string instance = GuardTestData.InstanceName();
        int calls = 0;
        var fake = new FakeRobloxProcesses
        {
            ListHandler = () =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    throw new InvalidOperationException("invented fake failure");
                return Array.Empty<RobloxProcess>();
            },
        };
        using var appMutex = new Mutex(false, GuardTestData.AppName(instance));
        using var cts = new CancellationTokenSource();
        GuardOptions options = Options(config, fake, instance);
        Task<int> guard = Task.Run(() => GuardHost.Run(options, cts.Token));
        try
        {
            await GuardTestData.WaitUntilAsync(() => Volatile.Read(ref calls) >= 2);
            Assert.False(guard.IsCompleted);
            Assert.All(config.SingletonNames, name =>
                Assert.NotEqual(SingletonNameState.Free, SingletonNames.Probe(name)));
        }
        finally
        {
            cts.Cancel();
            await GuardTestData.WaitForTaskAsync(guard);
        }
    }

    [Fact]
    public async Task SharedStorageIsLockedOnlyWhileANonTrayClientRuns()
    {
        string folder = Path.Combine(Path.GetTempPath(), "RamGuardTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string cookies = Path.Combine(folder, "cookies.dat");
        string storage = Path.Combine(folder, "storage.json");
        string missing = Path.Combine(folder, "missing.dat");
        File.WriteAllText(cookies, "invented-cookie-content");
        File.WriteAllText(storage, "invented-storage-content");

        RobloxConfig config = GuardTestData.Config();
        config.SharedStorageFiles = ["cookies.dat", "storage.json", "missing.dat"];
        string instance = GuardTestData.InstanceName();
        var fake = new FakeRobloxProcesses { Clients = [GuardTestData.Client()] };
        using var appMutex = new Mutex(false, GuardTestData.AppName(instance));
        using var cts = new CancellationTokenSource();
        GuardOptions options = new(config, fake)
        {
            InstanceName = instance,
            ProtectSharedStorage = true,
            RobloxFolder = folder,
            PollInterval = TimeSpan.FromMilliseconds(20),
            IdleExit = TimeSpan.FromMilliseconds(80),
        };
        Task<int> guard = Task.Run(() => GuardHost.Run(options, cts.Token));
        try
        {
            await GuardTestData.WaitUntilAsync(() => IsWriteLocked(cookies) && IsWriteLocked(storage));
            Assert.True(IsWriteLocked(cookies));
            Assert.True(IsWriteLocked(storage));
            Assert.False(File.Exists(missing));

            fake.Clients = Array.Empty<RobloxProcess>();
            await GuardTestData.WaitUntilAsync(() => !IsWriteLocked(cookies) && !IsWriteLocked(storage));
            Assert.Equal("invented-cookie-content", File.ReadAllText(cookies));
            Assert.Equal("invented-storage-content", File.ReadAllText(storage));
            Assert.False(File.Exists(missing));
        }
        finally
        {
            cts.Cancel();
            await GuardTestData.WaitForTaskAsync(guard);
        }
    }

    private static GuardOptions Options(
        RobloxConfig config,
        FakeRobloxProcesses fake,
        string instance,
        TimeSpan? idleExit = null) => new(config, fake)
    {
        InstanceName = instance,
        RobloxFolder = Path.GetTempPath(),
        PollInterval = TimeSpan.FromMilliseconds(20),
        IdleExit = idleExit ?? TimeSpan.FromSeconds(1),
    };

    private static bool IsWriteLocked(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
