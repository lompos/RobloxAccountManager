using System.Diagnostics;
using System.Runtime.InteropServices;
using Ram.Core;

namespace Ram.Guard;

/// <summary>Coordinates the main application and its separate guard process.</summary>
public sealed class InstanceGuard : IInstanceGuard, IDisposable
{
    private static readonly TimeSpan GuardStartTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TrayCloseTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StatePollInterval = TimeSpan.FromMilliseconds(50);

    private readonly RobloxConfig _config;
    private readonly IRobloxProcesses _processes;
    private readonly Func<bool> _startGuardProcess;
    private readonly string _instanceName;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IntPtr _appMutex;
    private bool _disposed;

    public InstanceGuard(
        RobloxConfig config,
        IRobloxProcesses processes,
        Func<bool> startGuardProcess,
        string instanceName = "RobloxAccountManager")
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _processes = processes ?? throw new ArgumentNullException(nameof(processes));
        _startGuardProcess = startGuardProcess ?? throw new ArgumentNullException(nameof(startGuardProcess));
        if (string.IsNullOrEmpty(instanceName))
            throw new ArgumentException("An instance name is required.", nameof(instanceName));
        _instanceName = instanceName;

        _appMutex = NativeMethods.CreateMutex(
            IntPtr.Zero, false, $"Local\\{_instanceName}.App");
        int error = Marshal.GetLastWin32Error();
        if (_appMutex == IntPtr.Zero || (error != 0 && error != NativeMethods.ErrorAlreadyExists))
        {
            if (_appMutex != IntPtr.Zero)
                NativeMethods.CloseHandle(_appMutex);
            _appMutex = IntPtr.Zero;
            throw new InvalidOperationException("The application instance mutex could not be created.");
        }
    }

    public GuardState GetState()
    {
        ThrowIfDisposed();

        SingletonNameState guard = SingletonNames.Probe($"Local\\{_instanceName}.Guard");
        if (guard != SingletonNameState.HeldByCompatibleTool &&
            guard != SingletonNameState.Held)
            return GuardState.NotRunning;

        SingletonNameState[] states = _config.SingletonNames
            .Select(SingletonNames.Probe)
            .ToArray();
        if (states.Any(state => state == SingletonNameState.HeldByRoblox))
        {
            IReadOnlyList<RobloxProcess> clients;
            try
            {
                clients = _processes.List() ?? Array.Empty<RobloxProcess>();
            }
            catch (Exception)
            {
                // If process inspection is unavailable, do not risk closing a
                // visible client as though it were a tray client.
                return GuardState.BlockedByOpenClient;
            }

            return clients.Any(client => client.HasVisibleWindow || !client.IsTrayClient)
                ? GuardState.BlockedByOpenClient
                : GuardState.BlockedByTrayClient;
        }

        return states.All(state => state is SingletonNameState.Held
            or SingletonNameState.HeldByCompatibleTool)
            ? GuardState.Active
            : GuardState.NotRunning;
    }

    public async Task<GuardState> EnsureActiveAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await EnsureActiveCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<GuardState> CloseBlockingClientsAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            IReadOnlyList<RobloxProcess> clients = _processes.List() ??
                Array.Empty<RobloxProcess>();
            await Task.WhenAll(clients.Select(client => _processes.CloseAsync(client, ct)))
                .ConfigureAwait(false);
            return await EnsureActiveCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<GuardState> EnsureActiveCoreAsync(CancellationToken ct)
    {
        GuardState state = GetState();
        if (state == GuardState.Active)
            return state;

        if (state == GuardState.NotRunning)
        {
            // Calls are serialised, and a second guard process ends by itself.
            if (!_startGuardProcess())
                return GetState();

            state = await WaitForStateAsync(
                GuardStartTimeout, current => current != GuardState.NotRunning, ct)
                .ConfigureAwait(false);
            if (state != GuardState.BlockedByTrayClient)
                return state;
        }

        if (state == GuardState.BlockedByTrayClient)
        {
            // This filter is deliberately narrow: a visible window is never
            // closed by EnsureActiveAsync, even when another tray client exists.
            RobloxProcess[] trayClients = (_processes.List() ?? Array.Empty<RobloxProcess>())
                .Where(client => client.IsTrayClient && !client.HasVisibleWindow)
                .ToArray();
            await Task.WhenAll(trayClients.Select(client => _processes.CloseAsync(client, ct)))
                .ConfigureAwait(false);

            return await WaitForStateAsync(
                TrayCloseTimeout, current => current != GuardState.BlockedByTrayClient, ct)
                .ConfigureAwait(false);
        }

        return state;
    }

    private async Task<GuardState> WaitForStateAsync(
        TimeSpan timeout,
        Func<GuardState, bool> completed,
        CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            GuardState state = GetState();
            if (completed(state) || stopwatch.Elapsed >= timeout)
                return state;
            await Task.Delay(StatePollInterval, ct).ConfigureAwait(false);
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_appMutex != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(_appMutex);
            _appMutex = IntPtr.Zero;
        }
        _gate.Dispose();
        GC.SuppressFinalize(this);
    }
}
