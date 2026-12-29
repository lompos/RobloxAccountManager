using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ram.Core;

namespace Ram.ClientLog;

/// <summary>
/// Follows the log file of every running client and reports connection events. Files are opened read-only with full
/// sharing, so Roblox is never disturbed. Log lines may contain tickets: they are matched and dropped, never kept.
/// </summary>
public sealed class ClientLogWatcher : IClientLogWatcher
{
    private readonly string _folder;
    private readonly string _filePattern;
    private readonly Regex _joined;
    private readonly Regex _teleport;
    private readonly Regex _left;
    private readonly Regex _disconnect;
    private readonly Regex _ended;
    private readonly int[] _leftReasons;
    private readonly Func<string, IReadOnlyList<int>> _findOwners;
    private readonly TimeProvider _time;
    private readonly Dictionary<int, Follower> _followers = [];
    private readonly object _lock = new();

    public ClientLogWatcher(RobloxConfig config) : this(config,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox"), FileOwner.Find, TimeProvider.System)
    {
    }

    internal ClientLogWatcher(RobloxConfig config, string robloxFolder, Func<string, IReadOnlyList<int>> findOwners, TimeProvider time)
    {
        _folder = Path.Combine(robloxFolder, config.LogFolder);
        _filePattern = config.LogFilePattern;
        _joined = Compile(config.LogJoinedPattern);
        _teleport = Compile(config.LogTeleportPattern);
        _left = Compile(config.LogLeftPattern);
        _disconnect = Compile(config.LogDisconnectPattern);
        _ended = Compile(config.LogConnectionEndPattern);
        _leftReasons = config.LeftByUserReasons;
        _findOwners = findOwners;
        _time = time;
    }

    private static Regex Compile(string pattern) => new(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public bool IsWatching(int pid)
    {
        lock (_lock) return _followers.TryGetValue(pid, out var f) && f.File is not null;
    }

    public IReadOnlyList<ClientEvent> Poll(IReadOnlyCollection<RobloxProcess> clients)
    {
        var events = new List<ClientEvent>();
        lock (_lock)
        {
            // A pid can be reused, so the start time belongs to the identity.
            foreach (var pid in _followers.Keys.Where(p => !clients.Any(c => c.Pid == p && c.StartedAt == _followers[p].StartedAt)).ToList())
            {
                // The last lines tell whether the user closed the window, so read them before letting go.
                Read(pid, _followers[pid], events, final: true);
                _followers.Remove(pid);
            }
            foreach (var client in clients)
            {
                if (!_followers.TryGetValue(client.Pid, out var follower))
                    _followers[client.Pid] = follower = new Follower(client.StartedAt);
                if (follower.File is null) FindFile(client, follower);
                Read(client.Pid, follower, events, final: false);
            }
        }
        return events;
    }

    private void FindFile(RobloxProcess client, Follower follower)
    {
        var now = _time.GetUtcNow();
        if (now < follower.NextSearch) return;
        follower.NextSearch = now.AddSeconds(2);
        try
        {
            var used = _followers.Values.Select(f => f.File).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in new DirectoryInfo(_folder).EnumerateFiles(_filePattern)
                         .Where(f => !f.Name.Contains("CrashHandler", StringComparison.OrdinalIgnoreCase) && f.CreationTimeUtc >= client.StartedAt.UtcDateTime.AddSeconds(-10) && !used.Contains(f.FullName))
                         .OrderBy(f => f.CreationTimeUtc))
            {
                if (!_findOwners(file.FullName).Contains(client.Pid)) continue; // The crash handler may use the file as well.
                follower.File = file.FullName;
                return;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Folder missing or busy: try again later.
        }
    }

    private void Read(int pid, Follower f, List<ClientEvent> events, bool final)
    {
        // Report a lost connection one poll later: Roblox writes the reason, or a teleport, in the lines right after it.
        var pending = f.PendingDisconnect;
        if (f.File is not null)
        {
            try
            {
                using var stream = new FileStream(f.File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length < f.Position)
                {
                    f.Position = 0;
                    f.Rest.Clear();
                }
                stream.Position = f.Position;
                var buffer = new byte[64 * 1024];
                int count;
                while ((count = stream.Read(buffer)) > 0)
                {
                    f.Position += count;
                    foreach (var b in buffer.AsSpan(0, count))
                    {
                        if (b == '\n')
                        {
                            Handle(pid, f, Encoding.UTF8.GetString([.. f.Rest]), events);
                            f.Rest.Clear();
                        }
                        else if (f.Rest.Count < 4096) f.Rest.Add(b); // The relevant part is always at the start.
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Next poll continues at the same position.
            }
        }
        if (f.PendingDisconnect && (pending || final))
        {
            f.PendingDisconnect = f.LossConfirmed = f.Connected = false;
            events.Add(new ClientEvent(pid, ClientSignal.Disconnected, ReasonCode: f.Reason));
        }
    }

    private void Handle(int pid, Follower f, string line, List<ClientEvent> events)
    {
        try
        {
            if (_joined.Match(line) is { Success: true } join)
            {
                // The old connection of a teleport is closed shortly after the new one was opened.
                f.IgnoreEndUntil = f.Teleporting ? LineTime(line).AddSeconds(5) : DateTimeOffset.MinValue;
                f.Connected = true;
                f.Teleporting = f.PendingDisconnect = f.LossConfirmed = false;
                f.Reason = null;
                events.Add(new ClientEvent(pid, ClientSignal.Joined, long.TryParse(join.Groups[1].ValueSpan, out var place) ? place : null));
            }
            else if (_teleport.IsMatch(line))
            {
                if (!f.Connected || f.Teleporting) return;
                f.Teleporting = true;
                f.TeleportUntil = LineTime(line).AddSeconds(60);
                f.PendingDisconnect = f.LossConfirmed = false;
                events.Add(new ClientEvent(pid, ClientSignal.Teleporting));
            }
            else if (_left.IsMatch(line)) Leave(pid, f, events);
            else if (_disconnect.Match(line) is { Success: true } lost)
            {
                if (!f.Connected || IsTeleporting(f, line)) return;
                int? reason = int.TryParse(lost.Groups["reason"].ValueSpan, out var code) ? code : null;
                if (reason is { } r && _leftReasons.Contains(r))
                {
                    if (LineTime(line) >= f.IgnoreEndUntil) Leave(pid, f, events);
                    return;
                }
                f.PendingDisconnect = f.LossConfirmed = true;
                if (reason > 0) f.Reason = reason;
            }
            else if (_ended.IsMatch(line))
            {
                if (!f.Connected || IsTeleporting(f, line) || LineTime(line) < f.IgnoreEndUntil) return;
                f.PendingDisconnect = true;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // An unusual line is not worth blocking the monitor.
        }
    }

    private static void Leave(int pid, Follower f, List<ClientEvent> events)
    {
        // After a lost connection the same lines appear when the user closes the error message.
        if (!f.Connected || f.LossConfirmed) return;
        f.Connected = f.Teleporting = f.PendingDisconnect = false;
        events.Add(new ClientEvent(pid, ClientSignal.LeftByUser));
    }

    private bool IsTeleporting(Follower f, string line) => f.Teleporting && LineTime(line) < f.TeleportUntil;

    /// <summary>Time inside the log, so an old log that is read in one go gives the same result as a live one.</summary>
    private DateTimeOffset LineTime(string line)
    {
        var comma = line.IndexOf(',');
        return comma > 0 && DateTimeOffset.TryParse(line.AsSpan(0, comma), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : _time.GetUtcNow();
    }

    private sealed class Follower(DateTimeOffset startedAt)
    {
        public DateTimeOffset StartedAt { get; } = startedAt;
        public DateTimeOffset NextSearch { get; set; }
        public string? File { get; set; }
        public long Position { get; set; }
        public List<byte> Rest { get; } = [];
        public bool Connected { get; set; }
        public bool Teleporting { get; set; }
        public DateTimeOffset TeleportUntil { get; set; }
        public DateTimeOffset IgnoreEndUntil { get; set; }
        public bool PendingDisconnect { get; set; }
        public bool LossConfirmed { get; set; }
        public int? Reason { get; set; }
    }
}
