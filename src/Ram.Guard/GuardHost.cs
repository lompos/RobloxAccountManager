using System.Runtime.InteropServices;
using Ram.Core;

namespace Ram.Guard;

/// <summary>The window-less guard process loop.</summary>
public static class GuardHost
{
    public static int Run(GuardOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Config);
        ArgumentNullException.ThrowIfNull(options.Processes);
        if (string.IsNullOrEmpty(options.InstanceName))
            throw new ArgumentException("An instance name is required.", nameof(options));
        if (options.PollInterval < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "PollInterval cannot be negative.");
        if (options.IdleExit < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "IdleExit cannot be negative.");

        string guardMutexName = $"Local\\{options.InstanceName}.Guard";
        IntPtr guardMutex = NativeMethods.CreateMutex(IntPtr.Zero, false, guardMutexName);
        int guardMutexError = Marshal.GetLastWin32Error();
        if (guardMutex == IntPtr.Zero || guardMutexError != 0)
        {
            if (guardMutex != IntPtr.Zero)
                NativeMethods.CloseHandle(guardMutex);
            // Another guard already owns the name. In particular, a second
            // invocation must return immediately and must not start another loop.
            return 0;
        }

        IntPtr stopEvent = IntPtr.Zero;
        try
        {
            stopEvent = NativeMethods.CreateEvent(
                IntPtr.Zero, false, false, $"Local\\{options.InstanceName}.GuardStop");

            using var names = new SingletonNames(options.Config.SingletonNames);
            using var storage = new SharedStorageLease(options);
            DateTimeOffset? idleSince = null;
            int pollMilliseconds = PollMilliseconds(options.PollInterval);

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (IsSet(stopEvent))
                        return 0;

                    names.Refresh();
                    IReadOnlyList<RobloxProcess> clients =
                        options.Processes.List() ?? Array.Empty<RobloxProcess>();
                    // A tray client that took over a launch has a window and is a normal game.
                    bool hasNonTrayClient = clients.Any(client => !client.IsTrayClient || client.HasVisibleWindow);
                    storage.Refresh(hasNonTrayClient && options.ProtectSharedStorage);

                    // Probe also treats an inspection error as "present". If the
                    // app mutex cannot be inspected, the guard errs on staying alive.
                    bool appPresent = SingletonNames.Probe(
                        $"Local\\{options.InstanceName}.App") != SingletonNameState.Free;
                    if (!appPresent && !hasNonTrayClient)
                    {
                        idleSince ??= DateTimeOffset.UtcNow;
                        if (DateTimeOffset.UtcNow - idleSince.Value >= options.IdleExit)
                            return 0;
                    }
                    else
                    {
                        idleSince = null;
                    }
                }
                catch (Exception)
                {
                    // A transient process or storage failure must not kill the guard.
                    // Do not let a failed pass advance the continuous idle timer.
                    idleSince = null;
                }

                try
                {
                    if (ct.WaitHandle.WaitOne(pollMilliseconds))
                        break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
            return 0;
        }
        finally
        {
            if (stopEvent != IntPtr.Zero)
                NativeMethods.CloseHandle(stopEvent);
            NativeMethods.CloseHandle(guardMutex);
        }
    }

    private static bool IsSet(IntPtr eventHandle) =>
        eventHandle != IntPtr.Zero &&
        NativeMethods.WaitForSingleObject(eventHandle, 0) == NativeMethods.WaitObject0;

    private static int PollMilliseconds(TimeSpan interval)
    {
        if (interval <= TimeSpan.Zero)
            return 1;
        if (interval.TotalMilliseconds >= int.MaxValue)
            return int.MaxValue;
        return Math.Max(1, (int)interval.TotalMilliseconds);
    }

    private sealed class SharedStorageLease : IDisposable
    {
        private readonly string _folder;
        private readonly IReadOnlyList<string> _files;
        private readonly Dictionary<string, FileStream> _openFiles =
            new(StringComparer.OrdinalIgnoreCase);

        internal SharedStorageLease(GuardOptions options)
        {
            _folder = options.RobloxFolder ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox");
            _files = options.Config.SharedStorageFiles ?? Array.Empty<string>();
        }

        internal void Refresh(bool required)
        {
            if (!required)
            {
                ReleaseAll();
                return;
            }

            foreach (string relativePath in _files)
            {
                if (string.IsNullOrEmpty(relativePath) || _openFiles.ContainsKey(relativePath))
                    continue;
                try
                {
                    string path = Path.Combine(_folder, relativePath);
                    // FileMode.Open is intentional: protection must never create,
                    // truncate, change, or delete a client's data file.
                    _openFiles.Add(relativePath, new FileStream(
                        path, FileMode.Open, FileAccess.Read, FileShare.None));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                    or ArgumentException or NotSupportedException)
                {
                    // Missing and busy files are retried on the next poll.
                }
            }
        }

        public void Dispose() => ReleaseAll();

        private void ReleaseAll()
        {
            foreach (FileStream stream in _openFiles.Values)
                stream.Dispose();
            _openFiles.Clear();
        }
    }
}
