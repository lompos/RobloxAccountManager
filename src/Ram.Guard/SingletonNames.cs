using System.Runtime.InteropServices;

namespace Ram.Guard;

/// <summary>The observed or acquired state of one Windows named object.</summary>
public enum SingletonNameState
{
    /// <summary>No object with this name exists.</summary>
    Free,
    /// <summary>This instance created the name as a mutex.</summary>
    Held,
    /// <summary>A compatible tool created the name as a mutex.</summary>
    HeldByCompatibleTool,
    /// <summary>Roblox owns the name as an event.</summary>
    HeldByRoblox,
    /// <summary>The name could not be inspected or acquired.</summary>
    Failed,
}

/// <summary>
/// Acquires and retains the named mutexes which allow parallel Roblox clients.
/// Handles are never opened in, or closed inside, another process.
/// </summary>
public sealed class SingletonNames : IDisposable
{
    private sealed class Entry
    {
        internal Entry(string name) => Name = name;

        internal string Name { get; }
        internal IntPtr Handle { get; set; }
        internal SingletonNameState State { get; set; } = SingletonNameState.Failed;
    }

    private readonly Entry[] _entries;
    private readonly Dictionary<string, Entry> _byName;
    private bool _disposed;

    public SingletonNames(IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);

        _entries = new Entry[names.Count];
        _byName = new Dictionary<string, Entry>(StringComparer.Ordinal);
        for (int i = 0; i < names.Count; i++)
        {
            string name = names[i];
            if (string.IsNullOrEmpty(name))
                throw new ArgumentException("A singleton name cannot be empty.", nameof(names));
            if (_byName.ContainsKey(name))
                throw new ArgumentException("Singleton names must be unique.", nameof(names));

            var entry = new Entry(name);
            _entries[i] = entry;
            _byName.Add(name, entry);
        }
    }

    /// <summary>A snapshot of the state of every configured name.</summary>
    public IReadOnlyDictionary<string, SingletonNameState> States =>
        _entries.ToDictionary(entry => entry.Name, entry => entry.State, StringComparer.Ordinal);

    /// <summary>True when at least one name is owned by Roblox as an event.</summary>
    public bool IsBlocked => _entries.Any(entry => entry.State == SingletonNameState.HeldByRoblox);

    /// <summary>True when every name is held as a mutex by us or a compatible tool.</summary>
    public bool IsActive => _entries.All(entry =>
        entry.State is SingletonNameState.Held or SingletonNameState.HeldByCompatibleTool);

    public SingletonNameState this[string name] => GetState(name);

    public SingletonNameState GetState(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!_byName.TryGetValue(name, out Entry? entry))
            throw new ArgumentException("The name is not part of this instance.", nameof(name));
        return entry.State;
    }

    /// <summary>
    /// Tries to acquire every name which is not yet held by us or a compatible tool.
    /// Failed and Roblox-owned names are retried on the next call.
    /// </summary>
    public void Refresh()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        foreach (Entry entry in _entries)
        {
            if (entry.State is SingletonNameState.Held or SingletonNameState.HeldByCompatibleTool)
                continue;

            IntPtr handle = NativeMethods.CreateMutex(IntPtr.Zero, false, entry.Name);
            int error = Marshal.GetLastWin32Error();
            if (handle == IntPtr.Zero)
            {
                entry.State = error == NativeMethods.ErrorInvalidHandle
                    ? SingletonNameState.HeldByRoblox
                    : SingletonNameState.Failed;
                continue;
            }

            if (error is 0 or NativeMethods.ErrorAlreadyExists)
            {
                // Keep this handle even for ERROR_ALREADY_EXISTS. It keeps the name
                // alive after the other compatible tool releases its own handle.
                entry.Handle = handle;
                entry.State = error == 0
                    ? SingletonNameState.Held
                    : SingletonNameState.HeldByCompatibleTool;
            }
            else
            {
                NativeMethods.CloseHandle(handle);
                entry.State = SingletonNameState.Failed;
            }
        }
    }

    /// <summary>
    /// Inspects a name without creating it. A mutex is reported as
    /// <see cref="SingletonNameState.HeldByCompatibleTool"/>; an event as
    /// <see cref="SingletonNameState.HeldByRoblox"/>.
    /// </summary>
    public static SingletonNameState Probe(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        IntPtr mutex = NativeMethods.OpenMutex(NativeMethods.Synchronize, false, name);
        if (mutex != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(mutex);
            return SingletonNameState.HeldByCompatibleTool;
        }
        int mutexError = Marshal.GetLastWin32Error();

        IntPtr eventHandle = NativeMethods.OpenEvent(NativeMethods.Synchronize, false, name);
        if (eventHandle != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(eventHandle);
            return SingletonNameState.HeldByRoblox;
        }
        int eventError = Marshal.GetLastWin32Error();

        return mutexError == NativeMethods.ErrorFileNotFound &&
               eventError == NativeMethods.ErrorFileNotFound
            ? SingletonNameState.Free
            : SingletonNameState.Failed;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        foreach (Entry entry in _entries)
        {
            if (entry.Handle == IntPtr.Zero)
                continue;
            NativeMethods.CloseHandle(entry.Handle);
            entry.Handle = IntPtr.Zero;
        }
        _disposed = true;
        GC.SuppressFinalize(this);
    }
}
