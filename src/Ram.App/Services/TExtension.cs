using System.ComponentModel;
using System.Globalization;
using System.Windows.Data;
using Ram.Core;

namespace Ram.App.Services;

/// <summary>Translated text in XAML: Text="{l:T 'Sign in'}". Follows a language change at once.</summary>
public sealed class TExtension : Binding
{
    public TExtension(string text) : base(nameof(LanguageSource.Language))
    {
        Source = LanguageSource.Instance;
        Mode = BindingMode.OneWay;
        Converter = Translator.Instance;
        ConverterParameter = text;
    }

    private sealed class Translator : IValueConverter
    {
        public static readonly Translator Instance = new();
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => L.T((string)parameter);
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}

public sealed class LanguageSource : INotifyPropertyChanged
{
    public static readonly LanguageSource Instance = new();
    private LanguageSource() => L.Changed += () => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Language => L.Language;
}
