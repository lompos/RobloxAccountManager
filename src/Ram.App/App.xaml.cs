using System.Windows;
using System.Windows.Threading;
using Ram.App.Services;
using Ram.App.ViewModels;
using Ram.App.Views;
using Ram.Core;

namespace Ram.App;

public partial class App : Application
{
    private readonly SingleInstance _instance;
    private AppServices? _services;
    private MainWindow? _main;

    public App(SingleInstance instance) => _instance = instance;

    public App() => throw new NotSupportedException("Start through Program.Main.");

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;
        TaskScheduler.UnobservedTaskException += (_, a) => { AppLog.Error("task", a.Exception); a.SetObserved(); };
        AppDomain.CurrentDomain.UnhandledException += (_, a) => { if (a.ExceptionObject is Exception x) AppLog.Error("fatal", x); };
        AppLanguage.Load();
        ThemeManager.Apply("System");

        try
        {
            _services = new AppServices();
            await _services.Store.OpenAsync();
            if (_services.Store.State == VaultState.Locked && !AskForPassword())
            {
                await ExitAsync();
                return;
            }
            var viewModel = new MainViewModel(_services);
            _main = new MainWindow(viewModel, ExitAsync);
            await viewModel.LoadAsync();
            ThemeManager.Apply(_services.Accounts.Settings.Theme);
            _main.ApplySettings();
            if (!e.Args.Contains("--minimized")) _main.Show();
            else _main.StartInTray();
            _instance.OnShowRequested(() => Dispatcher.BeginInvoke(_main.ShowFromTray));
        }
        catch (RamException x)
        {
            AppLog.Error("startup", x);
            MessageDialog.Show(null, x.Message, x.Hint);
            await ExitAsync();
        }
        catch (Exception x)
        {
            AppLog.Error("startup", x);
            MessageDialog.Show(null, L.T("The app could not start."), L.F($"Your data was not changed. Details are in {AppPaths.LogFile}."));
            await ExitAsync();
        }
    }

    private bool AskForPassword() => new UnlockWindow(_services!.Store).ShowDialog() == true;

    private async Task ExitAsync()
    {
        try
        {
            if (_services is not null) await Task.Run(async () => await _services.DisposeAsync());
        }
        catch (Exception e) { AppLog.Error("exit", e); }
        Shutdown();
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Error("ui", e.Exception);
        e.Handled = true;
        (_main?.DataContext as MainViewModel)?.ShowNotice(L.T("Unexpected error."), L.T("Your accounts are saved. If something does not respond, restart the app."));
    }
}
