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
    private const string BackupFilter = "Sicherung|*.rambackup";
    private readonly MainViewModel _vm;

    public SettingsWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _vm = viewModel;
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
        ShowPasswordState();
    }

    private AppSettings Settings => _vm.Services.Accounts.Settings;
    private IAccountStore Store => _vm.Services.Store;

    private void OnDelayChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (DelayText is not null) DelayText.Text = $"{e.NewValue:0} Sekunden";
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        Settings.MinimizeToTray = TrayBox.IsChecked == true;
        Settings.StartWithWindows = AutostartBox.IsChecked == true;
        Settings.ProtectSharedStorage = StorageBox.IsChecked == true;
        Settings.LaunchDelaySeconds = (int)DelaySlider.Value;
        Settings.RejoinMaxAttempts = AttemptsBox.SelectedItem as int? ?? Settings.RejoinMaxAttempts;
        _ = _vm.GuardedAsync(async () =>
        {
            Autostart.Set(Settings.StartWithWindows);
            await _vm.Services.Accounts.SaveSettingsAsync();
        });
    }

    private void ShowPasswordState()
    {
        var has = Store.HasMasterPassword;
        PasswordInfo.Text = has
            ? "Die App fragt beim Start nach deinem Master-Passwort."
            : "Deine Daten sind verschlüsselt und nur mit deinem Windows-Konto lesbar. Ein Master-Passwort schützt sie zusätzlich, wenn jemand an deinen entsperrten PC kommt. Vergisst du es, sind die Daten verloren.";
        CurrentPanel.Visibility = RemoveButton.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        SetButton.Content = has ? "Master-Passwort ändern" : "Master-Passwort festlegen";
        CurrentBox.Clear();
        NewBox.Clear();
        RepeatBox.Clear();
    }

    private async void OnSetPassword(object sender, RoutedEventArgs e)
    {
        if (NewBox.Password.Length < MinPasswordLength) { Message.Text = $"Das Master-Passwort braucht mindestens {MinPasswordLength} Zeichen."; return; }
        if (NewBox.Password != RepeatBox.Password) { Message.Text = "Die beiden neuen Passwörter sind verschieden."; return; }
        await RunAsync(async () =>
        {
            await Store.ChangeMasterPasswordAsync(Store.HasMasterPassword ? CurrentBox.Password : null, NewBox.Password);
            return "Master-Passwort gespeichert.";
        });
    }

    private async void OnRemovePassword(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        await Store.ChangeMasterPasswordAsync(CurrentBox.Password, null);
        return "Master-Passwort entfernt.";
    });

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (BackupBox.Password.Length < MinPasswordLength) { Message.Text = $"Das Passwort der Sicherung braucht mindestens {MinPasswordLength} Zeichen."; return; }
        var dialog = new SaveFileDialog { Filter = BackupFilter, FileName = $"Roblox-Accounts {DateTime.Today:yyyy-MM-dd}.rambackup" };
        if (dialog.ShowDialog(this) != true) return;
        await RunAsync(async () =>
        {
            await Store.ExportBackupAsync(dialog.FileName, BackupBox.Password);
            BackupBox.Clear();
            return "Sicherung erstellt. Bewahre das Passwort gut auf.";
        });
    }

    private async void OnImportBackup(object sender, RoutedEventArgs e)
    {
        if (BackupBox.Password.Length == 0) { Message.Text = "Gib zuerst das Passwort der Sicherungsdatei ein."; return; }
        var dialog = new OpenFileDialog { Filter = BackupFilter };
        if (dialog.ShowDialog(this) != true) return;
        await RunAsync(async () =>
        {
            var count = await Store.ImportBackupAsync(dialog.FileName, BackupBox.Password);
            BackupBox.Clear();
            await _vm.LoadAsync();
            return count == 0 ? "Alle Accounts der Sicherung waren schon vorhanden." : $"{count} Accounts hinzugefügt.";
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
            Message.Text = "Das hat nicht geklappt. Versuche es noch einmal.";
        }
        finally { IsEnabled = true; }
    }
}
