using System.Text;
using System.Text.RegularExpressions;
using Ram.Core;

namespace Ram.Import;

public sealed class CsvImporter : ICsvImporter
{
    private const long MaxFileSize = 50L * 1024 * 1024;

    private static readonly (string Header, ImportField Field)[] KnownFormat =
    [
        ("G2G Code ID", ImportField.G2GCodeId),
        ("Account ID", ImportField.Username),
        ("Password", ImportField.Password),
        ("Character ID", ImportField.CharacterId),
        ("Secret Question", ImportField.SecretQuestion),
        ("Secret Answer", ImportField.SecretAnswer),
        ("First Name", ImportField.FirstName),
        ("Last Name", ImportField.LastName),
        ("Account Country", ImportField.Country),
        ("Date of Birth (eg. 01 Jan 2020)", ImportField.DateOfBirth),
        ("Account Email", ImportField.Email),
        ("Email Password", ImportField.EmailPassword),
        ("Additional Note", ImportField.AdditionalNote),
    ];

    private static readonly Regex UsernamePattern = new(
        "^[A-Za-z0-9_]{3,20}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ScientificPasswordPattern = new(
        @"^\d([.,]\d+)?E\+\d+$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public CsvImporter()
    {
    }

    public Task<CsvDocument> ReadAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        return Task.Run(() => ReadFile(filePath, ct), ct);
    }

    public IReadOnlyList<ImportField>? DetectKnownFormat(CsvDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var normalized = document.Headers.Select(NormalizeHeader).ToArray();
        var lastNonEmpty = -1;
        for (var i = 0; i < normalized.Length; i++)
        {
            if (normalized[i].Length != 0)
            {
                lastNonEmpty = i;
            }
        }

        if (lastNonEmpty < 0)
        {
            return null;
        }

        // Empty columns are accepted only after the last real header.
        for (var i = 0; i < lastNonEmpty; i++)
        {
            if (normalized[i].Length == 0)
            {
                return null;
            }
        }

        var mapping = new ImportField[normalized.Length];
        var seen = new HashSet<ImportField>();
        var matched = 0;
        for (var i = 0; i <= lastNonEmpty; i++)
        {
            var field = MatchKnownHeader(normalized[i]);
            if (field is null || !seen.Add(field.Value))
            {
                return null;
            }
            mapping[i] = field.Value;
            matched++;
        }

        return matched == KnownFormat.Length ? mapping : null;
    }

    public IReadOnlyList<ImportField> SuggestMapping(CsvDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var mapping = new ImportField[document.Headers.Count];
        var used = new HashSet<ImportField>();
        for (var i = 0; i < document.Headers.Count; i++)
        {
            var field = SuggestField(NormalizeHeader(document.Headers[i]).ToLowerInvariant());
            if (field != ImportField.Ignore && !used.Add(field))
            {
                field = ImportField.Ignore;
            }
            mapping[i] = field;
        }
        return mapping;
    }

    public ImportPreview BuildPreview(
        CsvDocument document,
        IReadOnlyList<ImportField> mapping,
        IReadOnlyCollection<Account> existing)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(mapping);
        ArgumentNullException.ThrowIfNull(existing);
        if (mapping.Count != document.Headers.Count)
        {
            throw new ArgumentException("Mapping must contain one entry per header.", nameof(mapping));
        }

        var seen = new HashSet<ImportField>();
        var usernameIndex = -1;
        for (var i = 0; i < mapping.Count; i++)
        {
            var field = mapping[i];
            if (field == ImportField.Ignore)
            {
                continue;
            }
            if (!seen.Add(field))
            {
                throw new ArgumentException("A mapping field may be used only once.", nameof(mapping));
            }
            if (field == ImportField.Username)
            {
                usernameIndex = i;
            }
        }

        if (usernameIndex < 0)
        {
            throw new RamException(
                ErrorCode.Unknown,
                "Es ist keine Spalte für den Benutzernamen zugeordnet.",
                "Ordne einer Spalte „Benutzername“ zu.");
        }

        var existingByUsername = new Dictionary<string, Account>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in existing)
        {
            if (!existingByUsername.ContainsKey(account.Username))
            {
                existingByUsername.Add(account.Username, account);
            }
        }

        var firstNewLines = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ImportRow>(document.Rows.Count);
        foreach (var row in document.Rows)
        {
            if (row.Error is not null)
            {
                result.Add(new ImportRow
                {
                    LineNumber = row.LineNumber,
                    State = ImportRowState.Invalid,
                    Message = row.Error,
                });
                continue;
            }

            var secrets = new AccountSecrets();
            var username = "";
            for (var i = 0; i < mapping.Count; i++)
            {
                var value = i < row.Cells.Count ? row.Cells[i] : "";
                switch (mapping[i])
                {
                    case ImportField.Ignore:
                        break;
                    case ImportField.G2GCodeId:
                        secrets.G2GCodeId = value.Trim();
                        break;
                    case ImportField.Username:
                        username = CleanUsername(value);
                        break;
                    case ImportField.Password:
                        secrets.Password = value;
                        break;
                    case ImportField.CharacterId:
                        secrets.CharacterId = value.Trim();
                        break;
                    case ImportField.SecretQuestion:
                        secrets.SecretQuestion = value.Trim();
                        break;
                    case ImportField.SecretAnswer:
                        secrets.SecretAnswer = value;
                        break;
                    case ImportField.FirstName:
                        secrets.FirstName = value.Trim();
                        break;
                    case ImportField.LastName:
                        secrets.LastName = value.Trim();
                        break;
                    case ImportField.Country:
                        secrets.Country = value.Trim();
                        break;
                    case ImportField.DateOfBirth:
                        secrets.DateOfBirth = value.Trim();
                        break;
                    case ImportField.Email:
                        secrets.Email = value.Trim();
                        break;
                    case ImportField.EmailPassword:
                        secrets.EmailPassword = value;
                        break;
                    case ImportField.AdditionalNote:
                        secrets.AdditionalNote = value.Trim();
                        break;
                }
            }

            if (username.Length == 0)
            {
                result.Add(CreateRow(row.LineNumber, ImportRowState.Invalid, username, secrets,
                    "Benutzername fehlt."));
                continue;
            }

            if (!UsernamePattern.IsMatch(username))
            {
                result.Add(CreateRow(row.LineNumber, ImportRowState.Invalid, username, secrets,
                    "Der Benutzername muss aus 3 bis 20 Zeichen bestehen und darf nur Buchstaben, Ziffern und Unterstriche enthalten."));
                continue;
            }

            if (existingByUsername.TryGetValue(username, out var existingAccount))
            {
                result.Add(CreateRow(row.LineNumber, ImportRowState.AlreadyExists, username, secrets,
                    "Dieser Account ist bereits gespeichert.", existingAccount.Id));
                continue;
            }

            if (firstNewLines.TryGetValue(username, out var firstLine))
            {
                result.Add(CreateRow(row.LineNumber, ImportRowState.DuplicateInFile, username, secrets,
                    $"Doppelter Benutzername. Bereits in Zeile {firstLine} vorhanden."));
                continue;
            }

            firstNewLines.Add(username, row.LineNumber);
            var message = ScientificPasswordPattern.IsMatch(secrets.Password)
                ? "Passwort sieht aus, als hätte Excel es gerundet (z. B. 1,23E+15). Bitte im Original prüfen."
                : null;
            result.Add(CreateRow(row.LineNumber, ImportRowState.New, username, secrets, message));
        }

        return new ImportPreview(result);
    }

    private static CsvDocument ReadFile(string filePath, CancellationToken ct)
    {
        byte[] bytes;
        try
        {
            ct.ThrowIfCancellationRequested();
            using var stream = new FileStream(
                filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                bufferSize: 81920, FileOptions.SequentialScan);
            var length = stream.Length;
            if (length == 0)
            {
                throw EmptyFileError();
            }
            if (length > MaxFileSize)
            {
                throw TooLargeError();
            }

            bytes = new byte[checked((int)length)];
            stream.ReadExactly(bytes);
        }
        catch (RamException)
        {
            throw;
        }
        catch (FileNotFoundException exception)
        {
            throw new RamException(ErrorCode.Unknown, "Die Datei wurde nicht gefunden.",
                "Prüfe, ob die Datei verschoben oder umbenannt wurde.", exception);
        }
        catch (DirectoryNotFoundException exception)
        {
            throw new RamException(ErrorCode.Unknown, "Der Ordner der Datei wurde nicht gefunden.",
                "Prüfe, ob die Datei verschoben oder umbenannt wurde.", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new RamException(ErrorCode.Unknown, "Die Datei kann nicht gelesen werden.",
                "Kopiere die Datei in einen eigenen Ordner, zum Beispiel „Dokumente“, und versuche es erneut.", exception);
        }
        catch (IOException exception)
        {
            throw new RamException(ErrorCode.Unknown, "Die Datei kann nicht gelesen werden.",
                "Schließe die Datei in Excel und versuche es erneut.", exception);
        }
        catch (ArgumentException exception)
        {
            throw new RamException(ErrorCode.Unknown, "Der Dateipfad ist ungültig.",
                "Wähle die Datei noch einmal aus.", exception);
        }

        ct.ThrowIfCancellationRequested();
        if (filePath.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            throw NotTextError(isExcel: true);
        }

        var text = Decode(bytes);
        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text.Substring(1);
        }
        if (text.Length == 0)
        {
            throw EmptyFileError();
        }
        if (text.IndexOf('\0') >= 0)
        {
            throw NotTextError(filePath.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase));
        }

        ct.ThrowIfCancellationRequested();
        var (preparedText, delimiter) = PrepareText(text);
        CsvDocument document;
        try
        {
            document = CsvParser.Parse(preparedText, delimiter, ct);
        }
        catch (CsvParseException exception)
        {
            throw new RamException(ErrorCode.Unknown, "Die CSV-Datei ist beschädigt.",
                "Prüfe die Anführungszeichen in der ersten Zeile.", exception);
        }

        ct.ThrowIfCancellationRequested();
        if (document.Headers.Count == 0)
        {
            throw EmptyFileError();
        }
        if (document.Rows.Count == 0)
        {
            throw new RamException(ErrorCode.Unknown, "Die Datei enthält nur die Kopfzeile.",
                "Wähle eine Datei, die auch Accounts enthält.");
        }
        return document;
    }

    private static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(1252).GetString(bytes);
        }
    }

    private static (string Text, char Delimiter) PrepareText(string text)
    {
        var headerEnd = FindLineEnd(text, 0);
        var firstLine = text.Substring(0, headerEnd);
        var trimmed = firstLine.Trim();
        if (trimmed.Length == 5 && trimmed.StartsWith("sep=", StringComparison.OrdinalIgnoreCase)
            && IsDelimiter(trimmed[4]))
        {
            // Keep the line break so physical row numbers still include the sep line.
            return (text.Substring(headerEnd), trimmed[4]);
        }
        if (firstLine.Length == 5 && firstLine.StartsWith("sep=", StringComparison.OrdinalIgnoreCase)
            && IsDelimiter(firstLine[4]))
        {
            return (text.Substring(headerEnd), firstLine[4]);
        }
        var delimiterHeaderStart = FindHeaderLineStart(text);
        var delimiterHeaderEnd = FindLineEnd(text, delimiterHeaderStart);
        return (text, DetectDelimiter(text, delimiterHeaderStart, delimiterHeaderEnd));
    }

    private static char DetectDelimiter(string text, int headerStart, int headerEnd)
    {
        var candidates = new[] { ',', ';', '\t' };
        var counts = new int[candidates.Length];
        var inQuotes = false;
        for (var i = headerStart; i < headerEnd; i++)
        {
            var character = text[i];
            if (character == '"')
            {
                if (inQuotes && i + 1 < headerEnd && text[i + 1] == '"')
                {
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
                continue;
            }
            if (inQuotes)
            {
                continue;
            }
            for (var j = 0; j < candidates.Length; j++)
            {
                if (character == candidates[j])
                {
                    counts[j]++;
                }
            }
        }

        var best = 0;
        for (var i = 1; i < candidates.Length; i++)
        {
            if (counts[i] > counts[best])
            {
                best = i;
            }
        }
        return counts[best] == 0 ? ',' : candidates[best];
    }

    private static int FindHeaderLineStart(string text)
    {
        var lineStart = 0;
        while (lineStart < text.Length)
        {
            var lineEnd = FindLineEnd(text, lineStart);
            if (lineStart != lineEnd)
            {
                return lineStart;
            }
            if (lineEnd >= text.Length)
            {
                return text.Length;
            }

            lineStart = lineEnd + 1;
            if (text[lineEnd] == '\r' && lineStart < text.Length && text[lineStart] == '\n')
            {
                lineStart++;
            }
        }
        return lineStart;
    }

    private static int FindLineEnd(string text, int start)
    {
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] is '\r' or '\n')
            {
                return i;
            }
        }
        return text.Length;
    }

    private static bool IsDelimiter(char value) => value is ',' or ';' or '\t';

    private static ImportField? MatchKnownHeader(string normalized)
    {
        foreach (var known in KnownFormat)
        {
            if (known.Field == ImportField.DateOfBirth)
            {
                if (normalized.StartsWith("Date of Birth", StringComparison.OrdinalIgnoreCase))
                {
                    return known.Field;
                }
            }
            else if (string.Equals(normalized, known.Header, StringComparison.OrdinalIgnoreCase))
            {
                return known.Field;
            }
        }
        return null;
    }

    private static string NormalizeHeader(string value)
    {
        var result = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character))
            {
                if (result.Length > 0)
                {
                    pendingSpace = true;
                }
                continue;
            }
            if (pendingSpace)
            {
                result.Append(' ');
                pendingSpace = false;
            }
            result.Append(character);
        }
        return result.ToString();
    }

    private static ImportField SuggestField(string value)
    {
        if (value.Length == 0)
        {
            return ImportField.Ignore;
        }

        // Specific password-like headers must be considered before Password.
        if (ContainsAny(value, "email", "e-mail", "e mail", "mail")
            && ContainsAny(value, "password", "passwort", "pass", "pw", "kennwort"))
        {
            return ImportField.EmailPassword;
        }

        if (value.Contains("g2g", StringComparison.Ordinal)
            || value is "code id" or "g2gcodeid")
        {
            return ImportField.G2GCodeId;
        }
        if (value is "character id" or "characterid" or "char id" or "charakter id" or "figuren id"
            || (ContainsAny(value, "character", "charakter", "figur") && value.Contains("id", StringComparison.Ordinal)))
        {
            return ImportField.CharacterId;
        }
        if (value is "secret question" or "question" or "sicherheitsfrage"
            || (value.Contains("secret", StringComparison.Ordinal) && value.Contains("question", StringComparison.Ordinal))
            || (value.Contains("geheim", StringComparison.Ordinal) && value.Contains("frage", StringComparison.Ordinal)))
        {
            return ImportField.SecretQuestion;
        }
        if (value is "secret answer" or "answer" or "geheimantwort" or "sicherheitsantwort"
            || (value.Contains("secret", StringComparison.Ordinal) && value.Contains("answer", StringComparison.Ordinal))
            || (value.Contains("geheim", StringComparison.Ordinal) && value.Contains("antwort", StringComparison.Ordinal)))
        {
            return ImportField.SecretAnswer;
        }
        if (value is "first name" or "firstname" or "vorname")
        {
            return ImportField.FirstName;
        }
        if (value is "last name" or "lastname" or "nachname" or "familienname")
        {
            return ImportField.LastName;
        }
        if (value is "country" or "land" or "account country"
            || value.Contains("country", StringComparison.Ordinal))
        {
            return ImportField.Country;
        }
        if (value.StartsWith("date of birth", StringComparison.Ordinal)
            || ContainsAny(value, "geburtsdatum", "geburtstag", "birth date"))
        {
            return ImportField.DateOfBirth;
        }
        if (ContainsAny(value, "email", "e-mail", "e mail", "mail"))
        {
            return ImportField.Email;
        }
        if (value is "additional note" or "note" or "notes" or "notiz" or "bemerkung" or "anmerkung"
            || ContainsAny(value, "note", "notiz", "bemerkung", "anmerkung"))
        {
            return ImportField.AdditionalNote;
        }
        if (value is "account id" or "accountid" or "username" or "user" or "benutzername"
            or "account" or "login" or "name" or "benutzer" or "nutzer" or "account name" or "roblox name"
            || ContainsAny(value, "username", "benutzername", "nutzername", "login"))
        {
            return ImportField.Username;
        }
        if (value is "password" or "passwort" or "pass" or "pw" or "kennwort" or "account password" or "account passwort"
            || (!ContainsAny(value, "mail", "email", "e-mail")
                && ContainsAny(value, "password", "passwort", "kennwort")))
        {
            return ImportField.Password;
        }
        return ImportField.Ignore;
    }

    private static bool ContainsAny(string value, params string[] candidates) =>
        candidates.Any(candidate => value.Contains(candidate, StringComparison.Ordinal));

    private static string CleanUsername(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length > 0 && trimmed[0] is '\'' or '’' or '‘')
        {
            trimmed = trimmed.Substring(1);
        }
        return trimmed.Trim();
    }

    private static ImportRow CreateRow(
        int lineNumber,
        ImportRowState state,
        string username,
        AccountSecrets secrets,
        string? message,
        Guid? existingAccountId = null) =>
        new()
        {
            LineNumber = lineNumber,
            State = state,
            Username = username,
            Message = message,
            ExistingAccountId = existingAccountId,
            Secrets = secrets,
        };

    private static RamException EmptyFileError() =>
        new(ErrorCode.Unknown, "Die Datei ist leer.",
            "Wähle eine CSV-Datei mit Kopfzeile und Accounts.");

    private static RamException TooLargeError() =>
        new(ErrorCode.Unknown, "Die Datei ist größer als 50 MB.",
            "Teile die Datei in mehrere kleinere auf.");

    private static RamException NotTextError(bool isExcel) =>
        new(ErrorCode.Unknown, "Die Datei ist keine Textdatei.",
            isExcel
                ? "Öffne sie in Excel und wähle „Speichern unter“ mit dem Typ CSV UTF-8. Bitte in Excel als CSV speichern."
                : "Wähle eine CSV-Datei aus.");
}
