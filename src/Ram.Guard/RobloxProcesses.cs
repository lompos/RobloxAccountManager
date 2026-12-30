using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Ram.Core;

namespace Ram.Guard;

/// <summary>Only the non-sensitive fields extracted from a client command line.</summary>
internal sealed record RobloxCommandLineInfo(
    bool IsTrayClient,
    long? LaunchTimeMs,
    long? BrowserTrackerId);

/// <summary>A parsed registered Roblox command, without its launch URI.</summary>
internal sealed record RegistryCommand(string ExecutablePath, string[] Arguments)
{
    internal string ExePath => ExecutablePath;
}

/// <summary>Windows process enumeration, launch registration, and safe client closing.</summary>
public sealed class RobloxProcesses : IRobloxProcesses
{
    private static readonly Regex LaunchTimeRegex = new(
        @"launchtime[:=\s]+(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex BrowserTrackerRegex = new(
        @"browsertrackerid[:=\s]+(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex EncodedBrowserTrackerRegex = new(
        @"browserTrackerId%3D(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private readonly RobloxConfig _config;
    private readonly object _cacheGate = new();
    private readonly Dictionary<ProcessKey, RobloxCommandLineInfo> _commandLineCache = new();

    private readonly Func<int, string?> _readCommandLine;

    public RobloxProcesses(RobloxConfig config) : this(config, QueryCommandLine)
    {
    }

    internal RobloxProcesses(RobloxConfig config, Func<int, string?> readCommandLine)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _readCommandLine = readCommandLine;
    }

    public IReadOnlyList<RobloxProcess> List()
    {
        // Window enumeration is intentionally one pass for the whole snapshot.
        HashSet<int> visibleWindows = GetVisibleWindowProcessIds();
        Process[] processes = Process.GetProcessesByName(_config.PlayerProcessName);
        var result = new List<RobloxProcess>();
        try
        {
            foreach (Process process in processes)
            {
                try
                {
                    if (process.HasExited)
                        continue;

                    DateTimeOffset startedAt = new(process.StartTime);
                    var key = new ProcessKey(process.Id, startedAt);
                    RobloxCommandLineInfo? info;
                    lock (_cacheGate)
                    {
                        if (!_commandLineCache.TryGetValue(key, out info))
                        {
                            // ReadCommandLine parses and discards the text before
                            // returning. Empty/unreadable values are not cached.
                            info = ReadCommandLine(process.Id);
                            if (info is not null)
                            {
                                if (_commandLineCache.Count > 500)
                                    _commandLineCache.Clear();
                                _commandLineCache.Add(key, info);
                            }
                        }
                    }

                    if (process.HasExited)
                        continue;
                    result.Add(new RobloxProcess(
                        process.Id,
                        startedAt,
                        visibleWindows.Contains(process.Id),
                        // An unreadable client still exists. Treating it as a normal
                        // client keeps the guard alive and never closes it silently.
                        info?.IsTrayClient ?? false,
                        info?.LaunchTimeMs,
                        info?.BrowserTrackerId));
                }
                catch (Exception)
                {
                    // The process may have exited or become inaccessible while
                    // being inspected. Its command line is never allowed to escape.
                    continue;
                }
            }
        }
        finally
        {
            foreach (Process process in processes)
                process.Dispose();
        }
        return result;
    }

    public void Start(string launchUri)
    {
        string protocolPrefix = _config.PlayerProtocol + ":";
        if (launchUri is null || !launchUri.StartsWith(protocolPrefix, StringComparison.OrdinalIgnoreCase))
        {
            // Do not include launchUri: it can contain a login ticket.
            throw new ArgumentException("The launch URI does not use the configured Roblox protocol.", nameof(launchUri));
        }

        RegistryCommand command;
        try
        {
            using RegistryKey? key = Registry.ClassesRoot.OpenSubKey(
                $@"{_config.PlayerProtocol}\shell\open\command", false);
            string? registeredCommand = key?.GetValue(null) as string;
            if (string.IsNullOrWhiteSpace(registeredCommand))
                throw RobloxNotInstalled();
            command = SplitRegistryCommand(registeredCommand);
        }
        catch (RamException)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or ArgumentException or System.Security.SecurityException)
        {
            throw RobloxNotInstalled();
        }

        if (!File.Exists(command.ExecutablePath))
            throw RobloxNotInstalled();

        Process? started = null;
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = command.ExecutablePath,
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(command.ExecutablePath) ?? "",
            };
            bool replacedPlaceholder = false;
            foreach (string argument in command.Arguments)
            {
                if (argument.Contains("%1", StringComparison.Ordinal))
                {
                    replacedPlaceholder = true;
                    startInfo.ArgumentList.Add(argument.Replace(
                        "%1", launchUri, StringComparison.Ordinal));
                }
                else
                {
                    startInfo.ArgumentList.Add(argument);
                }
            }
            if (!replacedPlaceholder)
                startInfo.ArgumentList.Add(launchUri);

            started = Process.Start(startInfo);
            if (started is null)
                throw ClientDidNotStart();
        }
        catch (RamException)
        {
            throw;
        }
        catch (Exception)
        {
            // In particular, do not attach the process exception: it can contain
            // the complete ArgumentList and therefore the login ticket.
            throw ClientDidNotStart();
        }
        finally
        {
            started?.Dispose();
        }
    }

    public async Task CloseAsync(RobloxProcess process, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(process);

        Process? client;
        try
        {
            client = Process.GetProcessById(process.Pid);
        }
        catch (ArgumentException)
        {
            return; // Already ended.
        }
        catch (InvalidOperationException)
        {
            return;
        }

        using (client)
        {
            if (!TryGetStartTime(client, out DateTimeOffset actualStart) ||
                !StartTimesMatch(actualStart, process.StartedAt))
                return;

            try
            {
                // Without a window there is nothing to ask, so do not wait for an answer.
                if (client.CloseMainWindow())
                    await WaitForExitOrTimeout(client, TimeSpan.FromSeconds(3), ct)
                        .ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                if (HasExited(client))
                    return;
            }
            catch (Win32Exception)
            {
                if (HasExited(client))
                    return;
            }

            if (HasExited(client))
                return;

            // Check the identity again immediately before the irreversible step.
            if (!TryGetStartTime(client, out actualStart) ||
                !StartTimesMatch(actualStart, process.StartedAt))
                return;

            try
            {
                client.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                if (HasExited(client))
                    return;
                throw;
            }
            catch (Win32Exception)
            {
                if (HasExited(client))
                    return;
                throw;
            }

            await WaitForExitOrTimeout(client, TimeSpan.FromSeconds(5), ct)
                .ConfigureAwait(false);
            if (!HasExited(client))
                throw new InvalidOperationException("The client process did not exit.");
        }
    }

    internal static RobloxCommandLineInfo ParseCommandLine(string? commandLine) =>
        ParseCommandLine(commandLine, "--launch-to-tray");

    internal static RobloxCommandLineInfo ParseCommandLine(
        string? commandLine, string trayArgument)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return new RobloxCommandLineInfo(false, null, null);

        return new RobloxCommandLineInfo(
            IsTrayClient(commandLine, trayArgument),
            ParseNumber(LaunchTimeRegex, commandLine),
            ParseNumber(BrowserTrackerRegex, commandLine) ??
                ParseNumber(EncodedBrowserTrackerRegex, commandLine));
    }

    internal static bool IsTrayClient(string? commandLine, string trayArgument)
    {
        if (string.IsNullOrEmpty(commandLine) || string.IsNullOrEmpty(trayArgument))
            return false;
        return commandLine.Contains(trayArgument, StringComparison.OrdinalIgnoreCase);
    }

    internal static RegistryCommand SplitRegistryCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            throw new ArgumentException("The registered command is empty.", nameof(command));

        string text = command.Trim();
        string executablePath;
        string argumentText;
        if (text[0] == '"')
        {
            int closingQuote = text.IndexOf('"', 1);
            if (closingQuote < 0)
                throw new ArgumentException("The registered executable path is not quoted correctly.", nameof(command));
            executablePath = text.Substring(1, closingQuote - 1);
            argumentText = text.Substring(closingQuote + 1);
        }
        else
        {
            int executableEnd = FindUnquotedExecutableEnd(text);
            executablePath = text.Substring(0, executableEnd);
            argumentText = text.Substring(executableEnd);
        }

        if (string.IsNullOrWhiteSpace(executablePath))
            throw new ArgumentException("The registered executable path is empty.", nameof(command));
        return new RegistryCommand(executablePath, SplitArguments(argumentText).ToArray());
    }

    private static long? ParseNumber(Regex regex, string commandLine)
    {
        Match match = regex.Match(commandLine);
        if (!match.Success)
            return null;
        return long.TryParse(
            match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long value)
            ? value
            : null;
    }

    private RobloxCommandLineInfo? ReadCommandLine(int processId)
    {
        // The text is used only by the pure parser and is then discarded.
        string? commandLine = _readCommandLine(processId);
        return string.IsNullOrWhiteSpace(commandLine)
            ? null
            : ParseCommandLine(commandLine, _config.TrayArgument);
    }

    private static string? QueryCommandLine(int processId)
    {
        try
        {
            string query = $"SELECT CommandLine FROM Win32_Process WHERE ProcessId={processId}";
            using var searcher = new ManagementObjectSearcher(query);
            using var results = searcher.Get();
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    return item["CommandLine"] as string;
                }
            }
        }
        catch (Exception)
        {
            // WMI errors can contain the queried object data. Do not propagate them.
        }
        return null;
    }

    private static HashSet<int> GetVisibleWindowProcessIds()
    {
        var result = new HashSet<int>();
        NativeMethods.EnumWindows((window, _) =>
        {
            if (!NativeMethods.IsWindowVisible(window))
                return true;
            NativeMethods.GetWindowThreadProcessId(window, out uint processId);
            if (processId <= int.MaxValue && NativeMethods.GetWindowRect(window, out NativeMethods.RECT rectangle) &&
                rectangle.Width > 0 && rectangle.Height > 0)
                result.Add((int)processId);
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static bool TryGetStartTime(Process process, out DateTimeOffset startedAt)
    {
        try
        {
            startedAt = new DateTimeOffset(process.StartTime);
            return true;
        }
        catch (InvalidOperationException)
        {
            startedAt = default;
            return false;
        }
        catch (Win32Exception)
        {
            startedAt = default;
            return false;
        }
    }

    private static bool StartTimesMatch(DateTimeOffset left, DateTimeOffset right) =>
        (left - right).Duration() <= TimeSpan.FromSeconds(1);

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static async Task<bool> WaitForExitOrTimeout(
        Process process, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private static RamException RobloxNotInstalled() => new(
        ErrorCode.RobloxNotInstalled,
        L.T("Roblox is not installed or its registered path is invalid."),
        L.T("Install Roblox from roblox.com and try again."));

    private static RamException ClientDidNotStart() => new(
        ErrorCode.ClientDidNotStart,
        L.T("Roblox could not be started."),
        L.T("Check whether Roblox starts from the website and try again."));

    private static int FindUnquotedExecutableEnd(string text)
    {
        for (int i = 0; i <= text.Length - 4; i++)
        {
            if (string.Compare(text, i, ".exe", 0, 4, StringComparison.OrdinalIgnoreCase) == 0 &&
                (i + 4 == text.Length || char.IsWhiteSpace(text[i + 4])))
                return i + 4;
        }

        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
                return i;
        }
        return text.Length;
    }

    private static List<string> SplitArguments(string text)
    {
        var result = new List<string>();
        int index = 0;
        while (index < text.Length)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index]))
                index++;
            if (index >= text.Length)
                break;

            var argument = new StringBuilder();
            bool inQuotes = false;
            while (index < text.Length)
            {
                char current = text[index];
                if (char.IsWhiteSpace(current) && !inQuotes)
                    break;

                if (current == '\\')
                {
                    int slashStart = index;
                    while (index < text.Length && text[index] == '\\')
                        index++;
                    int slashCount = index - slashStart;
                    if (index < text.Length && text[index] == '"')
                    {
                        argument.Append('\\', slashCount / 2);
                        if (slashCount % 2 == 0)
                        {
                            inQuotes = !inQuotes;
                            index++;
                        }
                        else
                        {
                            argument.Append('"');
                            index++;
                        }
                    }
                    else
                    {
                        argument.Append('\\', slashCount);
                    }
                    continue;
                }

                if (current == '"')
                {
                    inQuotes = !inQuotes;
                    index++;
                    continue;
                }

                argument.Append(current);
                index++;
            }
            result.Add(argument.ToString());
        }
        return result;
    }

    private readonly record struct ProcessKey(int Pid, DateTimeOffset StartedAt);
}
