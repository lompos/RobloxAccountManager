using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Ram.Core;

namespace Ram.Guard;

/// <summary>
/// Sets the frame rate in the settings file of Roblox. The file also accepts values below the minimum of the Roblox menu.
/// Roblox reads it when a client starts and saves it when a client closes, so the value is checked before every launch.
/// </summary>
public sealed class FrameRateLimit(RobloxConfig config, string robloxFolder)
{
    /// <summary>What Roblox uses without an entry.</summary>
    private const int RobloxDefault = 60;
    private const int WriteAttempts = 5;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly object _sync = new();
    private readonly Regex _entry = new(
        $"(?<start><(?<type>int|int64|float|double) name=\"{Regex.Escape(config.FrameRateSetting)}\">)\\s*(?<value>-?\\d+)(?:\\.\\d+)?\\s*(?<end></\\k<type>>)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Writes the wanted limit, or brings back the value from before once the limit is turned off.
    /// Returns true when <paramref name="settings"/> changed and must be saved.
    /// </summary>
    public bool Apply(AppSettings settings, bool clientsRunning)
    {
        lock (_sync)
        {
            if (!settings.LimitFps && settings.FpsWritten.Count == 0) return false;
            try
            {
                var file = FindFile();
                if (file is null)
                {
                    if (!settings.LimitFps) return false;
                    throw new RamException(ErrorCode.Unknown, L.T("The FPS limit could not be set because Roblox has not saved any settings yet."),
                        L.T("Launch Roblox once. The limit then applies from the next launch."));
                }
                var text = Utf8.GetString(File.ReadAllBytes(file));
                var current = Read(text);

                if (settings.LimitFps)
                {
                    var changed = false;
                    // A client started with an older limit writes that one back when it closes. It is not a choice of the user.
                    if (current is null || !settings.FpsWritten.Contains(current.Value))
                    {
                        settings.FpsBefore = current ?? RobloxDefault;
                        changed = true;
                    }
                    if (current != settings.FpsLimit) Write(file, text, settings.FpsLimit);
                    if (settings.FpsWritten.Contains(settings.FpsLimit)) return changed;
                    settings.FpsWritten = [.. settings.FpsWritten, settings.FpsLimit];
                    return true;
                }

                if (current is { } value && settings.FpsWritten.Contains(value)) Write(file, text, settings.FpsBefore ?? RobloxDefault);
                // A client that is still open saves the limit once more when it closes.
                if (clientsRunning) return false;
                settings.FpsWritten = [];
                settings.FpsBefore = null;
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException or DecoderFallbackException or InvalidDataException)
            {
                throw new RamException(ErrorCode.Unknown, L.T("The FPS limit could not be set."),
                    L.T("Check whether another program is changing the Roblox settings, then launch again."), e);
            }
        }
    }

    private string? FindFile()
    {
        if (!Directory.Exists(robloxFolder)) return null;
        return Directory.GetFiles(robloxFolder)
            .Select(path => (Path: path, Match: Regex.Match(Path.GetFileName(path), config.SettingsFilePattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1))))
            .Where(f => f.Match.Success)
            .OrderByDescending(f => long.TryParse(f.Match.Groups[1].Value, out var version) ? version : 0)
            .Select(f => f.Path).FirstOrDefault();
    }

    private int? Read(string text) =>
        _entry.Match(text) is { Success: true } match && int.TryParse(match.Groups["value"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private void Write(string file, string text, int value)
    {
        string next;
        if (_entry.IsMatch(text))
        {
            next = _entry.Replace(text, m => $"{m.Groups["start"].Value}{value}{m.Groups["end"].Value}");
        }
        else
        {
            var end = text.IndexOf("</Properties>", StringComparison.Ordinal);
            if (end < 0) throw new InvalidDataException();
            next = text.Insert(end, $"\t<int name=\"{config.FrameRateSetting}\">{value}</int>\n\t\t");
        }
        // Never hand Roblox a damaged file, it would reset all settings.
        _ = XDocument.Parse(next.TrimStart('\uFEFF'));

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Replace(file, next);
                return;
            }
            catch (Exception e) when (attempt < WriteAttempts && (e is IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(100); // Roblox is saving right now.
            }
        }
    }

    /// <summary>Replaces the file in one step, so nobody ever sees half of it.</summary>
    private static void Replace(string file, string text)
    {
        var attributes = File.GetAttributes(file);
        var temporary = file + ".ram.tmp";
        try
        {
            File.WriteAllText(temporary, text, Utf8);
            if (attributes.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            File.Move(temporary, file, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
            if (attributes.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(file, attributes);
        }
    }
}