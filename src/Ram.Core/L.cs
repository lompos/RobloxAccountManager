using System.Globalization;

namespace Ram.Core;

/// <summary>
/// Texts for the user. The code contains the English text, <see cref="German"/> the translation.
/// A missing translation shows the English text.
/// </summary>
public static class L
{
    private static volatile bool _german;

    /// <summary>Raised on the thread that changed the language.</summary>
    public static event Action? Changed;

    /// <summary>"en" (default) or "de". Anything else counts as English.</summary>
    public static string Language
    {
        get => _german ? "de" : "en";
        set
        {
            if (_german == (value == "de")) return;
            _german = value == "de";
            Changed?.Invoke();
        }
    }

    public static CultureInfo Culture => CultureInfo.GetCultureInfo(_german ? "de-DE" : "en-US");

    public static string T(string english) => _german && German.Texts.TryGetValue(english, out var german) ? german : english;

    /// <summary>For texts with values: L.F($"{count} accounts") looks up "{0} accounts".</summary>
    public static string F(FormattableString english) => string.Format(Culture, T(english.Format), english.GetArguments());

    public static string Date(DateTime date) => date.ToString(_german ? "dd.MM.yyyy" : "MMM d, yyyy", Culture);
    public static string Date(DateTimeOffset date) => Date(date.DateTime);
}
