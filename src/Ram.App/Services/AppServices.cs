using Ram.ClientLog;
using Ram.Core;
using Ram.Guard;
using Ram.Import;
using Ram.Launching;
using Ram.Roblox;
using Ram.Storage;

namespace Ram.App.Services;

/// <summary>Creates and connects all parts of the app in one place.</summary>
public sealed class AppServices : IAsyncDisposable
{
    public AppServices()
    {
        Config = AppPaths.LoadRobloxConfig();
        Store = new AccountStore(AppPaths.DataFolder);
        Accounts = new AccountService(Store);
        var api = new RobloxApi(Config);
        Api = api;
        Processes = new RobloxProcesses(Config);
        _guard = new InstanceGuard(Config, Processes, () => Program.StartGuardProcess(Accounts.Settings.ProtectSharedStorage), AppPaths.InstanceName);
        _launcher = new LaunchService(Accounts, api, new LaunchUriBuilder(Config), _guard, Processes, new ClientLogWatcher(Config), Config);
        Games = new GameService(Store, Api);
        Images = new ImageCache(Config);
        _api = api;
    }

    private readonly RobloxApi _api;
    private readonly InstanceGuard _guard;
    private readonly LaunchService _launcher;

    public RobloxConfig Config { get; }
    public IAccountStore Store { get; }
    public AccountService Accounts { get; }
    public IRobloxApi Api { get; }
    public IRobloxProcesses Processes { get; }
    public IInstanceGuard Guard => _guard;
    public ILaunchService Launcher => _launcher;
    public ICsvImporter Importer { get; } = new CsvImporter();
    public ILaunchTargetParser Targets { get; } = new LaunchTargetParser();
    public GameService Games { get; }
    public ImageCache Images { get; }

    public Task RestoreRunningClientsAsync() => _launcher.RestoreAsync([.. Accounts.All]);

    public async ValueTask DisposeAsync()
    {
        await _launcher.DisposeAsync().ConfigureAwait(false);
        _guard.Dispose();
        _api.Dispose();
        Images.Dispose();
        await Store.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>Favourites and recently played games.</summary>
public sealed class GameService(IAccountStore store, IRobloxApi api)
{
    private const int MaxRecent = 20;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private List<GameEntry> _games = [];

    public IReadOnlyList<GameEntry> Favorites => [.. _games.Where(g => g.IsFavorite).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)];
    public IReadOnlyList<GameEntry> Recent => [.. _games.Where(g => g.LastPlayedAt is not null).OrderByDescending(g => g.LastPlayedAt)];

    public async Task LoadAsync() => _games = await store.LoadDocumentAsync<List<GameEntry>>(DocumentKeys.Games) ?? [];

    public void Clear() => _games = [];

    /// <summary>Name and icon come later from Roblox; a failure there does not matter.</summary>
    public async Task<GameEntry> RememberAsync(LaunchTarget target, bool? favorite = null, bool played = false)
    {
        await _lock.WaitAsync();
        try
        {
            var entry = _games.FirstOrDefault(g => Same(g.Target, target));
            if (entry is null)
            {
                entry = new GameEntry { Target = target, Name = target.DisplayName ?? DefaultName(target) };
                _games.Add(entry);
            }
            if (played) entry.LastPlayedAt = DateTimeOffset.UtcNow;
            if (favorite is not null) entry.IsFavorite = favorite.Value;
            if (entry.IconUrl is null && target.PlaceId > 0)
            {
                try
                {
                    if (await api.GetGameByPlaceAsync(target.PlaceId) is { } info)
                    {
                        entry.IconUrl = info.IconUrl;
                        if (target.DisplayName is null)
                            entry.Name = target.Kind == LaunchTargetKind.PrivateServer ? $"{info.Name} (Privatserver)" : info.Name;
                    }
                }
                catch (RamException) { }
            }
            var old = _games.Where(g => !g.IsFavorite).OrderByDescending(g => g.LastPlayedAt ?? DateTimeOffset.MinValue).Skip(MaxRecent).ToHashSet();
            _games = [.. _games.Where(g => !old.Contains(g))];
            await store.SaveDocumentAsync(DocumentKeys.Games, _games);
            return entry;
        }
        finally { _lock.Release(); }
    }

    public async Task RemoveAsync(GameEntry entry)
    {
        await _lock.WaitAsync();
        try
        {
            _games = [.. _games.Where(g => g.Id != entry.Id)];
            await store.SaveDocumentAsync(DocumentKeys.Games, _games);
        }
        finally { _lock.Release(); }
    }

    private static bool Same(LaunchTarget a, LaunchTarget b) => a with { DisplayName = null } == b with { DisplayName = null };

    private static string DefaultName(LaunchTarget t) => t.Kind switch
    {
        LaunchTargetKind.PrivateServer => "Privatserver",
        LaunchTargetKind.FollowUser => $"Spieler {t.FollowUserId}",
        _ => $"Spiel {t.PlaceId}",
    };
}
