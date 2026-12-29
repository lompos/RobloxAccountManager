using System.Net;
using Ram.Core;

namespace Ram.Roblox.Tests;

public sealed class ReviewTests
{
    /// <summary>Sends the headers at once and then never finishes the body.</summary>
    private sealed class StuckBodyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StuckContent() });
    }

    private sealed class StuckContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.Delay(Timeout.Infinite);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    [Fact]
    public async Task A_stuck_answer_ends_with_a_network_error()
    {
        using var api = new RobloxApi(new RobloxConfig(), new StuckBodyHandler()) { RequestTimeout = TimeSpan.FromMilliseconds(100) };
        var error = await Assert.ThrowsAsync<RamException>(() => api.FindUserAsync("invented_user").WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(ErrorCode.NetworkUnavailable, error.Code);
    }

    [Fact]
    public async Task A_stuck_answer_can_be_cancelled()
    {
        using var api = new RobloxApi(new RobloxConfig(), new StuckBodyHandler());
        using var cancel = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.FindUserAsync("invented_user", cancel.Token).WaitAsync(TimeSpan.FromSeconds(10)));
    }
}

/// <summary>Checks the public addresses against the real Roblox, without any account. Only runs with RAM_LIVE=1.</summary>
public sealed class LiveTests
{
    private sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("RAM_LIVE") != "1") Skip = "Set RAM_LIVE=1 to contact Roblox.";
        }
    }

    [LiveFact]
    public async Task Public_addresses_still_answer_as_expected()
    {
        using var api = new RobloxApi(new RobloxConfig());
        var failures = new List<string>();
        async Task Check(string name, Func<Task<bool>> test)
        {
            try { if (!await test()) failures.Add(name + ": empty"); }
            catch (Exception e) { failures.Add($"{name}: {(e as RamException)?.Code.ToString() ?? e.GetType().Name}"); }
        }

        await Check("user", async () => (await api.FindUserAsync("Roblox"))?.Id == 1);
        await Check("avatar", async () => (await api.GetAvatarUrlsAsync([1])).ContainsKey(1));
        await Check("game", async () => await api.GetGameByPlaceAsync(1818) is { Name.Length: > 0, IconUrl: not null });
        await Check("unknown place", async () => await api.GetGameByPlaceAsync(999999999999999) is null);
        IReadOnlyList<GameInfo> games = [];
        await Check("search", async () => (games = await api.SearchGamesAsync("obby")) is [{ PlaceId: > 0, Name.Length: > 0, IconUrl: not null }, ..]);
        await Check("servers", async () => games.Count > 0 && (await api.GetServersAsync(games[0].PlaceId, false)).Servers is [{ JobId.Length: 36, MaxPlayers: > 0 }, ..]);
        Assert.Empty(failures);
    }
}