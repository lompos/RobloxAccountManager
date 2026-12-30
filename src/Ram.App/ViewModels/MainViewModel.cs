using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ram.App.Services;
using Ram.Core;

namespace Ram.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Dictionary<Guid, AccountRow> _rows = [];
    /// <summary>Plain list on purpose: any number of changes is followed by a single refresh of the view.</summary>
    private readonly List<AccountRow> _rowList = [];
    private readonly DispatcherTimer _refreshTimer;
    private List<AccountGroup> _groups = [];
    private List<LaunchProfile> _profiles = [];
    private IReadOnlyList<AccountRow> _selection = [];
    private bool _settingTarget;

    public MainViewModel(AppServices services)
    {
        _services = services;
        SelectedSort = SortOptions[0];
        View = new ListCollectionView(_rowList);
        View.Filter = o => o is AccountRow row && (SelectedFilter?.Includes(row) ?? true) && row.Matches(Search.Trim());
        // Many status changes in a short time lead to one refresh only.
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
        _refreshTimer.Tick += (_, _) => { _refreshTimer.Stop(); RefreshNow(); };
        services.Accounts.Changed += id => _dispatcher.BeginInvoke(() => OnAccountChanged(id));
        L.Changed += OnLanguageChanged;
        services.Launcher.StateChanged += change => _dispatcher.BeginInvoke(() => OnStateChanged(change));
        ApplySort();
    }

    public ListCollectionView View { get; }
    public ObservableCollection<FilterItem> Filters { get; } = [];
    public IReadOnlyList<AccountGroup> Groups => _groups;
    public IReadOnlyList<LaunchProfile> Profiles => _profiles;
    public AppServices Services => _services;

    public IReadOnlyList<SortOption> SortOptions { get; private set; } = CreateSortOptions();

    private static IReadOnlyList<SortOption> CreateSortOptions() =>
    [
        new(L.T("Custom order"), (a, b) => a.Account.SortOrder.CompareTo(b.Account.SortOrder)),
        new("Name", (a, b) => string.Compare(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase)),
        new(L.T("Last launched"), (a, b) => Nullable.Compare(b.Account.LastLaunchedAt, a.Account.LastLaunchedAt)),
        new("Status", (a, b) => StatusRank(a.Status).CompareTo(StatusRank(b.Status))),
        new(L.T("Group"), (a, b) => string.Compare(a.GroupName, b.GroupName, StringComparison.CurrentCultureIgnoreCase)),
    ];

    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial FilterItem? SelectedFilter { get; set; }
    [ObservableProperty] public partial SortOption SelectedSort { get; set; }
    [ObservableProperty] public partial string TargetText { get; set; } = "";
    [ObservableProperty] public partial string TargetHint { get; set; } = HomeHint;
    [ObservableProperty] public partial bool TargetInvalid { get; set; }
    [ObservableProperty] public partial LaunchTarget? Target { get; set; }
    [ObservableProperty] public partial string? Notice { get; set; }
    [ObservableProperty] public partial string? NoticeHint { get; set; }
    [ObservableProperty] public partial bool ShowCloseRoblox { get; set; }
    [ObservableProperty] public partial bool IsEmpty { get; set; }
    [ObservableProperty] public partial bool NothingFound { get; set; }
    [ObservableProperty] public partial string LaunchLabel { get; set; } = L.T("Launch");
    [ObservableProperty] public partial string SelectionText { get; set; } = "";
    [ObservableProperty] public partial bool HasQueue { get; set; }
    [ObservableProperty] public partial bool HasRunning { get; set; }

    private static string HomeHint => L.T("Leave empty to launch the account’s default game or the Roblox home page.");

    public IReadOnlyList<AccountRow> Selection
    {
        get => _selection;
        set
        {
            _selection = value;
            UpdateSelectionTexts();
            LaunchCommand.NotifyCanExecuteChanged();
        }
    }

    public async Task LoadAsync()
    {
        await _services.Accounts.LoadAsync();
        OnPropertyChanged(nameof(AutoRejoin));
        await _services.Games.LoadAsync();
        _groups = await _services.Store.LoadDocumentAsync<List<AccountGroup>>(DocumentKeys.Groups) ?? [];
        _profiles = await _services.Store.LoadDocumentAsync<List<LaunchProfile>>(DocumentKeys.Profiles) ?? [];
        RebuildFilters();
        ReloadRows();
        if (_services.Store.RecoveryNotice is { } notice) ShowNotice(notice);
        _ = GuardedAsync(PrepareRobloxAsync);
        _ = LoadAvatarsAsync();
    }

    private async Task PrepareRobloxAsync()
    {
        var state = await Task.Run(() => _services.Guard.EnsureActiveAsync());
        ShowGuardState(state);
        await Task.Run(_services.RestoreRunningClientsAsync);
    }

    private void ShowGuardState(GuardState state)
    {
        if (state == GuardState.BlockedByOpenClient)
            ShowNotice(L.T("Roblox is already running and blocks launching several accounts."), L.T("Close the open Roblox. Launching several accounts will then keep working."), closeRoblox: true);
        else if (state != GuardState.Active)
            ShowNotice(L.T("The guard for launching several accounts is not running."), L.T("Restart the app. If that does not help, check whether antivirus software is blocking it."));
        else if (ShowCloseRoblox) DismissNotice();
    }

/// <summary>Texts in XAML update by themselves; this renews everything that was built in code.</summary>
    private void OnLanguageChanged()
    {
        var sort = Math.Max(0, SortOptions.ToList().IndexOf(SelectedSort));
        SortOptions = CreateSortOptions();
        OnPropertyChanged(nameof(SortOptions));
        SelectedSort = SortOptions[sort];
        RebuildFilters();
        TargetHint = TargetInvalid ? InvalidTargetHint : Target is null ? HomeHint : Describe(Target);
        foreach (var row in _rowList) row.Update(row.Account, row.GroupName);
        DismissNotice();
        RefreshNow();
    }

    // ------------------------------------------------------------ list

    public void ReloadRows()
    {
        var accounts = _services.Accounts.All;
        var ids = accounts.Select(a => a.Id).ToHashSet();
        foreach (var row in _rowList.Where(r => !ids.Contains(r.Id)).ToList())
        {
            _rowList.Remove(row);
            _rows.Remove(row.Id);
        }
        foreach (var account in accounts)
        {
            if (_rows.TryGetValue(account.Id, out var known)) known.Update(account, GroupName(account.GroupId));
            else
            {
                var row = new AccountRow(account);
                row.Update(account, GroupName(account.GroupId));
                _rows[account.Id] = row;
                _rowList.Add(row);
            }
        }
        RefreshNow();
    }

    private void OnAccountChanged(Guid id)
    {
        if (_services.Accounts.GetAccount(id) is not { } account || !_rows.TryGetValue(id, out var row)) return;
        var avatarMissing = row.Avatar is null && row.Account.RobloxUserId is null && account.RobloxUserId is not null;
        row.Update(account, GroupName(account.GroupId));
        if (avatarMissing) _ = LoadAvatarsAsync();
        ScheduleRefresh();
    }

    private void OnStateChanged(AccountStateChange change)
    {
        if (!_rows.TryGetValue(change.AccountId, out var row)) return;
        var before = row.Status;
        row.SetRuntime(change);
        if (change.Status == AccountStatus.SessionExpired && row.Account.HasSession)
            _ = GuardedAsync(() => _services.Accounts.MarkExpiredAsync(change.AccountId));
        if (change.Status == AccountStatus.ClientOpen && before == AccountStatus.Launching)
            _ = GuardedAsync(() => _services.Accounts.UpdateAsync(change.AccountId, a => a.LastLaunchedAt = DateTimeOffset.UtcNow));
        if (change.Status == AccountStatus.Error && before != AccountStatus.Error)
        {
            // Only this notice offers the button that closes a blocking Roblox window.
            if (_services.Guard.GetState() is var guard and not GuardState.Active) ShowGuardState(guard);
            else ShowNotice($"{row.Title}: {change.Message}", change.Hint);
        }
        ScheduleRefresh();
    }

    private void ScheduleRefresh()
    {
        if (!_refreshTimer.IsEnabled) _refreshTimer.Start();
    }

    private void RefreshNow()
    {
        foreach (var filter in Filters) filter.Count = _rowList.Count(filter.Includes);
        View.Refresh();
        IsEmpty = _rowList.Count == 0;
        NothingFound = !IsEmpty && View.IsEmpty;
        HasQueue = _rowList.Any(r => r.Status == AccountStatus.Queued);
        HasRunning = _rowList.Any(r => r.IsRunning);
        UpdateSelectionTexts();
    }

    private void UpdateSelectionTexts()
    {
        var count = _selection.Count;
        LaunchLabel = count > 1 ? L.F($"Launch {count}") : L.T("Launch");
        SelectionText = count switch
        {
            0 => L.F($"{View?.Count ?? 0} accounts"),
            1 => L.F($"{_selection[0].Title} selected"),
            _ => L.F($"{count} accounts selected"),
        };
    }

    partial void OnSearchChanged(string value) => ScheduleRefresh();
    partial void OnSelectedFilterChanged(FilterItem? value) => ScheduleRefresh();
    partial void OnSelectedSortChanged(SortOption value) => ApplySort();

    private void ApplySort()
    {
        // Empty for a moment while the list box gets its translated options.
        if (View is null || SelectedSort is null) return;
        var compare = SelectedSort.Compare;
        View.CustomSort = Comparer<object>.Create((x, y) =>
        {
            var (a, b) = ((AccountRow)x, (AccountRow)y);
            var result = compare(a, b);
            return result != 0 ? result : string.Compare(a.Account.Username, b.Account.Username, StringComparison.OrdinalIgnoreCase);
        });
    }

    private static int StatusRank(AccountStatus s) => s switch
    {
        AccountStatus.InGame => 0,
        AccountStatus.ClientOpen => 1,
        AccountStatus.Launching => 2,
        AccountStatus.Queued => 3,
        AccountStatus.Error => 4,
        AccountStatus.SignedIn => 5,
        AccountStatus.SessionExpired => 6,
        _ => 7,
    };

    private async Task LoadAvatarsAsync()
    {
        try
        {
            var missing = _rowList.Where(r => r.Account is { RobloxUserId: not null, AvatarUrl: null }).ToList();
            if (missing.Count > 0)
            {
                var urls = await Task.Run(() => _services.Api.GetAvatarUrlsAsync([.. missing.Select(r => r.Account.RobloxUserId!.Value)]));
                foreach (var row in missing)
                    if (urls.TryGetValue(row.Account.RobloxUserId!.Value, out var url))
                        await _services.Accounts.UpdateAsync(row.Id, a => a.AvatarUrl = url);
            }
            await Task.WhenAll(_rowList.ToList().Where(r => r.Avatar is null && _services.Accounts.GetAccount(r.Id)?.AvatarUrl is not null)
                .Select(async r => r.Avatar = await _services.Images.GetAsync(_services.Accounts.GetAccount(r.Id)?.AvatarUrl)));
        }
        catch (RamException) { } // Pictures are optional.
    }

    // ------------------------------------------------------------ groups

    private string GroupName(Guid? id) => id is null ? "" : _groups.FirstOrDefault(g => g.Id == id)?.Name ?? "";

    private void RebuildFilters()
    {
        var selected = SelectedFilter;
        Filters.Clear();
        Filters.Add(new FilterItem(FilterKind.All, L.T("All accounts"), "\uE716"));
        Filters.Add(new FilterItem(FilterKind.Playing, L.T("Running"), "\uE768"));
        Filters.Add(new FilterItem(FilterKind.SignedIn, L.T("Signed in"), "\uE73E"));
        Filters.Add(new FilterItem(FilterKind.NeedsLogin, L.T("Needs sign-in"), "\uE785"));
        Filters.Add(new FilterItem(FilterKind.Error, L.T("Error"), "\uE783"));
        foreach (var g in _groups.OrderBy(g => g.SortOrder).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
            Filters.Add(new FilterItem(FilterKind.Group, g.Name, "\uE8B7", g));
        SelectedFilter = Filters.FirstOrDefault(f => f.Kind == selected?.Kind && f.Group?.Id == selected.Group?.Id) ?? Filters[0];
    }

    public async Task<AccountGroup?> AddGroupAsync(string name)
    {
        name = name.Trim();
        if (name.Length == 0) return null;
        if (_groups.FirstOrDefault(g => g.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase)) is { } existing) return existing;
        var group = new AccountGroup { Name = name, SortOrder = _groups.Count };
        _groups.Add(group);
        await SaveGroupsAsync();
        return group;
    }

    public async Task RenameGroupAsync(AccountGroup group, string name)
    {
        if (name.Trim().Length == 0) return;
        group.Name = name.Trim();
        await SaveGroupsAsync();
        ReloadRows();
    }

    /// <summary>Accounts stay, they just lose the group.</summary>
    public async Task DeleteGroupAsync(AccountGroup group)
    {
        foreach (var row in _rowList.Where(r => r.Account.GroupId == group.Id).ToList())
            await _services.Accounts.UpdateAsync(row.Id, a => a.GroupId = null);
        _groups.Remove(group);
        await SaveGroupsAsync();
    }

    private async Task SaveGroupsAsync()
    {
        await _services.Store.SaveDocumentAsync(DocumentKeys.Groups, _groups);
        RebuildFilters();
        RefreshNow();
    }

    public Task MoveToGroupAsync(IEnumerable<AccountRow> rows, Guid? groupId) =>
        ForEachAsync(rows, r => _services.Accounts.UpdateAsync(r.Id, a => a.GroupId = groupId));

    // ------------------------------------------------------------ target

    partial void OnTargetTextChanged(string value)
    {
        if (_settingTarget) return;
        var text = value.Trim();
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Target = parts.Length == 2 ? _services.Targets.Parse(parts[0], parts[1]) : _services.Targets.Parse(text);
        TargetInvalid = text.Length > 0 && Target is null;
        TargetHint = TargetInvalid ? InvalidTargetHint : Target is null ? HomeHint : Describe(Target);
    }

    public void SetTarget(LaunchTarget? target, string name)
    {
        _settingTarget = true;
        Target = target;
        TargetText = name;
        TargetInvalid = false;
        TargetHint = target is null ? HomeHint : Describe(target);
        _settingTarget = false;
    }

    private static string InvalidTargetHint => L.T("Not recognized. Use a place ID, game link, private server link or “place ID server ID”.");

    private static string Describe(LaunchTarget t) => t.Kind switch
    {
        LaunchTargetKind.Place => L.T("Any public server"),
        LaunchTargetKind.Server => L.T("A specific server"),
        LaunchTargetKind.PrivateServer => L.T("Private server"),
        _ => L.T("Joins this player’s server. The player must be in a game and allow joining."),
    };

    [RelayCommand]
    private Task AddFavoriteAsync() => GuardedAsync(async () =>
    {
        if (Target is null) return;
        var entry = await _services.Games.RememberAsync(Target, favorite: true);
        SetTarget(Target, entry.Name);
    });

    // ------------------------------------------------------------ actions

    [RelayCommand]
    private void Launch() => LaunchRows(Selection);

    public void LaunchRows(IReadOnlyList<AccountRow> rows) => LaunchRows(rows, Target);

    private void LaunchRows(IReadOnlyList<AccountRow> rows, LaunchTarget? target)
    {
        if (rows.Count == 0)
        {
            ShowNotice(L.T("No account selected."), L.T("Click an account. Hold Ctrl to select several."));
            return;
        }
        if (TargetInvalid)
        {
            ShowNotice(L.T("The game was not recognized."), TargetHint);
            return;
        }
        var ready = rows.Where(r => r.Account is { HasSession: true, SessionExpired: false }).ToList();
        if (ready.Count < rows.Count)
            ShowNotice(rows.Count == 1 ? L.F($"{rows[0].Title} is not signed in.") : L.F($"{rows.Count - ready.Count} accounts are not signed in and will be skipped."),
                L.T("Click the key in the account’s row to sign in. For several accounts: select them, right-click, Sign in."));
        if (ready.Count == 0) return;
        var open = ready.Where(r => r.CanStop).ToList();
        ready = [.. ready.Except(open)];
        if (open.Count > 0)
            ShowNotice(open.Count == 1 ? L.F($"{open[0].Title} is already running or starting.") : L.F($"{open.Count} accounts are already running or starting."),
                L.T("Click Stop first if you want to switch games."));
        if (ready.Count == 0) return;
        _services.Launcher.Enqueue([.. ready.Select(r => r.Id)], target);
        if (target is not null) _ = GuardedAsync(() => _services.Games.RememberAsync(target, played: true));
    }

    /// <summary>Saves the selected accounts together with the current game. The same name replaces the old profile.</summary>
    public Task SaveProfileAsync(string name) => GuardedAsync(async () =>
    {
        var profile = new LaunchProfile { Name = name, AccountIds = [.. Selection.Select(r => r.Id)], Target = Target is { } t ? t with { DisplayName = TargetText.Trim() } : null };
        _profiles = [.. _profiles.Where(p => !p.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase)).Append(profile).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)];
        await _services.Store.SaveDocumentAsync(DocumentKeys.Profiles, _profiles);
        ShowNotice(L.F($"Profile “{name}” saved."), L.T("Launch it with two clicks through “Profiles”."));
    });

    public Task DeleteProfileAsync(LaunchProfile profile) => GuardedAsync(async () =>
    {
        _profiles = [.. _profiles.Where(p => p.Id != profile.Id)];
        await _services.Store.SaveDocumentAsync(DocumentKeys.Profiles, _profiles);
    });

    public void LaunchProfile(LaunchProfile profile)
    {
        var rows = profile.AccountIds.Where(_rows.ContainsKey).Select(id => _rows[id]).ToList();
        if (rows.Count == 0)
        {
            ShowNotice(L.F($"The profile “{profile.Name}” has no accounts left."), L.T("Delete the profile and save it again with other accounts."));
            return;
        }
        SetTarget(profile.Target, profile.Target?.DisplayName ?? "");
        LaunchRows(rows, profile.Target);
    }

    public Task JoinPlayerAsync(string username) => GuardedAsync(async () =>
    {
        var user = await Task.Run(() => _services.Api.FindUserAsync(username));
        if (user is null)
        {
            ShowNotice(L.F($"The player “{username}” was not found."), L.T("Enter the username, not the display name."));
            return;
        }
        var name = L.F($"Player {user.Name}");
        SetTarget(new LaunchTarget { Kind = LaunchTargetKind.FollowUser, FollowUserId = user.Id, DisplayName = name }, name);
    });

    public Task SignOutAsync(IReadOnlyList<AccountRow> rows) => ForEachAsync(rows.Where(r => r.Account.HasSession), r => _services.Accounts.RemoveSessionAsync(r.Id));

    [RelayCommand]
    private Task ArrangeWindowsAsync() => GuardedAsync(async () =>
    {
        var clients = _services.Launcher.RunningClients.Values.ToList();
        var area = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position).WorkingArea;
        if (await Task.Run(() => WindowArranger.Arrange(clients, area)) == 0) ShowNotice(L.T("No Roblox window is open right now."));
    });

    [RelayCommand]
    private void CancelQueue() => _services.Launcher.CancelQueue();

    public Task StopAsync(IEnumerable<AccountRow> rows) => ForEachAsync(rows.Where(r => r.CanStop), r => Task.Run(() => _services.Launcher.StopAsync(r.Id)));

    /// <summary>One switch for all accounts; the launcher reads it before every rejoin.</summary>
    public bool AutoRejoin
    {
        get => _services.Accounts.Settings.AutoRejoin;
        set
        {
            if (value == AutoRejoin) return;
            _services.Accounts.Settings.AutoRejoin = value;
            OnPropertyChanged();
            _ = GuardedAsync(_services.Accounts.SaveSettingsAsync);
        }
    }

    public Task DeleteAsync(IReadOnlyList<AccountRow> rows) => GuardedAsync(async () =>
    {
        foreach (var row in rows.Where(r => r.CanStop)) await Task.Run(() => _services.Launcher.StopAsync(row.Id));
        await _services.Accounts.DeleteAsync([.. rows.Select(r => r.Id)]);
        ReloadRows();
    });

    /// <summary>Asks Roblox whether the stored logins still work, one after another.</summary>
    public async Task CheckSessionsAsync(IReadOnlyList<AccountRow> rows)
    {
        int ok = 0, expired = 0, failed = 0;
        foreach (var row in rows.Where(r => r.Account.HasSession))
        {
            try
            {
                var session = await _services.Accounts.GetSessionAsync(row.Id, default);
                var user = await Task.Run(() => _services.Api.GetAuthenticatedUserAsync(session));
                await _services.Accounts.UpdateAsync(row.Id, a =>
                {
                    a.SessionExpired = false;
                    a.LastValidatedAt = DateTimeOffset.UtcNow;
                    a.RobloxUserId = user.Id;
                    a.Username = user.Name;
                    a.DisplayName = user.DisplayName;
                });
                ok++;
            }
            catch (RamException e) when (e.Code == ErrorCode.SessionExpired)
            {
                await _services.Accounts.MarkExpiredAsync(row.Id);
                expired++;
            }
            catch (RamException e) when (e.Code is ErrorCode.RateLimited or ErrorCode.NetworkUnavailable)
            {
                ShowNotice(e.Message, e.Hint);
                return;
            }
            catch (RamException) { failed++; }
        }
        ShowNotice(L.F($"Check finished: {ok} signed in, {expired} expired, {failed} could not be checked."));
    }

    [RelayCommand]
    private Task CloseRobloxAsync() => GuardedAsync(async () =>
    {
        ShowGuardState(await Task.Run(() => _services.Guard.CloseBlockingClientsAsync()));
    });

    // ------------------------------------------------------------ messages

    public void ShowNotice(string message, string? hint = null, bool closeRoblox = false)
    {
        Notice = message;
        NoticeHint = hint;
        ShowCloseRoblox = closeRoblox;
    }

    [RelayCommand]
    public void DismissNotice()
    {
        Notice = null;
        NoticeHint = null;
        ShowCloseRoblox = false;
    }

    /// <summary>Runs an action and turns failures into a readable notice.</summary>
    public async Task GuardedAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (RamException e) { ShowNotice(e.Message, e.Hint); }
        catch (Exception e)
        {
            AppLog.Error("action", e);
            ShowNotice(L.T("That did not work."), L.T("Try again. If the error stays, restart the app."));
        }
    }

    private Task ForEachAsync(IEnumerable<AccountRow> rows, Func<AccountRow, Task> action) =>
        GuardedAsync(async () => { foreach (var row in rows.ToList()) await action(row); });
}
