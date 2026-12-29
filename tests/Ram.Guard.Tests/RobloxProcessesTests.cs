using System.Diagnostics;
using Ram.Core;
using Ram.Guard;

namespace Ram.Guard.Tests;

public sealed class RobloxProcessesTests
{
    [Fact]
    public void CommandLineParsingSupportsFormatsWithoutRetainingTicket()
    {
        const string ticket = "invented-login-ticket-do-not-retain";
        string[] commandLines =
        [
            $"roblox-player:1+launchtime:123+browsertrackerid:456+ticket={ticket}",
            $"--launchtime=789 --browserTrackerId%3D101 --launch-to-tray ticket={ticket}",
            $"roblox-player:1+launchtime 222+browsertrackerid 333 ticket={ticket}",
        ];

        RobloxCommandLineInfo[] infos = commandLines
            .Select(line => RobloxProcesses.ParseCommandLine(line, "--launch-to-tray"))
            .ToArray();

        Assert.Equal(123, infos[0].LaunchTimeMs);
        Assert.Equal(456, infos[0].BrowserTrackerId);
        Assert.False(infos[0].IsTrayClient);
        Assert.Equal(789, infos[1].LaunchTimeMs);
        Assert.Equal(101, infos[1].BrowserTrackerId);
        Assert.True(infos[1].IsTrayClient);
        Assert.Equal(222, infos[2].LaunchTimeMs);
        Assert.Equal(333, infos[2].BrowserTrackerId);
        foreach (RobloxCommandLineInfo info in infos)
            Assert.DoesNotContain(ticket, info.ToString());
    }

    [Fact]
    public void EmptyCommandLineHasNoParsedValues()
    {
        RobloxCommandLineInfo info = RobloxProcesses.ParseCommandLine(null, "--launch-to-tray");
        Assert.False(info.IsTrayClient);
        Assert.Null(info.LaunchTimeMs);
        Assert.Null(info.BrowserTrackerId);
    }

    [Fact]
    public void RegistryCommandSplittingHandlesQuotesAndSpaces()
    {
        RegistryCommand quoted = RobloxProcesses.SplitRegistryCommand(
            "\"C:\\Program Files\\Roblox\\RobloxPlayerBeta.exe\" \"%1\" --flag \"two words\"");
        Assert.Equal("C:\\Program Files\\Roblox\\RobloxPlayerBeta.exe", quoted.ExecutablePath);
        Assert.Equal(new[] { "%1", "--flag", "two words" }, quoted.Arguments);

        RegistryCommand unquoted = RobloxProcesses.SplitRegistryCommand(
            "C:\\Program Files\\Roblox\\RobloxPlayerBeta.exe %1");
        Assert.Equal("C:\\Program Files\\Roblox\\RobloxPlayerBeta.exe", unquoted.ExecutablePath);
        Assert.Equal(new[] { "%1" }, unquoted.Arguments);
    }

    [Fact]
    public void InvalidProtocolDoesNotExposeLaunchValue()
    {
        var processes = new RobloxProcesses(GuardTestData.Config());
        const string uri = "not-roblox:1+ticket=invented-secret";
        ArgumentException error = Assert.Throws<ArgumentException>(() => processes.Start(uri));
        Assert.DoesNotContain(uri, error.Message);
    }

    [Fact]
    public async Task CloseAsyncClosesOwnedChildProcess()
    {
        Process child = StartOwnedChild();
        try
        {
            var processes = new RobloxProcesses(GuardTestData.Config());
            RobloxProcess description = Describe(child);
            await processes.CloseAsync(description);
            Assert.True(child.HasExited);
        }
        finally
        {
            CleanupChild(child);
        }
    }

    [Fact]
    public async Task CloseAsyncWithWrongStartTimeLeavesOwnedChildRunning()
    {
        Process child = StartOwnedChild();
        try
        {
            var processes = new RobloxProcesses(GuardTestData.Config());
            RobloxProcess description = Describe(child) with { StartedAt = Describe(child).StartedAt.AddHours(1) };
            await processes.CloseAsync(description);
            Assert.False(child.HasExited);
        }
        finally
        {
            CleanupChild(child);
        }
    }

    private static Process StartOwnedChild()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = "/c ping -n 30 127.0.0.1",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        return Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start test child.");
    }

    private static RobloxProcess Describe(Process child) => new(
        child.Id,
        new DateTimeOffset(child.StartTime),
        false,
        false,
        null,
        null);

    private static void CleanupChild(Process child)
    {
        try
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                child.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException)
        {
        }
        finally
        {
            child.Dispose();
        }
    }
}
