using System.Diagnostics;
using Ram.Core;

namespace Ram.Guard.Tests;

public sealed class UnreadableClientTests
{
    [Fact]
    public void Client_without_readable_command_line_is_still_listed_and_read_again()
    {
        // A harmless own child process stands in for the client.
        var info = new ProcessStartInfo("ping.exe", "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false };
        using var child = Process.Start(info)!;
        try
        {
            string? commandLine = null;
            var processes = new RobloxProcesses(new RobloxConfig { PlayerProcessName = "ping" }, _ => commandLine);

            var unreadable = Assert.Single(processes.List(), p => p.Pid == child.Id);
            Assert.False(unreadable.IsTrayClient);
            Assert.Null(unreadable.LaunchTimeMs);

            commandLine = "x.exe roblox-player:1+launchtime:123456+browsertrackerid:789";
            var readable = Assert.Single(processes.List(), p => p.Pid == child.Id);
            Assert.Equal(123456, readable.LaunchTimeMs);
            Assert.Equal(789, readable.BrowserTrackerId);
        }
        finally
        {
            child.Kill();
            child.WaitForExit();
        }
    }
}