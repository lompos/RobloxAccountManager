using System.Diagnostics;
using System.Text;
using Ram.Core;
using Ram.Import;

namespace Ram.Import.Tests;

public sealed class CsvImporterTests
{
    private static readonly string[] KnownHeaders =
    [
        "G2G Code ID",
        "Account ID",
        "Password",
        "Character ID",
        "Secret Question",
        "Secret Answer",
        "First Name",
        "Last Name",
        "Account Country",
        "Date of Birth (eg. 01 Jan 2020)",
        "Account Email",
        "Email Password",
        "Additional Note",
    ];

    private static readonly ImportField[] KnownFields =
    [
        ImportField.G2GCodeId,
        ImportField.Username,
        ImportField.Password,
        ImportField.CharacterId,
        ImportField.SecretQuestion,
        ImportField.SecretAnswer,
        ImportField.FirstName,
        ImportField.LastName,
        ImportField.Country,
        ImportField.DateOfBirth,
        ImportField.Email,
        ImportField.EmailPassword,
        ImportField.AdditionalNote,
    ];

    private readonly CsvImporter _importer = new();

    [Fact]
    public async Task KnownHeaderIsDetectedInItsOriginalOrder()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteText("known.csv", KnownHeaderLine() + "\n" + KnownRow("user_one"));

        var document = await _importer.ReadAsync(path);
        var mapping = _importer.DetectKnownFormat(document);

        Assert.NotNull(mapping);
        Assert.Equal(KnownFields, mapping);
        Assert.Equal(KnownHeaders, document.Headers);
        Assert.Equal(',', document.Delimiter);
    }

    [Fact]
    public async Task OnlyOneLeadingApostropheIsRemovedFromUsername()
    {
        using var temp = new TempDirectory();
        const string password = "' 00012345678901234567890123456789 ";
        var path = temp.WriteText("apostrophe.csv", KnownHeaderLine() + "\n" +
            KnownRow("  ’user_one  ", password));

        var document = await _importer.ReadAsync(path);
        var preview = _importer.BuildPreview(document, _importer.DetectKnownFormat(document)!, []);

        Assert.Equal("user_one", preview.Rows[0].Username);
        Assert.Equal(password, preview.Rows[0].Secrets.Password);
    }

    [Fact]
    public async Task PasswordAndSecretAnswerAreNotChanged()
    {
        using var temp = new TempDirectory();
        const string password = " pass ,word;\"x\" ";
        const string secretAnswer = " 00012345678901234567890123456789 ";
        var path = temp.WriteText("secrets.csv", KnownHeaderLine() + "\n" +
            KnownRow("user_one", password, secretAnswer: secretAnswer));

        var document = await _importer.ReadAsync(path);
        var preview = _importer.BuildPreview(document, _importer.DetectKnownFormat(document)!, []);

        Assert.Equal(password, document.Rows[0].Cells[2]);
        Assert.Equal(password, preview.Rows[0].Secrets.Password);
        Assert.Equal(secretAnswer, preview.Rows[0].Secrets.SecretAnswer);
    }

    [Fact]
    public async Task EmptyLinesAndDelimiterOnlyLinesAreSkipped()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteText("empty-lines.csv", "\n,,,\n" + KnownHeaderLine() + "\n,,,\n\n" + KnownRow("user_one"));

        var document = await _importer.ReadAsync(path);

        Assert.Single(document.Rows);
        Assert.Equal(6, document.Rows[0].LineNumber);
    }

    [Fact]
    public async Task QuotedCommasQuotesAndLineBreaksArePreserved()
    {
        using var temp = new TempDirectory();
        const string firstName = "Doe, \"Jane\"";
        const string note = "first line\r\nsecond line";
        var path = temp.WriteText("quoted.csv", KnownHeaderLine() + "\r\n" +
            KnownRow("user_one", firstName: firstName, note: note) + "\r\n" + KnownRow("user_two"));

        var document = await _importer.ReadAsync(path);

        Assert.Equal(firstName, document.Rows[0].Cells[6]);
        Assert.Equal(note, document.Rows[0].Cells[12]);
        Assert.Equal(2, document.Rows[0].LineNumber);
        Assert.Equal(4, document.Rows[1].LineNumber);
    }

    [Theory]
    [InlineData(';')]
    [InlineData('\t')]
    public async Task SemicolonAndTabDelimitersAreDetected(char delimiter)
    {
        using var temp = new TempDirectory();
        var cells = new string[13];
        cells[1] = "user_one";
        cells[2] = "password";
        var path = temp.WriteText("delimiter.csv", "\n" + new string(delimiter, 3) + "\n" +
            string.Join(delimiter, KnownHeaders) + "\n" + string.Join(delimiter, cells));

        var document = await _importer.ReadAsync(path);

        Assert.Equal(delimiter, document.Delimiter);
        Assert.Equal("user_one", document.Rows[0].Cells[1]);
    }

    [Fact]
    public async Task ExcelSeparatorLineIsAcceptedWithoutLosingLineNumbers()
    {
        using var temp = new TempDirectory();
        var cells = new string[13];
        cells[1] = "user_one";
        var path = temp.WriteText("sep.csv", "sep=;\r\n" + string.Join(';', KnownHeaders) + "\r\n" +
            string.Join(';', cells));

        var document = await _importer.ReadAsync(path);

        Assert.Equal(';', document.Delimiter);
        Assert.Equal(3, document.Rows[0].LineNumber);
    }

    [Theory]
    [InlineData("utf8-bom")]
    [InlineData("utf8-no-bom")]
    [InlineData("utf16-le")]
    [InlineData("utf16-be")]
    [InlineData("windows-1252")]
    public async Task SupportedEncodingsAreDecoded(string encodingName)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        const string content = "Müller “€";
        var text = KnownHeaderLine() + "\n" + KnownRow("user_one", lastName: content);
        byte[] bytes = encodingName switch
        {
            "utf8-bom" => [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)],
            "utf8-no-bom" => new UTF8Encoding(false).GetBytes(text),
            "utf16-le" => [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(text)],
            "utf16-be" => [.. Encoding.BigEndianUnicode.GetPreamble(), .. Encoding.BigEndianUnicode.GetBytes(text)],
            "windows-1252" => Encoding.GetEncoding(1252).GetBytes(text),
            _ => throw new ArgumentOutOfRangeException(nameof(encodingName)),
        };
        using var temp = new TempDirectory();
        var path = temp.WriteBytes("encoding.csv", bytes);

        var document = await _importer.ReadAsync(path);

        Assert.Equal(content, document.Rows[0].Cells[7]);
    }

    [Fact]
    public async Task ShortRowsArePaddedAndLongRowsWithEmptyExtrasAreIgnored()
    {
        using var temp = new TempDirectory();
        var shortRow = ",user_one";
        var longCells = new string[14];
        longCells[1] = "user_two";
        longCells[2] = "pw";
        var longRow = CsvLine(',', longCells);
        var path = temp.WriteText("lengths.csv", KnownHeaderLine() + "\n" + shortRow + "\n" + longRow);

        var document = await _importer.ReadAsync(path);

        Assert.Equal(13, document.Rows[0].Cells.Count);
        Assert.Equal("", document.Rows[0].Cells[12]);
        Assert.Null(document.Rows[0].Error);
        Assert.Equal(14, document.Rows[1].Cells.Count);
        Assert.Equal("", document.Rows[1].Cells[13]);
        Assert.Null(document.Rows[1].Error);
        var preview = _importer.BuildPreview(document, _importer.DetectKnownFormat(document)!, []);
        Assert.Equal(2, preview.NewCount);
    }

    [Fact]
    public async Task LongRowWithNonEmptyExtraCellHasAnError()
    {
        using var temp = new TempDirectory();
        var cells = new string[14];
        cells[1] = "user_one";
        cells[13] = "unexpected";
        var path = temp.WriteText("too-many.csv", KnownHeaderLine() + "\n" + CsvLine(',', cells));

        var document = await _importer.ReadAsync(path);

        Assert.Equal("Zeile hat mehr Spalten als die Kopfzeile. Vermutlich fehlt ein Anführungszeichen.", document.Rows[0].Error);
    }

    [Fact]
    public async Task UnclosedQuoteReportsItsStartAndLaterRowsAreStillParsed()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteText("unclosed.csv", KnownHeaderLine() + "\n" +
            ",bad_user,\"unclosed\n" +
            KnownRow("good_user", "password") + "\n" +
            KnownRow("other_user", "password"));

        var document = await _importer.ReadAsync(path);
        var preview = _importer.BuildPreview(document, _importer.DetectKnownFormat(document)!, []);

        Assert.Equal(2, document.Rows[0].LineNumber);
        Assert.NotNull(document.Rows[0].Error);
        Assert.Equal(3, document.Rows[1].LineNumber);
        Assert.Equal(4, document.Rows[2].LineNumber);
        Assert.Equal(ImportRowState.Invalid, preview.Rows[0].State);
        Assert.Equal(ImportRowState.New, preview.Rows[1].State);
        Assert.Equal("good_user", preview.Rows[1].Username);
        Assert.Equal("other_user", preview.Rows[2].Username);
        Assert.Equal(ImportRowState.New, preview.Rows[2].State);
    }

    [Fact]
    public async Task DuplicatesAndExistingAccountsAreCaseInsensitive()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteText("duplicates.csv", KnownHeaderLine() + "\n" +
            KnownRow("Alice") + "\n" + KnownRow("alice") + "\n" + KnownRow("BOB"));
        var document = await _importer.ReadAsync(path);
        var existingId = Guid.NewGuid();
        var existing = new Account { Id = existingId, Username = "bob" };

        var preview = _importer.BuildPreview(document, _importer.DetectKnownFormat(document)!, [existing]);

        Assert.Equal(ImportRowState.New, preview.Rows[0].State);
        Assert.Equal(ImportRowState.DuplicateInFile, preview.Rows[1].State);
        Assert.Contains("2", preview.Rows[1].Message);
        Assert.Equal(ImportRowState.AlreadyExists, preview.Rows[2].State);
        Assert.Equal(existingId, preview.Rows[2].ExistingAccountId);
    }

    [Fact]
    public async Task OnlyEarlierNewRowsCountForDuplicateDetection()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteText("duplicate-rule.csv", KnownHeaderLine() + "\n" +
            KnownRow("ab") + "\n" + KnownRow("AB") + "\n" + KnownRow("ab"));
        var document = await _importer.ReadAsync(path);

        var preview = _importer.BuildPreview(document, _importer.DetectKnownFormat(document)!, []);

        Assert.Equal(ImportRowState.Invalid, preview.Rows[0].State);
        Assert.Equal(ImportRowState.Invalid, preview.Rows[1].State);
        Assert.Equal(ImportRowState.Invalid, preview.Rows[2].State);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ab")]
    [InlineData("bad name")]
    [InlineData("bad!")]
    [InlineData("abcdefghijklmnopqrstu")]
    public async Task InvalidUsernamesAreRejectedWithTheRule(string username)
    {
        using var temp = new TempDirectory();
        var path = temp.WriteText("invalid.csv", KnownHeaderLine() + "\n" + KnownRow(username, "pw"));
        var document = await _importer.ReadAsync(path);

        var preview = _importer.BuildPreview(document, _importer.DetectKnownFormat(document)!, []);

        Assert.Equal(ImportRowState.Invalid, preview.Rows[0].State);
        Assert.False(string.IsNullOrWhiteSpace(preview.Rows[0].Message));
        if (username.Length > 0)
        {
            Assert.Contains("3", preview.Rows[0].Message);
            Assert.Contains("20", preview.Rows[0].Message);
        }
        else
        {
            Assert.Equal("Benutzername fehlt.", preview.Rows[0].Message);
        }
    }

    [Theory]
    [InlineData("1,23E+15")]
    [InlineData("1.23e+15")]
    [InlineData("1E+15")]
    public async Task ExcelScientificNotationPasswordKeepsNewStateAndWarns(string password)
    {
        using var temp = new TempDirectory();
        var path = temp.WriteText("scientific.csv", KnownHeaderLine() + "\n" + KnownRow("user_one", password));
        var document = await _importer.ReadAsync(path);

        var preview = _importer.BuildPreview(document, _importer.DetectKnownFormat(document)!, []);

        Assert.Equal(ImportRowState.New, preview.Rows[0].State);
        Assert.Equal("Passwort sieht aus, als hätte Excel es gerundet (z. B. 1,23E+15). Bitte im Original prüfen.", preview.Rows[0].Message);
        Assert.Equal(password, preview.Rows[0].Secrets.Password);
    }

    [Fact]
    public async Task MissingPasswordIsAllowedAndDoesNotProduceAMessage()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteText("missing-password.csv", KnownHeaderLine() + "\n" + KnownRow("user_one"));
        var document = await _importer.ReadAsync(path);

        var preview = _importer.BuildPreview(document, _importer.DetectKnownFormat(document)!, []);

        Assert.Equal(ImportRowState.New, preview.Rows[0].State);
        Assert.Null(preview.Rows[0].Message);
    }

    [Fact]
    public async Task MixedRowsDoNotStopEachOther()
    {
        using var temp = new TempDirectory();
        var tooMany = new string[14];
        tooMany[1] = "bad_user";
        tooMany[13] = "unexpected";
        var path = temp.WriteText("mixed.csv", KnownHeaderLine() + "\n" +
            KnownRow("good_user") + "\n" + KnownRow("x") + "\n" + CsvLine(',', tooMany) + "\n" + KnownRow("other_user"));
        var document = await _importer.ReadAsync(path);

        var preview = _importer.BuildPreview(document, _importer.DetectKnownFormat(document)!, []);

        Assert.Equal(4, preview.Rows.Count);
        Assert.Equal(ImportRowState.New, preview.Rows[0].State);
        Assert.Equal(ImportRowState.Invalid, preview.Rows[1].State);
        Assert.Equal(ImportRowState.Invalid, preview.Rows[2].State);
        Assert.Equal(ImportRowState.New, preview.Rows[3].State);
    }

    [Fact]
    public async Task KnownFormatCanBeDetectedInAnotherOrder()
    {
        using var temp = new TempDirectory();
        var headers = KnownHeaders.Reverse().ToArray();
        var cells = new string[13];
        cells[Array.IndexOf(headers, "Account ID")] = "user_one";
        cells[Array.IndexOf(headers, "Password")] = "password";
        var path = temp.WriteText("reordered.csv", CsvLine(',', headers) + "\n" + CsvLine(',', cells));

        var document = await _importer.ReadAsync(path);
        var mapping = _importer.DetectKnownFormat(document);
        var preview = _importer.BuildPreview(document, mapping!, []);

        Assert.NotNull(mapping);
        Assert.Equal(ImportField.Username, mapping[Array.IndexOf(headers, "Account ID")]);
        Assert.Equal(ImportRowState.New, preview.Rows[0].State);
    }

    [Fact]
    public async Task SuggestMappingHandlesGermanAndEnglishNamesWithoutPasswordCollision()
    {
        using var temp = new TempDirectory();
        var headers = new[] { "Benutzername", "Passwort", "E-Mail", "Email Passwort", "Notiz", "Land", "Vorname", "Nachname" };
        var path = temp.WriteText("foreign.csv", string.Join(';', headers) + "\nuser;pw;mail@example.test;secret;note;DE;Jane;Doe");
        var document = await _importer.ReadAsync(path);

        var mapping = _importer.SuggestMapping(document);

        Assert.Equal(
        [
            ImportField.Username,
            ImportField.Password,
            ImportField.Email,
            ImportField.EmailPassword,
            ImportField.AdditionalNote,
            ImportField.Country,
            ImportField.FirstName,
            ImportField.LastName,
        ], mapping);
    }

    [Fact]
    public async Task EmailPasswordIsNotSuggestedAsPassword()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteText("email-password.csv", "Email Password;Password\nsecret;account");
        var document = await _importer.ReadAsync(path);

        var mapping = _importer.SuggestMapping(document);

        Assert.Equal([ImportField.EmailPassword, ImportField.Password], mapping);
    }

    [Fact]
    public async Task EmptyFileHeaderOnlyMissingFileNulAndXlsxAreRamExceptions()
    {
        using var temp = new TempDirectory();
        var empty = temp.WriteText("empty.csv", "");
        var headerOnly = temp.WriteText("header-only.csv", KnownHeaderLine());
        var missing = Path.Combine(temp.DirectoryPath, "missing.csv");
        var nul = temp.WriteBytes("nul.csv", [.. Encoding.UTF8.GetBytes(KnownHeaderLine()), 0]);
        var xlsx = temp.WriteBytes("book.xlsx", [0x50, 0x4B, 0x03, 0x04, 0, 0, 0]);

        await AssertRamException(empty);
        await AssertRamException(headerOnly);
        await AssertRamException(missing);
        await AssertRamException(nul);
        var xlsxError = await AssertRamException(xlsx);
        Assert.Contains("Bitte in Excel als CSV speichern", xlsxError.Hint);
    }

    [Fact]
    public async Task FileCanBeReadWhileAnotherProcessHasItOpenWithSharing()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteText("shared.csv", KnownHeaderLine() + "\n" + KnownRow("user_one"));
        using var open = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        var document = await _importer.ReadAsync(path);

        Assert.Single(document.Rows);
    }

    [Fact]
    public async Task RowToStringDoesNotContainPassword()
    {
        using var temp = new TempDirectory();
        const string password = "super-secret-password";
        var path = temp.WriteText("redacted.csv", KnownHeaderLine() + "\n" + KnownRow("user_one", password));
        var document = await _importer.ReadAsync(path);
        var preview = _importer.BuildPreview(document, _importer.DetectKnownFormat(document)!, []);

        Assert.DoesNotContain(password, document.Rows[0].ToString());
        Assert.DoesNotContain(password, preview.Rows[0].ToString());
        Assert.DoesNotContain(password, preview.Rows[0].Secrets.ToString());
    }

    [Fact]
    public async Task CancelledReadHonoursCancellation()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteText("cancel.csv", KnownHeaderLine() + "\n" + KnownRow("user_one"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _importer.ReadAsync(path, cancellation.Token));
    }

    [Fact]
    public async Task TwentyThousandRowsParseInUnderTwoSeconds()
    {
        using var temp = new TempDirectory();
        var content = new StringBuilder(KnownHeaderLine()).Append('\n');
        for (var i = 0; i < 20_000; i++)
        {
            content.Append(KnownRow($"user_{i}", "pw")).Append('\n');
        }
        var path = temp.WriteText("performance.csv", content.ToString());
        var stopwatch = Stopwatch.StartNew();

        var document = await _importer.ReadAsync(path);
        stopwatch.Stop();

        Assert.Equal(20_000, document.Rows.Count);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"Parsing took {stopwatch.Elapsed}.");
    }

    [Fact]
    public void KnownFormatNormalizesHeadersAndAllowsTrailingEmptyColumns()
    {
        var headers = KnownHeaders.ToArray();
        headers[0] = "  G2G   Code\tID ";
        headers[9] = "date of birth (eg. 01 Jan 2020)";
        var withEmptyColumns = headers.Concat(["", " \t"]).ToArray();
        var document = new CsvDocument(withEmptyColumns, [], ',');

        var mapping = _importer.DetectKnownFormat(document);

        Assert.NotNull(mapping);
        Assert.Equal(KnownFields.Concat([ImportField.Ignore, ImportField.Ignore]), mapping);
    }

    [Fact]
    public void KnownFormatRejectsUnknownDuplicateAndInteriorEmptyHeaders()
    {
        var unknown = KnownHeaders.Concat(["Unexpected"]).ToArray();
        var duplicate = KnownHeaders.ToArray();
        duplicate[0] = duplicate[1];
        var interiorEmpty = KnownHeaders.ToArray();
        interiorEmpty[3] = "";

        Assert.Null(_importer.DetectKnownFormat(new CsvDocument(unknown, [], ',')));
        Assert.Null(_importer.DetectKnownFormat(new CsvDocument(duplicate, [], ',')));
        Assert.Null(_importer.DetectKnownFormat(new CsvDocument(interiorEmpty, [], ',')));
    }

    [Fact]
    public void BuildPreviewValidatesMappingBeforeReadingRows()
    {
        var document = new CsvDocument(["Account ID", "Password"], [], ',');

        Assert.Throws<ArgumentException>(() => _importer.BuildPreview(document, [ImportField.Username], []));
        Assert.Throws<ArgumentException>(() => _importer.BuildPreview(
            document, [ImportField.Username, ImportField.Username], []));
        var error = Assert.Throws<RamException>(() => _importer.BuildPreview(
            document, [ImportField.Ignore, ImportField.Ignore], []));
        Assert.Equal(ErrorCode.Unknown, error.Code);
        Assert.Equal("Es ist keine Spalte für den Benutzernamen zugeordnet.", error.Message);
    }

    [Fact]
    public async Task CarriageReturnLineEndingsKeepPhysicalLineNumbers()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteText("cr.csv", KnownHeaderLine() + "\r" +
            KnownRow("user_one") + "\r" + KnownRow("user_two"));

        var document = await _importer.ReadAsync(path);

        Assert.Equal([2, 3], document.Rows.Select(row => row.LineNumber));
    }

    private async Task<RamException> AssertRamException(string path)
    {
        var error = await Assert.ThrowsAsync<RamException>(() => _importer.ReadAsync(path));
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
        Assert.False(string.IsNullOrWhiteSpace(error.Hint));
        return error;
    }

    private static string KnownHeaderLine(char delimiter = ',') => string.Join(delimiter, KnownHeaders);

    private static string KnownRow(
        string username,
        string password = "",
        string? firstName = null,
        string? lastName = null,
        string? secretAnswer = null,
        string? note = null)
    {
        var cells = new string[13];
        cells[1] = username;
        cells[2] = password;
        cells[5] = secretAnswer ?? "";
        cells[6] = firstName ?? "";
        cells[7] = lastName ?? "";
        cells[12] = note ?? "";
        return CsvLine(',', cells);
    }

    private static string CsvLine(char delimiter, params string[] cells) =>
        string.Join(delimiter, cells.Select(cell => EncodeField(cell ?? "", delimiter)));

    private static string EncodeField(string value, char delimiter)
    {
        if (value.IndexOfAny([delimiter, '"', '\r', '\n']) < 0)
        {
            return value;
        }
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            DirectoryPath = Path.Combine(Path.GetTempPath(), "Ram.Import.Tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(DirectoryPath);
        }

        public string DirectoryPath { get; }

        public string WriteText(string name, string content) =>
            WriteBytes(name, new UTF8Encoding(false).GetBytes(content));

        public string WriteBytes(string name, byte[] bytes)
        {
            var path = Path.Combine(DirectoryPath, name);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        public void Dispose() => Directory.Delete(DirectoryPath, true);
    }
}
