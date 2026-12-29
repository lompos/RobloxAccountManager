using System.Windows;
using Ram.App.ViewModels;
using Ram.Core;

namespace Ram.App.Views;

public partial class ImportWindow : Window
{
    private static readonly IReadOnlyDictionary<ImportField, string> FieldNames = new Dictionary<ImportField, string>
    {
        [ImportField.Ignore] = "Nicht importieren",
        [ImportField.Username] = "Benutzername",
        [ImportField.Password] = "Passwort",
        [ImportField.Email] = "E-Mail",
        [ImportField.EmailPassword] = "E-Mail-Passwort",
        [ImportField.AdditionalNote] = "Notiz",
        [ImportField.SecretQuestion] = "Sicherheitsfrage",
        [ImportField.SecretAnswer] = "Sicherheitsantwort",
        [ImportField.FirstName] = "Vorname",
        [ImportField.LastName] = "Nachname",
        [ImportField.Country] = "Land",
        [ImportField.DateOfBirth] = "Geburtsdatum",
        [ImportField.G2GCodeId] = "G2G Code ID",
        [ImportField.CharacterId] = "Character ID",
    };

    private readonly MainViewModel _vm;
    private readonly CsvDocument _document;
    private readonly List<MappingRow> _mapping;
    private ImportPreview? _preview;

    public ImportWindow(MainViewModel viewModel, CsvDocument document, string fileName)
    {
        InitializeComponent();
        (_vm, _document) = (viewModel, document);
        PreviewTitle.Text = $"Vorschau von {fileName}";
        GroupBox.ItemsSource = _vm.Groups.Select(g => g.Name).ToList();

        var importer = _vm.Services.Importer;
        var known = importer.DetectKnownFormat(document);
        var fields = known ?? importer.SuggestMapping(document);
        _mapping = [.. document.Headers.Select((h, i) => new MappingRow(h.Trim().Length > 0 ? h : $"Spalte {i + 1}", fields[i]))];
        MappingList.ItemsSource = _mapping;
        BackButton.Visibility = known is null ? Visibility.Visible : Visibility.Collapsed;
        if (known is null) MappingPage.Visibility = Visibility.Visible;
        else ShowPreview();
    }

    private void OnMappingDone(object sender, RoutedEventArgs e)
    {
        var twice = _mapping.Where(m => m.Field != ImportField.Ignore).GroupBy(m => m.Field).FirstOrDefault(g => g.Count() > 1);
        if (twice is not null)
        {
            MappingError.Text = $"„{FieldNames[twice.Key]}“ ist mehrfach zugeordnet.";
            return;
        }
        try { ShowPreview(); }
        catch (RamException x) { MappingError.Text = $"{x.Message} {x.Hint}"; }
    }

    private void OnBack(object sender, RoutedEventArgs e)
    {
        MappingError.Text = "";
        PreviewPage.Visibility = Visibility.Collapsed;
        MappingPage.Visibility = Visibility.Visible;
    }

    private void ShowPreview()
    {
        _preview = _vm.Services.Importer.BuildPreview(_document, [.. _mapping.Select(m => m.Field)], _vm.Services.Accounts.All);
        MappingPage.Visibility = Visibility.Collapsed;
        PreviewPage.Visibility = Visibility.Visible;
        UpdateBox.IsEnabled = _preview.Rows.Any(r => r.State == ImportRowState.AlreadyExists);
        RefreshPreview();
    }

    private void OnUpdateChanged(object sender, RoutedEventArgs e) => RefreshPreview();

    private void RefreshPreview()
    {
        if (_preview is null) return;
        var update = UpdateBox.IsChecked == true;
        var existing = _preview.Rows.Count(r => r.State == ImportRowState.AlreadyExists);
        PreviewSummary.Text = $"{_preview.NewCount} neu, {_preview.DuplicateCount} doppelt, {_preview.InvalidCount} fehlerhaft. " +
            (_preview.InvalidCount > 0 ? "Fehlerhafte Zeilen werden ausgelassen, alle anderen importiert." : "Passwörter sind verdeckt.");
        Rows.ItemsSource = _preview.Rows.Select(r => new PreviewRow(r, update)).ToList();
        var total = _preview.NewCount + (update ? existing : 0);
        ImportButton.Content = total == 1 ? "1 Account importieren" : $"{total} Accounts importieren";
        ImportButton.IsEnabled = total > 0;
    }

    private async void OnImport(object sender, RoutedEventArgs e)
    {
        IsEnabled = false;
        var update = UpdateBox.IsChecked == true;
        var groupName = GroupBox.Text.Trim();
        await _vm.GuardedAsync(async () =>
        {
            var service = _vm.Services.Accounts;
            var group = groupName.Length > 0 ? await _vm.AddGroupAsync(groupName) : null;
            var added = _preview!.Rows.Where(r => r.State == ImportRowState.New)
                .Select(r => (new Account { Username = r.Username, GroupId = group?.Id }, (AccountSecrets?)r.Secrets)).ToList();
            if (added.Count > 0) await service.AddAsync(added);

            var updated = 0;
            if (update)
                foreach (var row in _preview.Rows.Where(r => r.State == ImportRowState.AlreadyExists))
                {
                    await service.UpdateSecretsAsync(row.ExistingAccountId!.Value, s => MergeInto(s, row.Secrets));
                    updated++;
                }
            _vm.ReloadRows();
            _vm.ShowNotice($"{added.Count} Accounts importiert{(updated > 0 ? $", {updated} aktualisiert" : "")}.",
                "Zum Anmelden Accounts auswählen, Rechtsklick und „Anmelden“.");
        });
        Close();
    }

    /// <summary>Empty cells never overwrite stored values. The login session is not touched.</summary>
    internal static void MergeInto(AccountSecrets target, AccountSecrets source)
    {
        static string Pick(string next, string current) => next.Length > 0 ? next : current;
        target.Password = Pick(source.Password, target.Password);
        target.G2GCodeId = Pick(source.G2GCodeId, target.G2GCodeId);
        target.CharacterId = Pick(source.CharacterId, target.CharacterId);
        target.SecretQuestion = Pick(source.SecretQuestion, target.SecretQuestion);
        target.SecretAnswer = Pick(source.SecretAnswer, target.SecretAnswer);
        target.FirstName = Pick(source.FirstName, target.FirstName);
        target.LastName = Pick(source.LastName, target.LastName);
        target.Country = Pick(source.Country, target.Country);
        target.DateOfBirth = Pick(source.DateOfBirth, target.DateOfBirth);
        target.Email = Pick(source.Email, target.Email);
        target.EmailPassword = Pick(source.EmailPassword, target.EmailPassword);
        target.AdditionalNote = Pick(source.AdditionalNote, target.AdditionalNote);
    }

    private sealed class MappingRow(string header, ImportField field)
    {
        public string Header { get; } = header;
        public ImportField Field { get; set; } = field;
        public IReadOnlyDictionary<ImportField, string> Options => FieldNames;
    }

    /// <summary>What the preview shows. Passwords appear as a fixed number of dots, so not even the length is visible.</summary>
    private sealed class PreviewRow(ImportRow row, bool update)
    {
        public int LineNumber => row.LineNumber;
        public string Username => row.Username;
        public string Password => row.Secrets.Password.Length > 0 ? "••••••••" : "Fehlt";
        public string Extras => new[]
        {
            (row.Secrets.Email.Length > 0, "E-Mail"),
            (row.Secrets.SecretAnswer.Length > 0, "Frage"),
            (row.Secrets.AdditionalNote.Length > 0, "Notiz"),
        }.Where(x => x.Item1).Select(x => x.Item2) is var parts ? string.Join(", ", parts) : "";
        public string Result => row.State switch
        {
            ImportRowState.New => "Neu",
            ImportRowState.AlreadyExists => update ? "Wird aktualisiert" : "Schon vorhanden",
            ImportRowState.DuplicateInFile => "Doppelt in Datei",
            _ => "Fehler",
        };
        public string? Message => row.Message;
    }
}
