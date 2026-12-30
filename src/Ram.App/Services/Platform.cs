using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Ram.Core;

namespace Ram.App.Services;

public static class AppPaths
{
    /// <summary>Set only by tests, so they never touch real data.</summary>
    private static readonly string? TestFolder = Environment.GetEnvironmentVariable("RAM_DATA_FOLDER");

    public static string InstanceName => TestFolder is null ? "RobloxAccountManager" : "RobloxAccountManager.Test";

    public static string DataFolder { get; } = Directory.CreateDirectory(TestFolder ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RobloxAccountManager")).FullName;

    /// <summary>Where Roblox keeps its settings.</summary>
    public static string RobloxFolder => TestFolder is null
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox")
        : Path.Combine(TestFolder, "Roblox");

    public static string ImageCache => Path.Combine(DataFolder, "images");
    public static string BrowserFolder => Path.Combine(DataFolder, "browser");
    public static string LanguageFile => Path.Combine(DataFolder, "language.txt");
    public static string LogFile => Path.Combine(DataFolder, "app.log");

    public static RobloxConfig LoadRobloxConfig() => RobloxConfig.Load(
        Path.Combine(DataFolder, "roblox.json"), Path.Combine(AppContext.BaseDirectory, "roblox.json"));
}

/// <summary>
/// Small local log for troubleshooting. It writes the exception type and code locations only, never messages,
/// because messages could contain names, addresses or tickets.
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();

    public static void Error(string area, Exception e)
    {
        var code = e is RamException ram ? $" [{ram.Code}]" : "";
        if (e is System.Windows.Markup.XamlParseException xaml) code += $" [line {xaml.LineNumber}:{xaml.LinePosition}]";
        for (var inner = e.InnerException; inner is not null; inner = inner.InnerException) code += $" <- {inner.GetType().Name}";
        Write($"{area}: {e.GetType().Name}{code}{Environment.NewLine}{e.StackTrace}");
    }

    public static void Info(string text) => Write(text);

    private static void Write(string text)
    {
        try
        {
            lock (Gate)
            {
                var file = new FileInfo(AppPaths.LogFile);
                if (file.Exists && file.Length > 1_000_000) file.MoveTo(AppPaths.LogFile + ".old", overwrite: true);
                File.AppendAllText(AppPaths.LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Logging must never disturb the app.
        }
    }
}

/// <summary>Only one main window per user. A second start brings the first one to the front.</summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _show;
    private RegisteredWaitHandle? _wait;

    private SingleInstance(Mutex mutex, EventWaitHandle show) => (_mutex, _show) = (mutex, show);

    public static SingleInstance? TryAcquire(string name)
    {
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.Show");
        var mutex = new Mutex(false, $@"Local\{name}.Window", out var created);
        if (created) return new SingleInstance(mutex, show);
        show.Set();
        mutex.Dispose();
        show.Dispose();
        return null;
    }

    public void OnShowRequested(Action action) =>
        _wait = ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => action(), null, Timeout.Infinite, false);

    public void Dispose()
    {
        _wait?.Unregister(null);
        _show.Dispose();
        _mutex.Dispose();
    }
}

/// <summary>The language lives in a plain file, because it is needed before the encrypted settings can be read.</summary>
public static class AppLanguage
{
    public static void Load()
    {
        try
        {
            if (File.Exists(AppPaths.LanguageFile)) L.Language = File.ReadAllText(AppPaths.LanguageFile).Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // English is fine.
        ApplyCulture();
    }

    public static void Set(string language)
    {
        L.Language = language;
        ApplyCulture();
        try { File.WriteAllText(AppPaths.LanguageFile, language); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AppLog.Error("language", e); }
    }

    /// <summary>For texts that come from Windows components, such as the copy and paste menu.</summary>
    private static void ApplyCulture() =>
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = L.Culture;
}

public static class ThemeManager
{
    private static ResourceDictionary? _current;
    public static bool IsDark { get; private set; }

    public static void Apply(string theme)
    {
        IsDark = theme switch { "Dark" => true, "Light" => false, _ => SystemPrefersDark() };
        var app = Application.Current;
        app.ThemeMode = IsDark ? ThemeMode.Dark : ThemeMode.Light;
        var next = new ResourceDictionary { Source = new Uri($"/RobloxAccountManager;component/Themes/{(IsDark ? "Dark" : "Light")}.xaml", UriKind.Relative) };
        var merged = app.Resources.MergedDictionaries;
        merged.Add(next); // Added last, so our colours win over the Fluent defaults.
        if (_current is not null) merged.Remove(_current);
        _current = next;
    }

    private static bool SystemPrefersDark() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;
}

public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(AppPaths.InstanceName, $"\"{Environment.ProcessPath}\" --minimized");
        else key.DeleteValue(AppPaths.InstanceName, throwOnMissingValue: false);
    }
}

/// <summary>Copies secrets without leaving them in the Windows clipboard history, and clears them after 30 seconds.</summary>
public static class SecretClipboard
{
    private static DispatcherTimer? _timer;

    public static void Copy(string value)
    {
        var data = new DataObject();
        data.SetText(value);
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream([1]));
        data.SetData("CanIncludeInClipboardHistory", new MemoryStream(new byte[4]));
        data.SetData("CanUploadToCloudClipboard", new MemoryStream(new byte[4]));
        Clipboard.SetDataObject(data, copy: true);

        _timer?.Stop();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _timer.Tick += (_, _) =>
        {
            _timer!.Stop();
            try
            {
                if (Clipboard.ContainsText() && Clipboard.GetText() == value) Clipboard.Clear();
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // Another program is using the clipboard right now.
            }
        };
        _timer.Start();
    }
}

public static class VisualHelper
{
    public static T? FindParent<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null and not T)
            element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        return element as T;
    }
}
