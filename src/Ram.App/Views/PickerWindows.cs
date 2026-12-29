using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Ram.App.Services;
using Ram.Core;

namespace Ram.App.Views;

public sealed partial class GameItem(LaunchTarget target, string name, string detail, string? iconUrl, GameEntry? entry) : ObservableObject
{
    public LaunchTarget Target { get; } = target;
    public string Name { get; } = name;
    public string Detail { get; } = detail;
    public string? IconUrl { get; } = iconUrl;
    public GameEntry? Entry { get; } = entry;

    [ObservableProperty]
    public partial ImageSource? Icon { get; set; }
}

/// <summary>Favourites, recently played games and the Roblox search in one list.</summary>
public sealed class GamesWindow : Window
{
    private readonly AppServices _services;
    private readonly ListBox _list = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent };
    private readonly TextBox _search = new();
    private readonly TextBlock _info;
    private CancellationTokenSource? _searchCancel;

    public GamesWindow(AppServices services)
    {
        _services = services;
        Style = (Style)Application.Current.FindResource("Ram.Window");
        Title = "Spiel auswählen";
        (Width, Height, MinWidth, MinHeight) = (560, 640, 400, 360);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        _info = new TextBlock { Style = (Style)FindResource("Ram.Note"), Margin = new Thickness(0, 8, 0, 8) };
        System.Windows.Automation.AutomationProperties.SetName(_search, "Spiel bei Roblox suchen");
        System.Windows.Automation.AutomationProperties.SetName(_list, "Spiele");

        var choose = new Button { Content = "Auswählen", IsDefault = true };
        choose.SetResourceReference(StyleProperty, "AccentButtonStyle");
        choose.Click += (_, _) => Choose();
        var cancel = new Button { Content = "Abbrechen", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        var remove = new Button { Content = "Aus Liste entfernen" };
        remove.Click += async (_, _) =>
        {
            if (_list.SelectedItem is not GameItem { Entry: { } entry }) return;
            await _services.Games.RemoveAsync(entry);
            ShowSaved();
        };
        _list.SelectionChanged += (_, _) => remove.IsEnabled = _list.SelectedItem is GameItem { Entry: not null };
        remove.IsEnabled = false;

        var buttons = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        right.Children.Add(cancel);
        right.Children.Add(choose);
        DockPanel.SetDock(right, Dock.Right);
        buttons.Children.Add(right);
        remove.HorizontalAlignment = HorizontalAlignment.Left;
        buttons.Children.Add(remove);

        var root = new DockPanel { Margin = new Thickness(24, 20, 24, 20) };
        foreach (var (element, dock) in new (FrameworkElement, Dock)[] { (_search, Dock.Top), (_info, Dock.Top), (buttons, Dock.Bottom) })
        {
            DockPanel.SetDock(element, dock);
            root.Children.Add(element);
        }
        root.Children.Add(_list);
        Content = root;

        _list.ItemTemplate = CreateTemplate();
        _list.MouseDoubleClick += (_, _) => Choose();
        _search.TextChanged += async (_, _) => await SearchAsync();
        Loaded += (_, _) => { ShowSaved(); _search.Focus(); };
        Closed += (_, _) => _searchCancel?.Cancel();
    }

    public GameItem? Chosen { get; private set; }

    private static DataTemplate CreateTemplate()
    {
        var panel = new FrameworkElementFactory(typeof(DockPanel));
        panel.SetValue(MarginProperty, new Thickness(0, 4, 0, 4));
        var image = new FrameworkElementFactory(typeof(Image));
        image.SetValue(WidthProperty, 44.0);
        image.SetValue(HeightProperty, 44.0);
        image.SetValue(MarginProperty, new Thickness(0, 0, 12, 0));
        image.SetBinding(Image.SourceProperty, new Binding(nameof(GameItem.Icon)));
        var text = new FrameworkElementFactory(typeof(StackPanel));
        text.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetBinding(TextBlock.TextProperty, new Binding(nameof(GameItem.Name)));
        name.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        name.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        var detail = new FrameworkElementFactory(typeof(TextBlock));
        detail.SetBinding(TextBlock.TextProperty, new Binding(nameof(GameItem.Detail)));
        detail.SetResourceReference(TextBlock.ForegroundProperty, "Ram.Muted");
        text.AppendChild(name);
        text.AppendChild(detail);
        panel.AppendChild(image);
        panel.AppendChild(text);
        return new DataTemplate { VisualTree = panel };
    }

    private void ShowSaved()
    {
        var favorites = _services.Games.Favorites;
        var recent = _services.Games.Recent.Where(g => !g.IsFavorite).ToList();
        _info.Text = favorites.Count + recent.Count == 0
            ? "Noch keine Spiele gespeichert. Tippe einen Namen, um bei Roblox zu suchen."
            : "Favoriten und zuletzt gespielt. Tippe einen Namen, um bei Roblox zu suchen.";
        Show([.. favorites.Select(g => new GameItem(g.Target, g.Name, "Favorit", g.IconUrl, g)),
              .. recent.Select(g => new GameItem(g.Target, g.Name, $"Zuletzt am {g.LastPlayedAt?.LocalDateTime:dd.MM.yyyy}", g.IconUrl, g))]);
    }

    private async Task SearchAsync()
    {
        _searchCancel?.Cancel();
        var cancel = _searchCancel = new CancellationTokenSource();
        var query = _search.Text.Trim();
        if (query.Length < 2)
        {
            ShowSaved();
            return;
        }
        try
        {
            await Task.Delay(400, cancel.Token);
            _info.Text = "Suche läuft";
            var games = await Task.Run(() => _services.Api.SearchGamesAsync(query, cancel.Token), cancel.Token);
            if (cancel.IsCancellationRequested) return;
            _info.Text = games.Count == 0 ? "Kein Spiel gefunden." : "Suchergebnisse von Roblox";
            Show([.. games.Select(g => new GameItem(new LaunchTarget { Kind = LaunchTargetKind.Place, PlaceId = g.PlaceId }, g.Name, $"{g.Playing:N0} spielen gerade", g.IconUrl, null))]);
        }
        catch (OperationCanceledException) { }
        catch (RamException e) when (!cancel.IsCancellationRequested) { _info.Text = $"{e.Message} {e.Hint}"; }
    }

    private void Show(IReadOnlyList<GameItem> items)
    {
        _list.ItemsSource = items;
        if (items.Count > 0) _list.SelectedIndex = 0;
        foreach (var item in items) _ = LoadIconAsync(item);
    }

    private async Task LoadIconAsync(GameItem item) => item.Icon = await _services.Images.GetAsync(item.IconUrl);

    private void Choose()
    {
        if (_list.SelectedItem is not GameItem item) return;
        Chosen = item;
        DialogResult = true;
    }
}

/// <summary>Public servers of one game.</summary>
public sealed class ServersWindow : Window
{
    private readonly AppServices _services;
    private readonly long _placeId;
    private readonly ListView _list = new();
    private readonly CheckBox _smallest = new() { Content = "Kleinste Server zuerst", IsChecked = true };
    private readonly Button _more = new() { Content = "Mehr laden", IsEnabled = false };
    private readonly TextBlock _info;
    private readonly List<ServerInfo> _servers = [];
    private string? _cursor;

    public ServersWindow(AppServices services, long placeId)
    {
        (_services, _placeId) = (services, placeId);
        Style = (Style)Application.Current.FindResource("Ram.Window");
        Title = "Server auswählen";
        (Width, Height, MinWidth, MinHeight) = (560, 600, 420, 360);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        _info = new TextBlock { Style = (Style)FindResource("Ram.Note"), Margin = new Thickness(0, 6, 0, 10) };

        var grid = new GridView();
        grid.Columns.Add(new GridViewColumn { Header = "Spieler", Width = 110, DisplayMemberBinding = new Binding { Converter = new ServerText(s => $"{s.Playing} von {s.MaxPlayers}") } });
        grid.Columns.Add(new GridViewColumn { Header = "Ping", Width = 90, DisplayMemberBinding = new Binding { Converter = new ServerText(s => s.Ping is { } p ? $"{p} ms" : "Unbekannt") } });
        grid.Columns.Add(new GridViewColumn { Header = "Server-ID", Width = 270, DisplayMemberBinding = new Binding(nameof(ServerInfo.JobId)) });
        _list.View = grid;
        _list.MouseDoubleClick += (_, _) => Choose();

        var choose = new Button { Content = "Auswählen", IsDefault = true, Margin = new Thickness(8, 0, 0, 0) };
        choose.SetResourceReference(StyleProperty, "AccentButtonStyle");
        choose.Click += (_, _) => Choose();
        _more.Click += async (_, _) => await LoadAsync(_cursor);
        _smallest.Click += async (_, _) => { _servers.Clear(); await LoadAsync(null); };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(_more);
        buttons.Children.Add(new Button { Content = "Abbrechen", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) });
        buttons.Children.Add(choose);

        var root = new DockPanel { Margin = new Thickness(24, 20, 24, 20) };
        foreach (var (element, dock) in new (FrameworkElement, Dock)[] { (_smallest, Dock.Top), (_info, Dock.Top), (buttons, Dock.Bottom) })
        {
            DockPanel.SetDock(element, dock);
            root.Children.Add(element);
        }
        root.Children.Add(_list);
        Content = root;
        Loaded += async (_, _) => await LoadAsync(null);
    }

    public ServerInfo? Chosen { get; private set; }

    private async Task LoadAsync(string? cursor)
    {
        _more.IsEnabled = _smallest.IsEnabled = false;
        _info.Text = "Server werden geladen";
        try
        {
            var smallest = _smallest.IsChecked == true;
            var page = await Task.Run(() => _services.Api.GetServersAsync(_placeId, smallest, cursor));
            _servers.AddRange(page.Servers);
            _cursor = page.NextCursor;
            _list.ItemsSource = _servers.ToList();
            _info.Text = _servers.Count == 0 ? "Gerade gibt es keine öffentlichen Server." : $"{_servers.Count} Server. Roblox erlaubt nur wenige Abfragen pro Minute.";
        }
        catch (RamException e) { _info.Text = $"{e.Message} {e.Hint}"; }
        finally
        {
            _smallest.IsEnabled = true;
            _more.IsEnabled = _cursor is not null;
        }
    }

    private void Choose()
    {
        if (_list.SelectedItem is not ServerInfo server) return;
        Chosen = server;
        DialogResult = true;
    }

    private sealed class ServerText(Func<ServerInfo, string> format) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => value is ServerInfo s ? format(s) : "";
        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
    }
}
