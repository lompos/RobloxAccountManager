using System.Runtime.InteropServices;
using Ram.Core;

namespace Ram.Guard;

/// <summary>
/// Keeps an eye on the RAM of every Roblox client. Above the limit, Windows is asked to take back the memory the client
/// does not need right now. The client keeps running and gets back what it uses again.
/// </summary>
public sealed class MemoryLimiter : IAsyncDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    /// <summary>While loading, a client needs nearly everything it has.</summary>
    private static readonly TimeSpan AfterStart = TimeSpan.FromSeconds(30);
    /// <summary>A limit below what the game really needs must not end in constant stuttering.</summary>
    private static readonly TimeSpan BetweenTrims = TimeSpan.FromSeconds(30);

    private readonly Func<AppSettings> _settings;
    private readonly Func<IReadOnlyList<RobloxProcess>> _clients;
    private readonly Func<RobloxProcess, long?> _read;
    private readonly Func<RobloxProcess, bool> _trim;
    private readonly Dictionary<(int Pid, DateTimeOffset StartedAt), DateTimeOffset> _lastTrims = [];
    private readonly CancellationTokenSource _lifetime = new();
    private Task _loop = Task.CompletedTask;

    public MemoryLimiter(Func<AppSettings> settings, IRobloxProcesses processes)
        : this(settings, processes.List, ClientMemory.Read, ClientMemory.Trim) => _loop = Task.Run(RunAsync);

    /// <summary>Without its own loop, for tests.</summary>
    internal MemoryLimiter(Func<AppSettings> settings, Func<IReadOnlyList<RobloxProcess>> clients, Func<RobloxProcess, long?> read, Func<RobloxProcess, bool> trim) =>
        (_settings, _clients, _read, _trim) = (settings, clients, read, trim);

    private async Task RunAsync()
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(_lifetime.Token).ConfigureAwait(false))
            {
                try { Check(DateTimeOffset.UtcNow); }
                catch (Exception e) when (e is not OperationCanceledException) { } // The next pass tries again.
            }
        }
        catch (OperationCanceledException) { }
    }

    internal void Check(DateTimeOffset now)
    {
        var settings = _settings();
        if (!settings.LimitMemory) return;
        var limit = settings.MemoryLimitMb * 1024L * 1024L;
        var clients = _clients();
        foreach (var gone in _lastTrims.Keys.Except(clients.Select(Key)).ToArray()) _lastTrims.Remove(gone);

        foreach (var client in clients)
        {
            if (now - client.StartedAt < AfterStart) continue;
            if (_lastTrims.TryGetValue(Key(client), out var last) && now - last < BetweenTrims) continue;
            try
            {
                if (_read(client) is not { } usage || usage <= limit) continue;
                _lastTrims[Key(client)] = now;
                _trim(client);
            }
            catch (Exception)
            {
                // An error of one client stays with that client.
            }
        }
    }

    private static (int, DateTimeOffset) Key(RobloxProcess client) => (client.Pid, client.StartedAt);

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        _lifetime.Dispose();
    }
}

/// <summary>Reads and frees the RAM of a client through Windows. The content of its memory is never opened.</summary>
internal static class ClientMemory
{
    private const uint QueryLimitedInformation = 0x1000;
    private const uint SetQuota = 0x0100;

    /// <summary>The same number as "Memory" in Task Manager, in bytes. Null when the process is gone or not accessible.</summary>
    internal static long? Read(RobloxProcess client) => WithHandle(client.Pid, QueryLimitedInformation, handle =>
    {
        var counters = new Counters { Size = (uint)Marshal.SizeOf<Counters>() };
        if (K32GetProcessMemoryInfo(handle, ref counters, counters.Size)) return (long)counters.PrivateWorkingSet;
        // Older versions of Windows only know the shorter structure.
        counters.Size = (uint)Marshal.OffsetOf<Counters>(nameof(Counters.PrivateWorkingSet));
        return K32GetProcessMemoryInfo(handle, ref counters, counters.Size) ? (long?)(long)counters.WorkingSet : null;
    });

    internal static bool Trim(RobloxProcess client) => WithHandle(client.Pid, QueryLimitedInformation | SetQuota, handle => (bool?)K32EmptyWorkingSet(handle)) == true;

    private static T? WithHandle<T>(int pid, uint access, Func<IntPtr, T?> action) where T : struct
    {
        var handle = OpenProcess(access, false, pid);
        if (handle == IntPtr.Zero) return null;
        try { return action(handle); }
        finally { NativeMethods.CloseHandle(handle); }
    }

    /// <summary>PROCESS_MEMORY_COUNTERS_EX2</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Counters
    {
        internal uint Size;
        internal uint PageFaultCount;
        internal nuint PeakWorkingSet;
        internal nuint WorkingSet;
        internal nuint QuotaPeakPagedPool;
        internal nuint QuotaPagedPool;
        internal nuint QuotaPeakNonPagedPool;
        internal nuint QuotaNonPagedPool;
        internal nuint PagefileUsage;
        internal nuint PeakPagefileUsage;
        internal nuint PrivateUsage;
        internal nuint PrivateWorkingSet;
        internal ulong SharedCommit;
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(IntPtr process, ref Counters counters, uint size);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32EmptyWorkingSet(IntPtr process);
}