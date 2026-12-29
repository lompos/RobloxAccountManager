using Ram.Core;

namespace Ram.Import.Tests;

/// <summary>Difficult files that are easy to get wrong. Invented data only.</summary>
public sealed class ReviewTests : IDisposable
{
    private const string Header = "G2G Code ID,Account ID,Password,Character ID,Secret Question,Secret Answer,First Name,Last Name,Account Country,Date of Birth (eg. 01 Jan 2020),Account Email,Email Password,Additional Note";
    private readonly string _file = Path.GetTempFileName();
    private readonly CsvImporter _importer = new();

    public void Dispose() => File.Delete(_file);

    private async Task<ImportPreview> PreviewAsync(string text)
    {
        File.WriteAllText(_file, text);
        var document = await _importer.ReadAsync(_file);
        return _importer.BuildPreview(document, _importer.DetectKnownFormat(document)!, []);
    }

    [Fact]
    public async Task Missing_quote_before_a_row_with_quotes_never_merges_accounts()
    {
        var preview = await PreviewAsync(string.Join("\r\n", Header,
            "1,'alpha_1,pw-a",
            "2,'bravo_2,\"pw-b",
            "3,'charlie_3,pw-c",
            "4,'delta_4,\"pw,d\",,,,,,,,,,note",
            "5,'echo_5,pw-e"));

        Assert.Equal(["alpha_1", "charlie_3", "delta_4", "echo_5"], preview.Rows.Where(r => r.State == ImportRowState.New).Select(r => r.Username));
        Assert.Equal(["pw-a", "pw-c", "pw,d", "pw-e"], preview.Rows.Where(r => r.State == ImportRowState.New).Select(r => r.Secrets.Password));
        Assert.Equal(3, Assert.Single(preview.Rows, r => r.State == ImportRowState.Invalid).LineNumber);
        Assert.Equal([2, 4, 5, 6], preview.Rows.Where(r => r.State == ImportRowState.New).Select(r => r.LineNumber));
    }

    [Fact]
    public async Task Rows_of_quoted_empty_cells_are_skipped()
    {
        var empty = string.Join(",", Enumerable.Repeat("\"\"", 13));
        var preview = await PreviewAsync($"{Header}\n{empty}\n\"1\",\"'alpha_1\",\"pw\"\n{empty}\n");
        Assert.Equal("alpha_1", Assert.Single(preview.Rows).Username);
    }

    [Theory]
    [InlineData("12345678901234567890123456789012345")]
    [InlineData("0000123")]
    [InlineData("1.0")]
    [InlineData("+491701234")]
    [InlineData("=1+1")]
    [InlineData("'quoted")]
    [InlineData("01 Jan 2020")]
    [InlineData("TRUE")]
    [InlineData("1,5")]
    [InlineData("a\"b")]
    [InlineData(" lead and trail ")]
    [InlineData("pässwörd€😀")]
    [InlineData("%TEMP%\\n\\t")]
    public async Task Password_survives_exactly(string password)
    {
        var quoted = "\"" + password.Replace("\"", "\"\"") + "\"";
        var preview = await PreviewAsync($"{Header}\n1,'alpha_1,{quoted},,,,,,,,,{quoted},\n");
        var row = Assert.Single(preview.Rows);
        Assert.Equal(password, row.Secrets.Password);
        Assert.Equal(password, row.Secrets.EmailPassword);
    }

    [Fact]
    public async Task Every_row_with_a_stray_quote_is_reported_quickly()
    {
        var rows = Enumerable.Range(0, 20_000).Select(i => $"{i},user_{i},\"pw{i}");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var preview = await PreviewAsync(Header + "\n" + string.Join("\n", rows));
        Assert.Equal(20_000, preview.InvalidCount);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"Took {watch.Elapsed}");
    }
}