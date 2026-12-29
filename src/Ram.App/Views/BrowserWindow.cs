using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Ram.App.Services;
using Ram.Core;

namespace Ram.App.Views;

/// <summary>
/// Shows the official Roblox website. Every window uses its own private profile, so accounts never mix
/// and nothing stays on disk. Only roblox.com pages can be opened here.
/// </summary>
public sealed class BrowserWindow : Window
{
    private readonly AppServices _services;
    private readonly Account? _account;
    private readonly RobloxSession? _session;
    private readonly WebView2 _web = new();
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly string _profile = "p" + Guid.NewGuid().ToString("N");
    private string? _rejectedCookie;
    private bool _checking;
    private bool _finished;

    private BrowserWindow(AppServices services, Account? account, RobloxSession? session, string title, string status, bool inSeries)
    {
        (_services, _account, _session) = (services, account, session);
        Style = (Style)Application.Current.FindResource("Ram.Window");
        Title = title;
        Width = session is null ? 560 : 1100;
        Height = 780;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _status.Text = status;
        var bar = new DockPanel { Margin = new Thickness(16, 10, 16, 10) };
        DockPanel.SetDock(_buttons, Dock.Right);
        bar.Children.Add(_buttons);
        bar.Children.Add(_status);
        if (inSeries)
        {
            AddButton("Überspringen", Close);
            AddButton("Alle abbrechen", () => { StopSeries = true; Close(); });
        }
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(_web);
        Content = root;

        Loaded += async (_, _) => await StartAsync();
        _timer.Tick += async (_, _) => await CheckLoginAsync();
    }

    public bool StopSeries { get; private set; }

    public static BrowserWindow ForNewAccount(AppServices services) =>
        new(services, null, null, "Bei Roblox anmelden", "Melde dich an. Der Account wird danach automatisch hinzugefügt.", false);

    public static BrowserWindow ForLogin(AppServices services, Account account, int number, int total) =>
        new(services, account, null, total > 1 ? $"Anmelden: {account.Username} ({number} von {total})" : $"Anmelden: {account.Username}",
            account.HasPassword ? "Gespeicherte Daten werden eingetragen. Prüfe sie und klicke selbst auf „Anmelden“." : "Für diesen Account ist kein Passwort gespeichert. Bitte selbst eintragen.", total > 1);

    public static BrowserWindow ForSession(AppServices services, Account account, RobloxSession session) =>
        new(services, account, session, $"Roblox: {account.Username}", "Du bist hier mit diesem Account angemeldet.", false);

    private async Task StartAsync()
    {
        try
        {
            var options = new CoreWebView2EnvironmentOptions { IsCustomCrashReportingEnabled = true };
            var environment = await CoreWebView2Environment.CreateAsync(null, AppPaths.BrowserFolder, options);
            var controller = environment.CreateCoreWebView2ControllerOptions();
            controller.ProfileName = _profile;
            controller.IsInPrivateModeEnabled = true;
            await _web.EnsureCoreWebView2Async(environment, controller);

            var core = _web.CoreWebView2;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.NavigationStarting += (_, e) =>
            {
                if (!IsRobloxPage(e.Uri)) e.Cancel = true;
            };
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (IsRobloxPage(e.Uri)) core.Navigate(e.Uri);
            };
            // Starting a game here would bypass the launch queue and the guard.
            core.LaunchingExternalUriScheme += (_, e) =>
            {
                e.Cancel = true;
                _status.Text = "Starte Spiele bitte über das Hauptfenster, damit der Mehrfachstart stabil bleibt.";
            };
            core.ProcessFailed += (_, _) => _status.Text = "Die Seite ist abgestürzt. Schließe dieses Fenster und öffne es erneut.";
            core.NavigationCompleted += async (_, e) => await OnPageLoadedAsync(e);

            if (_session is not null)
            {
                SetSessionCookie(_session.Cookie);
                core.Navigate(_services.Config.HomeUrlPattern);
            }
            else
            {
                core.Navigate(_services.Config.LoginUrl);
                _timer.Start();
            }
        }
        catch (WebView2RuntimeNotFoundException)
        {
            _status.Text = "Die Browser-Komponente „Microsoft Edge WebView2“ fehlt. Installiere sie von microsoft.com und versuche es erneut.";
        }
        catch (Exception e) when (!_finished)
        {
            AppLog.Error("browser", e);
            _status.Text = "Das Browserfenster konnte nicht starten. Schließe es und versuche es noch einmal.";
        }
    }

    private void SetSessionCookie(string value)
    {
        var manager = _web.CoreWebView2.CookieManager;
        var cookie = manager.CreateCookie(_services.Config.SessionCookieName, value, ".roblox.com", "/");
        cookie.IsHttpOnly = true;
        cookie.IsSecure = true;
        manager.AddOrUpdateCookie(cookie);
    }

    private bool IsRobloxPage(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == "about" || uri.Scheme == Uri.UriSchemeHttps && (uri.Host == "roblox.com" || uri.Host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase)));

    private async Task OnPageLoadedAsync(CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess && e.WebErrorStatus is not CoreWebView2WebErrorStatus.OperationCanceled and not CoreWebView2WebErrorStatus.ConnectionAborted)
        {
            _status.Text = "Die Roblox-Seite ist nicht erreichbar. Prüfe deine Internetverbindung.";
            return;
        }
        if (_session is not null || _account is null) return;
        if (!Uri.TryCreate(_web.CoreWebView2.Source, UriKind.Absolute, out var page) || page.Host != "www.roblox.com" ||
            !page.AbsolutePath.TrimEnd('/').EndsWith("/login", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var secrets = await _services.Store.GetSecretsAsync(_account.Id);
            await _web.CoreWebView2.ExecuteScriptAsync(BuildFillScript(_account.Username, secrets.Password));
        }
        catch (Exception x) when (x is RamException or InvalidOperationException or ObjectDisposedException)
        {
            _status.Text = "Die Daten konnten nicht eingetragen werden. Bitte gib sie selbst ein.";
        }
    }

    /// <summary>Fills the two fields like typing would. The user presses the login button.</summary>
    private string BuildFillScript(string username, string password)
    {
        static string Js(string s) => JsonSerializer.Serialize(s);
        return $$"""
            (() => {
              const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
              const fill = (selector, value) => {
                const field = document.querySelector(selector);
                if (!field || field.value || !value) return !!field;
                set.call(field, value);
                field.dispatchEvent(new Event('input', { bubbles: true }));
                return true;
              };
              let tries = 0;
              const run = () => {
                const done = fill({{Js(_services.Config.LoginUsernameSelector)}}, {{Js(username)}}) & fill({{Js(_services.Config.LoginPasswordSelector)}}, {{Js(password)}});
                if (!done && ++tries < 40) setTimeout(run, 250);
              };
              run();
            })();
            """;
    }

    private async Task<string?> ReadCookieAsync()
    {
        var cookies = await _web.CoreWebView2.CookieManager.GetCookiesAsync("https://www.roblox.com/");
        return cookies.FirstOrDefault(c => c.Name == _services.Config.SessionCookieName)?.Value;
    }

    private async Task CheckLoginAsync()
    {
        if (_checking || _finished) return;
        _checking = true;
        try
        {
            var cookie = await ReadCookieAsync();
            if (string.IsNullOrEmpty(cookie) || cookie == _rejectedCookie) return;

            var renewed = cookie;
            var probe = new RobloxSession(Guid.Empty, cookie, c => { renewed = c; return Task.CompletedTask; });
            var user = await Task.Run(() => _services.Api.GetAuthenticatedUserAsync(probe));
            _timer.Stop();

            if (_account is not null && _account.RobloxUserId != user.Id && !user.Name.Equals(_account.Username, StringComparison.OrdinalIgnoreCase))
            {
                AskAboutOtherUser(renewed, user);
                return;
            }
            await SaveAsync(renewed, user);
        }
        catch (RamException e) when (e.Code == ErrorCode.SessionExpired)
        {
            // Not fully signed in yet, for example while the second step is open.
        }
        catch (RamException e) { _status.Text = $"{e.Message} {e.Hint}"; }
        catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { } // Window is closing.
        finally { _checking = false; }
    }

    private void AskAboutOtherUser(string cookie, RobloxUser user)
    {
        _status.Text = $"Du hast dich als „{user.Name}“ angemeldet, erwartet war „{_account!.Username}“.";
        _buttons.Children.Clear();
        AddButton("Nochmal anmelden", () =>
        {
            _rejectedCookie = cookie;
            _buttons.Children.Clear();
            _status.Text = $"Melde dich als „{_account.Username}“ an.";
            _web.CoreWebView2.CookieManager.DeleteAllCookies();
            _web.CoreWebView2.Navigate(_services.Config.LoginUrl);
            _timer.Start();
        });
        AddButton("Trotzdem übernehmen", async () => await SaveAsync(cookie, user));
    }

    private async Task SaveAsync(string cookie, RobloxUser user)
    {
        try
        {
            var accounts = _services.Accounts;
            var same = accounts.All.FirstOrDefault(a => a.RobloxUserId == user.Id || a.Username.Equals(user.Name, StringComparison.OrdinalIgnoreCase));
            var id = _account?.Id ?? same?.Id;
            if (id is null)
            {
                var created = new Account { Username = user.Name };
                await accounts.AddAsync([(created, new AccountSecrets())]);
                id = created.Id;
            }
            await accounts.SetSessionAsync(id.Value, cookie, user);
            _finished = true;
            Close();
        }
        catch (RamException e) { _status.Text = $"{e.Message} {e.Hint}"; }
    }

    private void AddButton(string text, Action action)
    {
        var button = new Button { Content = text, Margin = new Thickness(8, 0, 0, 0) };
        button.Click += (_, _) => action();
        _buttons.Children.Add(button);
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        _timer.Stop();
        if (_session is null || _finished || _web.CoreWebView2 is null) return;

        // Roblox may have renewed the login while browsing: keep the newest value.
        e.Cancel = true;
        _finished = true;
        try
        {
            if (await ReadCookieAsync() is { Length: > 0 } cookie) await _session.RenewAsync(cookie);
        }
        catch (Exception x) { AppLog.Error("browser-close", x); }
        _ = Dispatcher.BeginInvoke(Close);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        try { _web.Dispose(); }
        catch (Exception x) when (x is InvalidOperationException or IOException) { AppLog.Error("browser-dispose", x); }
    }
}
