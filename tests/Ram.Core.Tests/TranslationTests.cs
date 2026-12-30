using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Ram.Core;

namespace Ram.Core.Tests;

public sealed class TranslationTests : IDisposable
{
    private static readonly Regex Hole = new(@"\{([^{}:]+)(:[^{}]*)?\}");

    public void Dispose() => L.Language = "en";

    [Fact]
    public void English_is_the_default()
    {
        Assert.Equal("en", L.Language);
        Assert.Equal("Cancel", L.T("Cancel"));
        L.Language = "something else";
        Assert.Equal("en", L.Language);
    }

    [Fact]
    public void German_texts_values_and_dates()
    {
        L.Language = "de";
        Assert.Equal("Abbrechen", L.T("Cancel"));
        Assert.Equal("Verbindung getrennt. Verbindet in 3 Sekunden neu.", L.F($"Disconnected. Reconnecting in {3} seconds."));
        Assert.Equal("31.12.2026", L.Date(new DateTime(2026, 12, 31)));
        L.Language = "en";
        Assert.Equal("Dec 31, 2026", L.Date(new DateTime(2026, 12, 31)));
    }

    [Fact]
    public void A_text_without_translation_stays_english()
    {
        L.Language = "de";
        Assert.Equal("Not translated at all", L.T("Not translated at all"));
    }

    [Fact]
    public void Every_text_of_the_app_has_a_german_translation_and_none_is_left_over()
    {
        var used = UsedTexts();
        var known = KnownTexts();
        Assert.True(used.Count > 300, $"Only {used.Count} texts found, the search is probably broken.");
        Assert.Empty(used.Except(known.Keys));
        Assert.Empty(known.Keys.Except(used));
    }

    [Fact]
    public void Translations_use_the_same_values()
    {
        foreach (var (english, german) in KnownTexts())
            Assert.Equal(Hole.Matches(english).Select(m => m.Value).Order(), Hole.Matches(german).Select(m => m.Value).Order());
    }

    private static HashSet<string> UsedTexts()
    {
        var texts = new HashSet<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root(), "src"), "*.*", SearchOption.AllDirectories))
        {
            if (Regex.IsMatch(file, @"[\\/](obj|bin)[\\/]") || Path.GetFileName(file) is "German.cs" or "L.cs" or "TExtension.cs") continue;
            if (file.EndsWith(".xaml"))
                foreach (Match m in Regex.Matches(File.ReadAllText(file), @"\{l:T '([^']*)'\}")) texts.Add(m.Groups[1].Value);
            if (!file.EndsWith(".cs")) continue;
            var code = File.ReadAllText(file);
            foreach (Match m in Regex.Matches(code, @"L\.T\(""([^""]*)""\)")) texts.Add(m.Groups[1].Value);
            foreach (Match m in Regex.Matches(code, @"L\.F\(\$""([^""]*)""\)"))
            {
                var number = 0;
                texts.Add(Hole.Replace(m.Groups[1].Value, h => $"{{{number++}{h.Groups[2].Value}}}"));
            }
            // Anything else inside L.T or L.F could not be checked.
            Assert.DoesNotMatch(@"\bL\.T\((?!"")|\bL\.F\((?!\$"")", code);
        }
        return texts;
    }

    private static Dictionary<string, string> KnownTexts() =>
        Regex.Matches(File.ReadAllText(Path.Combine(Root(), "src", "Ram.Core", "German.cs")), @"\[""([^""]*)""\] = ""([^""]*)"",")
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);

    private static string Root([CallerFilePath] string file = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", ".."));
}