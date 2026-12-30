using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Ram.App.Services;
using Ram.App.ViewModels;
using Ram.Core;

namespace Ram.App.Views;

public partial class SettingsWindow : Window
{
    private const int MinPasswordLength = 8;
    private static string BackupFilter => $"{L.T("Backup")}|*.rambackup";
    private readonly MainViewModel _vm;

    public SettingsWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _vm = viewModel;
        LanguageBox.SelectedItem = LanguageBox.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == L.Language);
        LanguageBox.SelectionChanged += (_, _) =>
        {
            AppLanguage.Set((string)((ComboBoxItem)LanguageBox.SelectedItem).Tag);
            DelayText.Text = FormatDelay(DelaySlider.Value);
            MemoryText.Text = FormatMemory(MemorySlider.Value);
            FpsText.Text = FormatFps(FpsSlider.Value);
            Message.Text = "";
            ShowPasswordState();
        };
        ThemeBox.SelectedItem = ThemeBox.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == Settings.Theme);
        ThemeBox.SelectionChanged += (_, _) =>
        {
            Settings.Theme = (string)((ComboBoxItem)ThemeBox.SelectedItem).Tag;
            ThemeManager.Apply(Settings.Theme);
        };
        TrayBox.IsChecked = Settings.MinimizeToTray;
        AutostartBox.IsChecked = Settings.StartWithWindows;
        StorageBox.IsChecked = Settings.ProtectSharedStorage;
        DelaySlider.Value = Settings.LaunchDelaySeconds;
        AttemptsBox.ItemsSource = new[] { 1, 3, 5, 10, 20 };
        AttemptsBox.SelectedItem = Settings.RejoinMaxAttempts;
        MemoryBox.IsChecked = Settings.LimitMemory;
        MemorySlider.Value = Settings.MemoryLimitMb;
        FpsBox.IsChecked = Settings.LimitFps;
        FpsSlider.Value = Settings.FpsLimit;
        ShowPasswordState();
    }

    private AppSettings Settings => _vm.Services.Accounts.Settings;
    private IAccountStore Store => _vm.Services.Store;

    private void OnDelayChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (DelayText is not null) DelayText.Text = FormatDelay(e.NewValue);
    }

    private void OnMemoryChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (MemoryText is not null) MemoryText.Text = FormatMemory(e.NewValue);
    }

    private void OnFpsChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (FpsText is not null) FpsText.Text = FormatFps(e.NewValue);
    }

    private static string FormatDelay(double seconds) => L.F($"{seconds:0} seconds");
    private static string FormatMemory(double megabytes) => $"{megabytes:0} MB";
    private static string FormatFps(double fps) => $"{fps:0} FPS";

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        Settings.MinimizeToTray = TrayBox.IsChecked == true;
        Settings.StartWithWindows = AutostartBox.IsChecked == true;
        Settings.ProtectSharedStorage = StorageBox.IsChecked == true;
        Settings.LaunchDelaySeconds = (int)DelaySlider.Value;
        Settings.RejoinMaxAttempts = AttemptsBox.SelectedItem as int? ?? Settings.RejoinMaxAttempts;
        Settings.LimitMemory = MemoryBox.IsChecked == true;
        Settings.MemoryLimitMb = (int)MemorySlider.Value;
        Settings.LimitFps = FpsBox.IsChecked == true;
        Settings.FpsLimit = (int)FpsSlider.Value;
        _ = _vm.GuardedAsync(async () =>
        {
            Autostart.Set(Settings.StartWithWindows);
            await _vm.Services.Accounts.SaveSettingsAsync();
            await _vm.Services.ApplyFpsLimitAsync();
        });
    }

    private void ShowPasswordState()
    {
        var has = Store.HasMasterPassword;
        PasswordInfo.Text = has
            ? L.T("The app asks for your master password when it starts.")
            : L.T("Your data is encrypted and can only be read with your Windows account. A master password also protects it when someone gets to your unlocked PC. If you forget it, the data is lost.");
        CurrentPanel.Visibility = RemoveButton.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        SetButton.Content = has ? L.T("Change master password") : L.T("Set master password");
        CurrentBox.Clear();
        NewBox.Clear();
        RepeatBox.Clear();
    }

    private async void OnSetPassword(object sender, RoutedEventArgs e)
    {
        if (NewBox.Password.Length < MinPasswordLength) { Message.Text = L.F($"The master password needs at least {MinPasswordLength} characters."); return; }
        if (NewBox.Password != RepeatBox.Password) { Message.Text = L.T("The two new passwords are different."); return; }
        await RunAsync(async () =>
        {
            await Store.ChangeMasterPasswordAsync(Store.HasMasterPassword ? CurrentBox.Password : null, NewBox.Password);
            return L.T("Master password saved.");
        });
    }

    private async void OnRemovePassword(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        await Store.ChangeMasterPasswordAsync(CurrentBox.Password, null);
        return L.T("Master password removed.");
    });

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (BackupBox.Password.Length < MinPasswordLength) { Message.Text = L.F($"The backup password needs at least {MinPasswordLength} characters."); return; }
        var dialog = new SaveFileDialog { Filter = BackupFilter, FileName = $"Roblox-Accounts {DateTime.Today:yyyy-MM-dd}.rambackup" };
        if (dialog.ShowDialog(this) != true) return;
        await RunAsync(async () =>
        {
            await Store.ExportBackupAsync(dialog.FileName, BackupBox.Password);
            BackupBox.Clear();
            return L.T("Backup created. Keep the password safe.");
        });
    }

    private async void OnImportBackup(object sender, RoutedEventArgs e)
    {
        if (BackupBox.Password.Length == 0) { Message.Text = L.T("Enter the password of the backup file first."); return; }
        var dialog = new OpenFileDialog { Filter = BackupFilter };
        if (dialog.ShowDialog(this) != true) return;
        await RunAsync(async () =>
        {
            var count = await Store.ImportBackupAsync(dialog.FileName, BackupBox.Password);
            BackupBox.Clear();
            await _vm.LoadAsync();
            return count == 0 ? L.T("All accounts of the backup were already saved.") : L.F($"{count} accounts added.");
        });
    }

    private async Task RunAsync(Func<Task<string>> action)
    {
        IsEnabled = false;
        try
        {
            Message.Text = await action();
            ShowPasswordState();
        }
        catch (RamException e) { Message.Text = $"{e.Message} {e.Hint}"; }
        catch (Exception e)
        {
            AppLog.Error("settings", e);
            Message.Text = L.T("That did not work. Please try again.");
        }
        finally { IsEnabled = true; }
    }
}
