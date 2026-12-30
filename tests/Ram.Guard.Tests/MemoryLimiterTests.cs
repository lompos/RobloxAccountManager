using System.Diagnostics;
using Ram.Core;

namespace Ram.Guard.Tests;

public sealed class MemoryLimiterTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly AppSettings _settings = new() { LimitMemory = true, MemoryLimitMb = 500 };
    private readonly Dictionary<int, long> _usage = [];
    private readonly List<int> _trimmed = [];
    private readonly MemoryLimiter _limiter;

    public MemoryLimiterTests() => _limiter = new MemoryLimiter(
        () => _settings, () => [.. _usage.Keys.Select(Client)],
        client => _usage[client.Pid] < 0 ? null : _usage[client.Pid] * 1024 * 1024,
        client => { _trimmed.Add(client.Pid); return true; });

    private static RobloxProcess Client(int pid) => new(pid, Start, true, false, null, null);
    private void Check(int seconds) => _limiter.Check(Start.AddSeconds(seconds));

    [Fact]
    public void Only_clients_above_the_limit_are_trimmed()
    {
        _usage[1] = 501; _usage[2] = 500; _usage[3] = -1;
        Check(60);
        Assert.Equal([1], _trimmed);
    }

    [Fact]
    public void Nothing_happens_when_turned_off()
    {
        _settings.LimitMemory = false;
        _usage[1] = 5000;
        Check(60);
        Assert.Empty(_trimmed);
    }

    [Fact]
    public void Client_gets_time_to_start_and_a_pause_between_two_trims()
    {
        _usage[1] = 900;
        Check(10);
        Assert.Empty(_trimmed);
        Check(60); Check(65); Check(85);
        Assert.Equal([1], _trimmed);
        Check(90);
        Assert.Equal([1, 1], _trimmed);
    }

    [Fact]
    public void Error_of_one_client_does_not_affect_the_others()
    {
        var limiter = new MemoryLimiter(() => _settings, () => [Client(1), Client(2)],
            client => client.Pid == 1 ? throw new InvalidOperationException() : long.MaxValue,
            client => { _trimmed.Add(client.Pid); return true; });
        limiter.Check(Start.AddMinutes(1));
        Assert.Equal([2], _trimmed);
    }

    [Fact]
    public void Windows_frees_the_memory_of_another_process()
    {
        // Own harmless child process.
        using var process = Process.Start(new ProcessStartInfo("ping.exe", "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
        try
        {
            Thread.Sleep(500);
            var client = Client(process.Id);
            process.Refresh();
            var before = process.WorkingSet64;
            Assert.InRange(ClientMemory.Read(client) ?? 0, 1, before);
            Assert.True(ClientMemory.Trim(client));
            process.Refresh();
            Assert.True(process.WorkingSet64 < before);
            Assert.False(process.HasExited);
        }
        finally { process.Kill(); process.WaitForExit(); }
        Assert.Null(ClientMemory.Read(Client(-5)));
        Assert.False(ClientMemory.Trim(Client(-5)));
    }
}