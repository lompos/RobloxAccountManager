using Ram.Core;

namespace Ram.Launching.Tests;

internal sealed class FakeAccountSource : ILaunchAccountSource
{
    private readonly Dictionary<Guid, Account> _accounts = new();
    private readonly Dictionary<Guid, Queue<Exception>> _sessionErrors = new();

    public FakeAccountSource(params Account[] accounts)
    {
        foreach (var account in accounts) _accounts[account.Id] = account;
    }

    public AppSettings Settings { get; } = new() { LaunchDelaySeconds = 3 };
    public Dictionary<Guid, RobloxSession> Sessions { get; } = new();
    public Dictionary<Guid, Queue<Exception>> SessionErrors => _sessionErrors;

    public Account? GetAccount(Guid accountId) =>
        _accounts.TryGetValue(accountId, out var account) ? account.Clone() : null;

    public Task<RobloxSession> GetSessionAsync(Guid accountId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_sessionErrors.TryGetValue(accountId, out var errors) && errors.Count > 0)
            throw errors.Dequeue();
        if (Sessions.TryGetValue(accountId, out var session)) return Task.FromResult(session);
        return Task.FromResult(new RobloxSession(accountId, "invented-cookie"));
    }

    public void Add(Account account) => _accounts[account.Id] = account;
    public void Remove(Guid accountId) => _accounts.Remove(accountId);
}

internal sealed class FakeRobloxApi : IRobloxApi
{
    private readonly Dictionary<Guid, Queue<Exception>> _ticketErrors = new();

    public List<Guid> TicketRequests { get; } = new();
    public Dictionary<Guid, Queue<Exception>> TicketErrors => _ticketErrors;
    public Func<RobloxSession, LaunchTarget, Task<LaunchTarget>>? ResolveHandler { get; set; }
    public Func<RobloxSession, IReadOnlyCollection<long>, Task<IReadOnlyList<UserPresence>>>? PresenceHandler { get; set; }
    public int PresenceCalls { get; private set; }
    public Action<Guid>? TicketRequested { get; set; }

    public Task<RobloxUser> GetAuthenticatedUserAsync(RobloxSession session, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task<string> GetAuthTicketAsync(RobloxSession session, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        TicketRequests.Add(session.AccountId);
        TicketRequested?.Invoke(session.AccountId);
        if (_ticketErrors.TryGetValue(session.AccountId, out var errors) && errors.Count > 0)
            throw errors.Dequeue();
        return Task.FromResult($"invented-ticket-{session.AccountId:N}-{TicketRequests.Count}");
    }

    public Task<LaunchTarget> ResolveTargetAsync(RobloxSession session, LaunchTarget target, CancellationToken ct = default) =>
        ResolveHandler is null ? Task.FromResult(target) : ResolveHandler(session, target);

    public Task<IReadOnlyList<UserPresence>> GetPresenceAsync(RobloxSession session, IReadOnlyCollection<long> userIds, CancellationToken ct = default)
    {
        PresenceCalls++;
        return PresenceHandler is null
            ? Task.FromResult<IReadOnlyList<UserPresence>>([])
            : PresenceHandler(session, userIds);
    }

    public Task<RobloxUser?> FindUserAsync(string username, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyDictionary<long, string>> GetAvatarUrlsAsync(IReadOnlyCollection<long> userIds, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<GameInfo?> GetGameByPlaceAsync(long placeId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<GameInfo>> SearchGamesAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<ServerPage> GetServersAsync(long placeId, bool smallestFirst, string? cursor = null, CancellationToken ct = default) => throw new NotSupportedException();
}

internal sealed class FakeLaunchUriBuilder : ILaunchUriBuilder
{
    public List<(string Ticket, LaunchTarget? Target, long BrowserTrackerId, long LaunchTimeMs)> Calls { get; } = new();

    public string Build(string ticket, LaunchTarget? target, long browserTrackerId, long launchTimeMs)
    {
        Calls.Add((ticket, target, browserTrackerId, launchTimeMs));
        return $"{launchTimeMs}|{browserTrackerId}|{ticket}";
    }
}

internal sealed class FakeInstanceGuard : IInstanceGuard
{
    public GuardState State { get; set; } = GuardState.Active;
    public int EnsureCalls { get; private set; }
    public Func<CancellationToken, Task<GuardState>>? EnsureHandler { get; set; }

    public GuardState GetState() => State;

    public Task<GuardState> EnsureActiveAsync(CancellationToken ct = default)
    {
        EnsureCalls++;
        return EnsureHandler is null ? Task.FromResult(State) : EnsureHandler(ct);
    }

    public Task<GuardState> CloseBlockingClientsAsync(CancellationToken ct = default) => Task.FromResult(State);
}

internal sealed class FakeRobloxProcesses : IRobloxProcesses
{
    private readonly object _sync = new();
    private readonly List<RobloxProcess> _processes = new();
    private int _nextPid = 100;

    public List<string> StartUris { get; } = new();
    public int StartCount { get { lock (_sync) return StartUris.Count; } }
    public List<RobloxProcess> Closed { get; } = new();
    public bool AutoAdd { get; set; } = true;
    public bool VisibleOnStart { get; set; } = true;
    public Action<string>? Started { get; set; }
    public Func<IReadOnlyList<RobloxProcess>>? ListHandler { get; set; }
    public Func<RobloxProcess, CancellationToken, Task>? CloseHandler { get; set; }

    public IReadOnlyList<RobloxProcess> List()
    {
        if (ListHandler is not null) return ListHandler();
        lock (_sync) return _processes.ToArray();
    }

    public void Start(string launchUri)
    {
        lock (_sync) StartUris.Add(launchUri);
        Started?.Invoke(launchUri);
        if (!AutoAdd) return;
        var parts = launchUri.Split('|');
        var launchTime = long.Parse(parts[0]);
        var browserTrackerId = long.Parse(parts[1]);
        AddProcess(new RobloxProcess(
            NextPid(), DateTimeOffset.UnixEpoch.AddMilliseconds(launchTime), VisibleOnStart,
            false, launchTime, browserTrackerId));
    }

    public Task CloseAsync(RobloxProcess process, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (CloseHandler is not null) return CloseHandler(process, ct);
        lock (_sync)
        {
            Closed.Add(process);
            _processes.RemoveAll(p => p.Pid == process.Pid && p.StartedAt == process.StartedAt);
        }
        return Task.CompletedTask;
    }

    public RobloxProcess AddProcess(RobloxProcess process)
    {
        lock (_sync) _processes.Add(process);
        return process;
    }

    public RobloxProcess AddProcess(bool visible = true, long? launchTimeMs = null, long? browserTrackerId = null, bool tray = false)
    {
        var process = new RobloxProcess(NextPid(), DateTimeOffset.UnixEpoch.AddMilliseconds(Random.Shared.NextInt64(1, 1000000)), visible, tray, launchTimeMs, browserTrackerId);
        return AddProcess(process);
    }

    public void Remove(int pid)
    {
        lock (_sync) _processes.RemoveAll(p => p.Pid == pid);
    }

    public IReadOnlyList<RobloxProcess> Snapshot()
    {
        lock (_sync) return _processes.ToArray();
    }

    private int NextPid()
    {
        lock (_sync) return _nextPid++;
    }
}

internal sealed class FakeClientLogWatcher : IClientLogWatcher
{
    private readonly object _sync = new();
    private readonly Queue<ClientEvent> _events = new();
    private readonly HashSet<int> _watchedPids = new();

    public List<IReadOnlyCollection<RobloxProcess>> PollCalls { get; } = new();
    public Func<IReadOnlyCollection<RobloxProcess>, IReadOnlyList<ClientEvent>>? PollHandler { get; set; }

    public IReadOnlyList<ClientEvent> Poll(IReadOnlyCollection<RobloxProcess> clients)
    {
        lock (_sync)
        {
            PollCalls.Add(clients.ToArray());
            if (PollHandler is not null) return PollHandler(clients);
            var events = _events.ToArray();
            _events.Clear();
            return events;
        }
    }

    public bool IsWatching(int pid)
    {
        lock (_sync) return _watchedPids.Contains(pid);
    }

    public void Watch(int pid)
    {
        lock (_sync) _watchedPids.Add(pid);
    }

    public void Enqueue(ClientEvent clientEvent)
    {
        lock (_sync) _events.Enqueue(clientEvent);
    }
}

internal static class TestData
{
    public static Account Account(LaunchTarget? defaultTarget = null, long? userId = 1001) => new()
    {
        Username = "invented-user",
        HasSession = true,
        DefaultTarget = defaultTarget,
        RobloxUserId = userId,
        BrowserTrackerId = Random.Shared.NextInt64(1_000_000_000_000, 9_999_999_999_999),
    };

    public static RobloxProcess Process(long? launchTime, long browserTrackerId, bool visible = true, int? pid = null) => new(
        pid ?? Random.Shared.Next(1000, 1000000), DateTimeOffset.UnixEpoch.AddMilliseconds(launchTime ?? 1), visible, false, launchTime, browserTrackerId);
}
