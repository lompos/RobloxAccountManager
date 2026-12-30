using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Ram.App.ViewModels;
using Ram.Core;

namespace Ram.App.Views;

public partial class EditWindow : Window
{
    private readonly AccountGroup NoGroup = new() { Id = Guid.Empty, Name = L.T("No group") };

    private readonly MainViewModel _vm;
    private readonly Account _account;
    private readonly bool _isNew;
    private readonly string _initialTarget;
    private readonly List<(TextBox Box, Action<AccountSecrets, string> Set)> _details = [];

    public EditWindow(MainViewModel viewModel, Account account, AccountSecrets secrets, bool isNew)
    {
        InitializeComponent();
        (_vm, _account, _isNew) = (viewModel, account, isNew);
        Title = isNew ? L.T("Add account") : L.F($"Edit {account.Username}");

        UsernameBox.Text = account.Username;
        AliasBox.Text = account.Alias;
        NotesBox.Text = account.Notes;
        PasswordHidden.Password = secrets.Password;
        TargetBox.Text = _initialTarget = FormatTarget(account.DefaultTarget);
        GroupBox.ItemsSource = new[] { NoGroup }.Concat(_vm.Groups).ToList();
        GroupBox.SelectedItem = _vm.Groups.FirstOrDefault(g => g.Id == account.GroupId) ?? NoGroup;

        AddDetail(L.T("Email"), secrets.Email, (s, v) => s.Email = v);
        AddDetail(L.T("Email password"), secrets.EmailPassword, (s, v) => s.EmailPassword = v);
        AddDetail(L.T("Security question"), secrets.SecretQuestion, (s, v) => s.SecretQuestion = v);
        AddDetail(L.T("Security answer"), secrets.SecretAnswer, (s, v) => s.SecretAnswer = v);
        AddDetail(L.T("First name"), secrets.FirstName, (s, v) => s.FirstName = v);
        AddDetail(L.T("Last name"), secrets.LastName, (s, v) => s.LastName = v);
        AddDetail(L.T("Country"), secrets.Country, (s, v) => s.Country = v);
        AddDetail(L.T("Date of birth"), secrets.DateOfBirth, (s, v) => s.DateOfBirth = v);
        AddDetail("G2G Code ID", secrets.G2GCodeId, (s, v) => s.G2GCodeId = v);
        AddDetail("Character ID", secrets.CharacterId, (s, v) => s.CharacterId = v);
        AddDetail(L.T("Note from import"), secrets.AdditionalNote, (s, v) => s.AdditionalNote = v);
        Loaded += (_, _) => (isNew ? UsernameBox : AliasBox).Focus();
    }

    private void AddDetail(string label, string value, Action<AccountSecrets, string> set)
    {
        var box = new TextBox { Text = value };
        System.Windows.Automation.AutomationProperties.SetName(box, label);
        Details.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("Ram.Label") });
        Details.Children.Add(box);
        _details.Add((box, set));
    }

    private static string FormatTarget(LaunchTarget? target) => target switch
    {
        null => "",
        { Kind: LaunchTargetKind.Place } => target.PlaceId.ToString(),
        _ => target.DisplayName ?? (target.Kind == LaunchTargetKind.PrivateServer ? L.T("Private server") : L.T("Saved target")),
    };

    private void OnReveal(object sender, RoutedEventArgs e)
    {
        var show = PasswordPlain.Visibility != Visibility.Visible;
        if (show) PasswordPlain.Text = PasswordHidden.Password;
        else PasswordHidden.Password = PasswordPlain.Text;
        PasswordPlain.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PasswordHidden.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        RevealButton.Content = show ? L.T("Hide") : L.T("Show");
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        var username = UsernameBox.Text.Trim();
        if (!Regex.IsMatch(username, "^[A-Za-z0-9_]{3,20}$"))
        {
            ErrorText.Text = L.T("Usernames have 3 to 20 characters: letters, numbers and underscores.");
            return;
        }
        var service = _vm.Services.Accounts;
        if (service.All.Any(a => a.Id != _account.Id && a.Username.Equals(username, StringComparison.OrdinalIgnoreCase)))
        {
            ErrorText.Text = L.T("This username is already saved.");
            return;
        }
        var target = _account.DefaultTarget;
        if (TargetBox.Text != _initialTarget)
        {
            target = _vm.Services.Targets.Parse(TargetBox.Text);
            if (target is null && TargetBox.Text.Trim().Length > 0)
            {
                ErrorText.Text = L.T("The default game was not recognized. Use a place ID, game link or private server link.");
                return;
            }
        }

        var password = PasswordPlain.Visibility == Visibility.Visible ? PasswordPlain.Text : PasswordHidden.Password;
        var groupId = GroupBox.SelectedItem is AccountGroup g && g != NoGroup ? g.Id : (Guid?)null;
        void Apply(Account a)
        {
            a.Username = username;
            a.Alias = AliasBox.Text.Trim();
            a.Notes = NotesBox.Text;
            a.GroupId = groupId;
            a.DefaultTarget = target;
        }
        void ApplySecrets(AccountSecrets s)
        {
            s.Password = password;
            foreach (var (box, set) in _details) set(s, box.Text);
        }

        IsEnabled = false;
        try
        {
            if (_isNew)
            {
                var secrets = new AccountSecrets();
                Apply(_account);
                ApplySecrets(secrets);
                await service.AddAsync([(_account, secrets)]);
            }
            else
            {
                await service.UpdateSecretsAsync(_account.Id, ApplySecrets);
                await service.UpdateAsync(_account.Id, Apply);
            }
            _vm.ReloadRows();
            Close();
        }
        catch (RamException x)
        {
            // Keep the window open, so nothing typed gets lost.
            ErrorText.Text = $"{x.Message} {x.Hint}";
            IsEnabled = true;
        }
    }
}
