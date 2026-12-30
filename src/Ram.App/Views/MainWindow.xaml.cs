using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using Ram.App.Services;
using Ram.App.ViewModels;
using Ram.Core;

namespace Ram.App.Views;

public partial class MainWindow : Window
{
    private const string RowFormat = "RamAccounts";
    private readonly MainViewModel _vm;
    private readonly Func<Task> _exit;
    private readonly System.Windows.Forms.NotifyIcon _tray;
    private Point _dragStart;
    private bool _exiting;
    private AccountGroup? _menuGroup;

    public MainWindow(MainViewModel viewModel, Func<Task> exit)
    {
        InitializeComponent();
        DataContext = _vm = viewModel;
        _exit = exit;
        _tray = CreateTrayIcon();
        PreviewKeyDown += OnWindowKeyDown;
    }

    private AppServices Services => _vm.Services;
    private AppSettings Settings => Services.Accounts.Settings;
    private List<AccountRow> Selected => [.. AccountList.SelectedItems.Cast<AccountRow>()];

    public void ApplySettings()
    {
        Width = Math.Clamp(Settings.WindowWidth, MinWidth, SystemParameters.VirtualScreenWidth);
        Height = Math.Clamp(Settings.WindowHeight, MinHeight, SystemParameters.VirtualScreenHeight);
    }

    // ------------------------------------------------------------ tray and closing

    private System.Windows.Forms.NotifyIcon CreateTrayIcon()
    {
        var icon = new System.Windows.Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
            Text = "Roblox Account Manager",
            ContextMenuStrip = new System.Windows.Forms.ContextMenuStrip(),
        };
        FillTrayMenu(icon);
        L.Changed += () => FillTrayMenu(icon);
        icon.DoubleClick += (_, _) => ShowFromTray();
        return icon;
    }

private void FillTrayMenu(System.Windows.Forms.NotifyIcon icon)
    {
        var items = icon.ContextMenuStrip!.Items;
        items.Clear();
        items.Add(L.T("Open"), null, (_, _) => ShowFromTray());
        items.Add(L.T("Exit"), null, (_, _) => _ = ExitAsync());
    }

    public void StartInTray() => _tray.Visible = true;

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting)
        {
            e.Cancel = true;
            // Auto-rejoin needs the app, so closing the window keeps it in the tray if wanted.
            if (Settings.MinimizeToTray)
            {
                Hide();
                if (!_tray.Visible)
                {
                    _tray.Visible = true;
                    _tray.ShowBalloonTip(4000, L.T("Still running"), L.T("Auto-rejoin stays active. You can exit the app through this icon."), System.Windows.Forms.ToolTipIcon.None);
                }
            }
            else _ = ExitAsync();
        }
        base.OnClosing(e);
    }

    private async Task ExitAsync()
    {
        if (_exiting) return;
        _exiting = true;
        if (WindowState == WindowState.Normal && IsLoaded) (Settings.WindowWidth, Settings.WindowHeight) = (ActualWidth, ActualHeight);
        await _vm.GuardedAsync(Services.Accounts.SaveSettingsAsync);
        _tray.Visible = false;
        _tray.Dispose();
        Close();
        await _exit();
    }

    // ------------------------------------------------------------ keyboard and selection

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter: _vm.LaunchRows(Selected); break;
            case Key.Delete: OnDelete(sender, e); break;
            case Key.F2: OnEdit(sender, e); break;
            default: return;
        }
        e.Handled = true;
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => _vm.Selection = Selected;

    private void OnTargetFocus(object sender, KeyboardFocusChangedEventArgs e) => TargetBox.SelectAll();

    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && VisualHelper.FindParent<System.Windows.Controls.Primitives.ButtonBase>(e.OriginalSource as DependencyObject) is null
            && VisualHelper.FindParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is AccountRow row)
            _vm.LaunchRows([row]);
    }

    private void OnRowButton(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not AccountRow row) return;
        if (row.CanStop) _ = _vm.StopAsync([row]);
        else if (row.NeedsLogin) SignIn([row]);
        else _vm.LaunchRows([row]);
    }

    // ------------------------------------------------------------ row menu

    private void OnRowMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var rows = Selected;
        if (rows.Count == 0)
        {
            e.Handled = true;
            return;
        }
        var single = rows.Count == 1;
        StopItem.IsEnabled = rows.Any(r => r.CanStop);
        SignOutItem.IsEnabled = rows.Any(r => r.Account.HasSession);
        BrowserItem.IsEnabled = single && rows[0].Account.HasSession;
        CopyNameItem.IsEnabled = EditItem.IsEnabled = single;
        CopyPasswordItem.IsEnabled = single && rows[0].Account.HasPassword;

        GroupMenu.Items.Clear();
        var none = new MenuItem { Header = L.T("No group") };
        none.Click += (_, _) => _ = _vm.MoveToGroupAsync(rows, null);
        GroupMenu.Items.Add(none);
        foreach (var group in _vm.Groups)
        {
            var item = new MenuItem { Header = group.Name.Replace("_", "__") };
            item.Click += (_, _) => _ = _vm.MoveToGroupAsync(rows, group.Id);
            GroupMenu.Items.Add(item);
        }
        GroupMenu.Items.Add(new Separator());
        var create = new MenuItem { Header = L.T("New group") };
        create.Click += (_, _) => _ = CreateGroupAsync(rows);
        GroupMenu.Items.Add(create);
    }

    private void OnLaunchRows(object sender, RoutedEventArgs e) => _vm.LaunchRows(Selected);
    private void OnStopRows(object sender, RoutedEventArgs e) => _ = _vm.StopAsync(Selected);
    private void OnCheckSessions(object sender, RoutedEventArgs e) => _ = _vm.GuardedAsync(() => _vm.CheckSessionsAsync(Selected));

    private void OnSignOut(object sender, RoutedEventArgs e)
    {
        var rows = Selected;
        if (MessageDialog.Confirm(this, rows.Count == 1 ? L.F($"Sign out “{rows[0].Title}”?") : L.F($"Sign out {rows.Count} accounts?"),
            L.T("The app forgets the sign-in. Saved credentials stay, but you have to sign in again before launching."), L.T("Sign out")))
            _ = _vm.SignOutAsync(rows);
    }

    private void OnSignIn(object sender, RoutedEventArgs e) => SignIn(Selected);

    /// <summary>One window after the other: the user signs in to each account personally.</summary>
    private void SignIn(IReadOnlyList<AccountRow> rows)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            var window = BrowserWindow.ForLogin(Services, rows[i].Account, i + 1, rows.Count);
            window.Owner = this;
            window.ShowDialog();
            if (window.StopSeries) break;
        }
        _vm.ReloadRows();
    }

    private void OnOpenBrowser(object sender, RoutedEventArgs e)
    {
        if (Selected is [var row])
            _ = _vm.GuardedAsync(async () =>
            {
                var session = await Services.Accounts.GetSessionAsync(row.Id, default);
                BrowserWindow.ForSession(Services, row.Account, session).Show();
            });
    }

    private void OnCopyName(object sender, RoutedEventArgs e)
    {
        if (Selected is [var row]) Clipboard.SetDataObject(row.Account.Username, true);
    }

    private void OnCopyPassword(object sender, RoutedEventArgs e)
    {
        if (Selected is [var row])
            _ = _vm.GuardedAsync(async () =>
            {
                SecretClipboard.Copy((await Services.Store.GetSecretsAsync(row.Id)).Password);
                _vm.ShowNotice(L.T("Password copied."), L.T("It will be removed from the clipboard in 30 seconds."));
            });
    }

    private void OnEdit(object sender, RoutedEventArgs e)
    {
        if (Selected is [var row])
            _ = _vm.GuardedAsync(async () =>
            {
                var secrets = await Services.Store.GetSecretsAsync(row.Id);
                new EditWindow(_vm, row.Account.Clone(), secrets, isNew: false) { Owner = this }.ShowDialog();
            });
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        var rows = Selected;
        if (rows.Count == 0) return;
        var what = rows.Count == 1 ? L.F($"Delete “{rows[0].Title}”?") : L.F($"Delete {rows.Count} accounts?");
        if (MessageDialog.Confirm(this, what, L.T("The saved credentials are removed from the app. The Roblox account itself stays."), L.T("Delete")))
            _ = _vm.DeleteAsync(rows);
    }

    // ------------------------------------------------------------ adding and importing

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        switch (AddAccountDialog.Ask(this))
        {
            case AddAccountChoice.SignIn:
                var window = BrowserWindow.ForNewAccount(Services);
                window.Owner = this;
                window.ShowDialog();
                _vm.ReloadRows();
                break;
            case AddAccountChoice.Manual:
                new EditWindow(_vm, new Account(), new AccountSecrets(), isNew: true) { Owner = this }.ShowDialog();
                break;
        }
    }

    private void OnImport(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = $"{L.T("CSV files")}|*.csv;*.txt|{L.T("All files")}|*.*", Title = L.T("Choose a CSV file") };
        if (dialog.ShowDialog(this) == true) StartImport(dialog.FileName);
    }

    private void StartImport(string file) => _ = _vm.GuardedAsync(async () =>
    {
        var document = await Services.Importer.ReadAsync(file);
        new ImportWindow(_vm, document, Path.GetFileName(file)) { Owner = this }.ShowDialog();
    });

    protected override void OnDragEnter(DragEventArgs e) => UpdateDropHint(e);
    protected override void OnDragOver(DragEventArgs e) => UpdateDropHint(e);
    protected override void OnDragLeave(DragEventArgs e) => DropHint.Visibility = Visibility.Collapsed;

    private void UpdateDropHint(DragEventArgs e)
    {
        if (e.Data.GetDataPresent(RowFormat)) return;
        var isFile = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = isFile ? DragDropEffects.Copy : DragDropEffects.None;
        DropHint.Visibility = isFile ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    protected override void OnDrop(DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
        {
            if (files.Length > 1) _vm.ShowNotice(L.T("Only the first file is imported."), L.T("Drop the other files afterwards, one at a time."));
            // Let Explorer finish the drag operation before a dialog opens.
            Dispatcher.BeginInvoke(() => StartImport(files[0]));
        }
    }

    // ------------------------------------------------------------ drag accounts to a group

    private void OnListMouseDown(object sender, MouseButtonEventArgs e) => _dragStart = e.GetPosition(null);

    private void OnListMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || VisualHelper.FindParent<ListBoxItem>(e.OriginalSource as DependencyObject) is null) return;
        var moved = e.GetPosition(null) - _dragStart;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance * 2 && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance * 2) return;
        if (Selected is { Count: > 0 } rows) DragDrop.DoDragDrop(AccountList, new DataObject(RowFormat, rows), DragDropEffects.Move);
    }

    private void OnDragOverFilter(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(RowFormat)) return;
        e.Effects = ((FrameworkElement)sender).DataContext is FilterItem { Kind: FilterKind.Group or FilterKind.All } ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDropOnFilter(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(RowFormat) is not List<AccountRow> rows || ((FrameworkElement)sender).DataContext is not FilterItem { Kind: FilterKind.Group or FilterKind.All } filter) return;
        _ = _vm.MoveToGroupAsync(rows, filter.Group?.Id);
        e.Handled = true;
    }

    // ------------------------------------------------------------ groups

    private void OnFilterMenuOpening(object sender, ContextMenuEventArgs e)
    {
        _menuGroup = VisualHelper.FindParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is FilterItem { Group: { } group } ? group : null;
        if (_menuGroup is null) e.Handled = true;
    }

    private void OnNewGroup(object sender, RoutedEventArgs e) => _ = CreateGroupAsync([]);

    private Task CreateGroupAsync(IReadOnlyList<AccountRow> rows) => _vm.GuardedAsync(async () =>
    {
        if (PromptDialog.Ask(this, L.T("New group"), L.T("Group name"), "", L.T("Create")) is not { } name) return;
        if (await _vm.AddGroupAsync(name) is { } group && rows.Count > 0) await _vm.MoveToGroupAsync(rows, group.Id);
    });

    private void OnRenameGroup(object sender, RoutedEventArgs e)
    {
        if (_menuGroup is { } group && PromptDialog.Ask(this, L.T("Rename group"), L.T("New name"), group.Name, L.T("Rename")) is { } name)
            _ = _vm.GuardedAsync(() => _vm.RenameGroupAsync(group, name));
    }

    private void OnDeleteGroup(object sender, RoutedEventArgs e)
    {
        if (_menuGroup is { } group &&
            MessageDialog.Confirm(this, L.F($"Delete the group “{group.Name}”?"), L.T("The accounts in it stay."), L.T("Delete")))
            _ = _vm.GuardedAsync(() => _vm.DeleteGroupAsync(group));
    }

    // ------------------------------------------------------------ games and settings

    private void OnGames(object sender, RoutedEventArgs e)
    {
        var window = new GamesWindow(Services) { Owner = this };
        if (window.ShowDialog() == true && window.Chosen is { } game) _vm.SetTarget(game.Target, game.Name);
    }

    // Links run their click inside the accessibility call, so dialogs and menus open afterwards. Otherwise screen readers would hang.
    private void OnJoinPlayer(object sender, RoutedEventArgs e) => Dispatcher.BeginInvoke(AskForPlayer);
    private void OnProfiles(object sender, RoutedEventArgs e) => Dispatcher.BeginInvoke(ShowProfiles);

    private void AskForPlayer()
    {
        if (PromptDialog.Ask(this, L.T("Join player"), L.T("Username of the player"), "", L.T("Use")) is { } name) _ = _vm.JoinPlayerAsync(name);
    }

    private void ShowProfiles()
    {
        var menu = new ContextMenu { PlacementTarget = ProfilesLink, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
        foreach (var profile in _vm.Profiles)
        {
            var name = profile.Name.Replace("_", "__");
            var item = new MenuItem { Header = L.F($"Launch {name}"), InputGestureText = profile.AccountIds.Count == 1 ? L.T("1 account") : L.F($"{profile.AccountIds.Count} accounts") };
            item.Click += (_, _) => _vm.LaunchProfile(profile);
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        var save = new MenuItem { Header = L.T("Save selection as profile"), IsEnabled = _vm.Selection.Count > 0 && !_vm.TargetInvalid };
        save.Click += (_, _) =>
        {
            if (PromptDialog.Ask(this, L.T("Save profile"), L.T("Name for the selected accounts and the game"), "", L.T("Save")) is { } name) _ = _vm.SaveProfileAsync(name);
        };
        menu.Items.Add(save);
        if (_vm.Profiles.Count > 0)
        {
            var delete = new MenuItem { Header = L.T("Delete profile") };
            foreach (var profile in _vm.Profiles)
            {
                var item = new MenuItem { Header = profile.Name.Replace("_", "__") };
                item.Click += (_, _) => _ = _vm.DeleteProfileAsync(profile);
                delete.Items.Add(item);
            }
            menu.Items.Add(delete);
        }
        menu.IsOpen = true;
    }

    private void OnServers(object sender, RoutedEventArgs e)
    {
        if (_vm.Target is not { PlaceId: > 0 } target)
        {
            _vm.ShowNotice(L.T("No game chosen."), L.T("Enter a place ID first or choose a game."));
            return;
        }
        var window = new ServersWindow(Services, target.PlaceId) { Owner = this };
        if (window.ShowDialog() == true && window.Chosen is { } server)
            _vm.SetTarget(new LaunchTarget { Kind = LaunchTargetKind.Server, PlaceId = target.PlaceId, JobId = server.JobId }, $"{target.PlaceId} {server.JobId}");
    }

    private void OnSettings(object sender, RoutedEventArgs e)
    {
        new SettingsWindow(_vm) { Owner = this }.ShowDialog();
        _vm.ReloadRows();
    }
}
