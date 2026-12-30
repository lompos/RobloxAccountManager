using System.Diagnostics;
using Ram.Core;

namespace Ram.ClientLog.Tests;

/// <summary>Uses invented log lines in the format of client 0.751.</summary>
public sealed class ClientLogWatcherTests : IDisposable
{
    private const string Join = "2026-01-01T10:00:00.000Z,42.5,194c,6 [FLog::Output] ! Joining game '11111111-2222-3333-4444-555555555555' place 123456 at 10.0.0.1";
    private const string Disconnect = "2026-01-01T10:05:00.000Z,211.1,55fc,6,Info [DFLog::NetworkClient] Client:Disconnect";
    private const string Removed = "2026-01-01T10:05:00.200Z,211.3,5528,7 [FLog::Network] NetworkClient:Remove";
    private const string Left = "2026-01-01T10:05:00.000Z,211.1,411c,6 [FLog::SingleSurfaceApp] leaveUGCGameInternal";
    private const string Teleport = "2026-01-01T10:05:00.000Z,594.4,1640,6,Info [FLog::UgcExperienceController] UgcExperienceController: doTeleport: url ";
    private const string ShutDown = "2026-01-01T10:05:00.000Z,340.2,411c,6 [FLog::SingleSurfaceApp] shutDown: (stage:UGCGame).";

    private const string Lost277 = "2026-01-01T10:05:00.000Z,211.1,55fc,7 [FLog::Network] Disconnection Notification. Reason: 277";
    private const string Left285 = "2026-01-01T10:05:00.000Z,211.1,55fc,7 [FLog::Network] Sending disconnect with reason: 285";

    private static string At(string line, string time) => "2026-01-01T" + time + "Z" + line[line.IndexOf(',')..];

    private readonly string _root = Directory.CreateTempSubdirectory("ram-log-").FullName;
    private readonly Dictionary<string, int> _owners = new(StringComparer.OrdinalIgnoreCase);
    private readonly ClientLogWatcher _watcher;
    private readonly RobloxProcess _client = Client(1);

    public ClientLogWatcherTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "logs"));
        _watcher = new ClientLogWatcher(new RobloxConfig(), _root, f => _owners.TryGetValue(f, out var pid) ? [4711, pid] : [], TimeProvider.System);
    }

    public void Dispose()
    {
        // Windows may release the file of a process that was just ended a moment later.
        for (var attempt = 0; ; attempt++)
        {
            try { Directory.Delete(_root, true); return; }
            catch (IOException) when (attempt < 50) { Thread.Sleep(100); }
        }
    }

    private static RobloxProcess Client(int pid) => new(pid, DateTimeOffset.UtcNow, true, false, null, null);

    private string Log(int pid, string name = "a")
    {
        var file = Path.Combine(_root, "logs", $"0.751_{name}_Player_{pid}_last.log");
        File.WriteAllText(file, "");
        _owners[file] = pid;
        return file;
    }

    private static void Write(string file, params string[] lines) => File.AppendAllText(file, string.Concat(lines.Select(l => l + "\r\n")));

    private List<ClientEvent> PollTwice() => [.. _watcher.Poll([_client]), .. _watcher.Poll([_client])];

    [Fact]
    public void Joined_reports_place_once()
    {
        var log = Log(1);
        Write(log, Join);
        Assert.Equal([new ClientEvent(1, ClientSignal.Joined, 123456)], PollTwice());
        Assert.True(_watcher.IsWatching(1));
    }

    [Fact]
    public void Lost_connection_is_reported_once_with_reason()
    {
        var log = Log(1);
        Write(log, Join);
        _watcher.Poll([_client]);
        Write(log, Disconnect, "x [FLog::Network] Sending disconnect with reason: 277", Removed, Disconnect);
        Assert.Equal([new ClientEvent(1, ClientSignal.Disconnected, null, 277)], PollTwice());
        Assert.Empty(PollTwice());
    }

    [Fact]
    public void Reason_written_after_the_first_line_is_still_used()
    {
        var log = Log(1);
        Write(log, Join, Disconnect);
        Assert.Single(_watcher.Poll([_client]));
        Write(log, "x [FLog::Network] Lost connection with reason: 273");
        Assert.Equal(273, Assert.Single(_watcher.Poll([_client])).ReasonCode);
    }

    [Theory]
    [InlineData(Left)]
    [InlineData(ShutDown)]
    [InlineData(Left285)]
    public void Leaving_on_purpose_is_not_a_lost_connection(string line)
    {
        var log = Log(1);
        Write(log, Join, line, Disconnect, Removed);
        Assert.Equal([ClientSignal.Joined, ClientSignal.LeftByUser], PollTwice().Select(e => e.Signal));
    }

    [Fact]
    public void Closing_the_error_message_does_not_hide_the_lost_connection()
    {
        var log = Log(1);
        Write(log, Join, Lost277, Disconnect, Left);
        Assert.Equal([ClientSignal.Joined, ClientSignal.Disconnected], PollTwice().Select(e => e.Signal));
    }

    [Fact]
    public void Teleport_between_places_is_not_a_lost_connection()
    {
        var log = Log(1);
        // Order and distances as in a real log: the old connection ends after the new game was joined.
        Write(log, Join, Teleport, Disconnect, Removed, At(Join.Replace("123456", "777"), "10:05:00.400"), At(Disconnect, "10:05:00.600"), At(Left285, "10:05:00.600"), At(Removed, "10:05:00.600"));
        Assert.Equal([ClientSignal.Joined, ClientSignal.Teleporting, ClientSignal.Joined], PollTwice().Select(e => e.Signal));
        Write(log, At(Disconnect, "10:09:00.000"));
        Assert.Equal([ClientSignal.Disconnected], PollTwice().Select(e => e.Signal));
    }

    [Theory]
    [InlineData("[FLog::Network] Disconnect reason received: 301", 301)]
    [InlineData("[FLog::Network] Disconnection Notification. Reason: 288", 288)]
    [InlineData("[FLog::Network] Sending disconnect with reason: -1", null)]
    [InlineData("[FLog::Network] Lost connection with reason : Lost connection to the game server, please reconnect", null)]
    [InlineData("[FLog::Network] Client has been disconnected with reason: Disconnected from game, please reconnect", null)]
    [InlineData("[FLog::Output] Session Transition FSM: Error Occurred.", null)]
    public void Known_lines_of_a_lost_connection_are_recognised(string text, int? reason)
    {
        var log = Log(1);
        Write(log, Join, "2026-01-01T10:05:00.000Z,211.1,55fc,7 " + text);
        Assert.Equal([new ClientEvent(1, ClientSignal.Joined, 123456), new ClientEvent(1, ClientSignal.Disconnected, null, reason)], PollTwice());
    }

    [Fact]
    public void Closing_the_window_counts_as_leaving_in_any_line_order()
    {
        var log = Log(1);
        Write(log, Join, Disconnect, ShutDown);
        Assert.Equal([ClientSignal.Joined, ClientSignal.LeftByUser], PollTwice().Select(e => e.Signal));
    }

    [Fact]
    public void Connection_loss_after_a_failed_teleport_is_reported()
    {
        var log = Log(1);
        Write(log, Join, Teleport, At(Lost277, "10:06:30.000"));
        Assert.Equal([ClientSignal.Joined, ClientSignal.Teleporting, ClientSignal.Disconnected], PollTwice().Select(e => e.Signal));
    }

    [Fact]
    public void Final_lines_are_read_after_the_process_ended()
    {
        var log = Log(1);
        Write(log, Join);
        _watcher.Poll([_client]);
        Write(log, Left, Disconnect);
        Assert.Equal([ClientSignal.LeftByUser], _watcher.Poll([]).Select(e => e.Signal));
        Assert.False(_watcher.IsWatching(1));
    }

    [Fact]
    public void Lines_written_in_two_parts_are_put_together()
    {
        var log = Log(1);
        File.AppendAllText(log, Join[..90]);
        Assert.Empty(PollTwice());
        File.AppendAllText(log, Join[90..] + "\n");
        Assert.Equal(123456, Assert.Single(PollTwice()).PlaceId);
    }

    [Fact]
    public void Clients_do_not_get_mixed_up()
    {
        var (a, b, second) = (Log(1), Log(2, "b"), Client(2));
        Write(a, Join);
        Write(b, Join.Replace("123456", "999"));
        _watcher.Poll([_client, second]);
        Write(b, Disconnect);
        _watcher.Poll([_client, second]);
        Assert.Equal([new ClientEvent(2, ClientSignal.Disconnected)], _watcher.Poll([_client, second]));
    }

    [Fact]
    public void Unknown_owner_and_missing_folder_give_no_events()
    {
        Write(Path.Combine(_root, "logs", "x_Player_y.log"), Join);
        Assert.Empty(PollTwice());
        Assert.False(_watcher.IsWatching(1));
        var other = new ClientLogWatcher(new RobloxConfig(), Path.Combine(_root, "missing"), _ => [1], TimeProvider.System);
        Assert.Empty(other.Poll([_client]));
    }

    [Fact]
    public void Events_never_contain_other_log_content()
    {
        var log = Log(1);
        Write(log, Join, "x doTeleport: ticket SECRET-TICKET");
        Assert.DoesNotContain("SECRET", string.Join(";", PollTwice()));
    }

    [Fact]
    public void File_owner_is_found_through_windows()
    {
        var file = Path.Combine(_root, "held.txt");
        // Own harmless child process that keeps a file open.
        var info = new ProcessStartInfo("cmd.exe", $"/c ping -n 30 127.0.0.1 > \"{file}\"") { CreateNoWindow = true, UseShellExecute = false };
        using var process = Process.Start(info)!;
        try
        {
            IReadOnlyList<int> owners = [];
            for (var i = 0; i < 50 && owners.Count == 0; i++)
            {
                Thread.Sleep(100);
                if (File.Exists(file)) owners = FileOwner.Find(file);
            }
            Assert.Contains(process.Id, owners);
        }
        finally
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
        }
    }
}
