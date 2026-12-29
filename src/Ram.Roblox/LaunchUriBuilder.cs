using System.Globalization;
using Ram.Core;

namespace Ram.Roblox;

/// <summary>Builds Roblox start URIs without ever logging the one-time ticket.</summary>
public sealed class LaunchUriBuilder(RobloxConfig config) : ILaunchUriBuilder
{
    private readonly RobloxConfig _config = config ?? throw new ArgumentNullException(nameof(config));

    public string Build(string ticket, LaunchTarget? target, long browserTrackerId, long launchTimeMs)
    {
        if (string.IsNullOrEmpty(ticket))
            throw InvalidTarget();
        ValidateTicket(ticket);

        string? launcherUrl = null;
        var template = _config.LaunchHomeUri;
        if (target is not null)
        {
            launcherUrl = BuildLauncher(target, browserTrackerId);
            template = _config.LaunchUri;
        }

        // Values are escaped in the launcher first, and the complete launcher is
        // escaped once more when it is embedded in the start URI.
        var escapedLauncher = launcherUrl is null ? "" : Uri.EscapeDataString(launcherUrl);
        return template
            .Replace("{launchTime}", launchTimeMs.ToString(CultureInfo.InvariantCulture))
            .Replace("{trackerId}", browserTrackerId.ToString(CultureInfo.InvariantCulture))
            .Replace("{launcherUrl}", escapedLauncher)
            .Replace("{ticket}", ticket);
    }

    private string BuildLauncher(LaunchTarget target, long browserTrackerId)
    {
        var tracker = Uri.EscapeDataString(browserTrackerId.ToString(CultureInfo.InvariantCulture));
        return target.Kind switch
        {
            LaunchTargetKind.Place => BuildPlaceLauncher(target, tracker),
            LaunchTargetKind.Server => BuildServerLauncher(target, tracker),
            LaunchTargetKind.PrivateServer => BuildPrivateLauncher(target, tracker),
            LaunchTargetKind.FollowUser => BuildFollowLauncher(target, tracker),
            _ => throw InvalidTarget(),
        };
    }

    private string BuildPlaceLauncher(LaunchTarget target, string tracker)
    {
        RequirePlace(target);
        return _config.LauncherPlaceUrl
            .Replace("{trackerId}", tracker)
            .Replace("{placeId}", Escape(target.PlaceId));
    }

    private string BuildServerLauncher(LaunchTarget target, string tracker)
    {
        RequirePlace(target);
        var jobId = RequireCode(target.JobId);
        return _config.LauncherServerUrl
            .Replace("{trackerId}", tracker)
            .Replace("{placeId}", Escape(target.PlaceId))
            .Replace("{jobId}", Uri.EscapeDataString(jobId));
    }

    private string BuildPrivateLauncher(LaunchTarget target, string tracker)
    {
        RequirePlace(target);
        var linkCode = RequireCode(target.LinkCode);
        return _config.LauncherPrivateUrl
            .Replace("{trackerId}", tracker)
            .Replace("{placeId}", Escape(target.PlaceId))
            .Replace("{accessCode}", "")
            .Replace("{linkCode}", Uri.EscapeDataString(linkCode));
    }

    private string BuildFollowLauncher(LaunchTarget target, string tracker)
    {
        if (target.FollowUserId is null or <= 0)
            throw InvalidTarget();
        return _config.LauncherFollowUrl
            .Replace("{trackerId}", tracker)
            .Replace("{userId}", Escape(target.FollowUserId.Value));
    }

    private static void RequirePlace(LaunchTarget target)
    {
        if (target.PlaceId <= 0)
            throw InvalidTarget();
    }

    private static string RequireCode(string? value)
    {
        if (string.IsNullOrEmpty(value))
            throw InvalidTarget();
        if (value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '"' or '\'' or '+'))
            throw InvalidTarget();
        return value;
    }

    private static string Escape(long value) => Uri.EscapeDataString(value.ToString(CultureInfo.InvariantCulture));

    private static void ValidateTicket(string ticket)
    {
        if (ticket.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '"' or '\'' or '+' or '#' or '%' or '{' or '}' or '\\'))
            throw new RamException(
                ErrorCode.RobloxChanged,
                "Das Roblox-Ticket enthält unerlaubte Zeichen.",
                "Roblox hat vermutlich etwas geändert. Versuche es später erneut oder installiere eine neuere Version der App.");
    }

    private static RamException InvalidTarget() => new(
        ErrorCode.InvalidTarget,
        "Das Startziel ist unvollständig oder ungültig.",
        "Wähle ein Spiel oder füge einen gültigen Roblox-Link ein.");
}
