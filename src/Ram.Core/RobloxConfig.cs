using System.Text.Json;

namespace Ram.Core;

/// <summary>
/// Everything that Roblox may change: addresses, start parameters, process and lock names.
/// Defaults are here; roblox.json next to the program (or in the data folder) overrides single values.
/// </summary>
public sealed class RobloxConfig
{
    public string LoginUrl { get; set; } = "https://www.roblox.com/login";
    public string HomeUrlPattern { get; set; } = "https://www.roblox.com/home";
    public string SessionCookieName { get; set; } = ".ROBLOSECURITY";
    /// <summary>Input fields of the login page, used to prefill what the user stored.</summary>
    public string LoginUsernameSelector { get; set; } = "#login-username";
    public string LoginPasswordSelector { get; set; } = "#login-password";
    public string Referer { get; set; } = "https://www.roblox.com/";

    public string AuthenticatedUserUrl { get; set; } = "https://users.roblox.com/v1/users/authenticated";
    public string AuthTicketUrl { get; set; } = "https://auth.roblox.com/v1/authentication-ticket";
    public string UsernamesUrl { get; set; } = "https://users.roblox.com/v1/usernames/users";
    public string PresenceUrl { get; set; } = "https://presence.roblox.com/v1/presence/users";
    public string ShareLinkUrl { get; set; } = "https://apis.roblox.com/sharelinks/v1/resolve-link";
    public string PlaceUniverseUrl { get; set; } = "https://apis.roblox.com/universes/v1/places/{placeId}/universe";
    public string GamesUrl { get; set; } = "https://games.roblox.com/v1/games?universeIds={universeIds}";
    public string ServersUrl { get; set; } = "https://games.roblox.com/v1/games/{placeId}/servers/Public?sortOrder={sortOrder}&limit=100&cursor={cursor}";
    public string SearchUrl { get; set; } = "https://apis.roblox.com/search-api/omni-search?searchQuery={query}&sessionId={sessionId}&pageType=all";
    public string AvatarUrl { get; set; } = "https://thumbnails.roblox.com/v1/users/avatar-headshot?userIds={userIds}&size=150x150&format=Png&isCircular=false";
    public string GameIconUrl { get; set; } = "https://thumbnails.roblox.com/v1/games/icons?universeIds={universeIds}&size=150x150&format=Png&isCircular=false";

    /// <summary>Host suffixes the app may contact. Everything else is refused.</summary>
    public string[] AllowedHosts { get; set; } = ["roblox.com", "rbxcdn.com"];

    public string LaunchUri { get; set; } =
        "roblox-player:1+launchmode:play+gameinfo:{ticket}+launchtime:{launchTime}+placelauncherurl:{launcherUrl}" +
        "+browsertrackerid:{trackerId}+robloxLocale:en_us+gameLocale:en_us+channel:+LaunchExp:InApp";
    public string LaunchHomeUri { get; set; } =
        "roblox-player:1+launchmode:app+gameinfo:{ticket}+launchtime:{launchTime}" +
        "+browsertrackerid:{trackerId}+robloxLocale:en_us+gameLocale:en_us+channel:+LaunchExp:InApp";
    public string LauncherPlaceUrl { get; set; } = "https://www.roblox.com/Game/PlaceLauncher.ashx?request=RequestGame&browserTrackerId={trackerId}&placeId={placeId}&isPlayTogetherGame=false";
    public string LauncherServerUrl { get; set; } = "https://www.roblox.com/Game/PlaceLauncher.ashx?request=RequestGameJob&browserTrackerId={trackerId}&placeId={placeId}&gameId={jobId}&isPlayTogetherGame=false";
    public string LauncherPrivateUrl { get; set; } = "https://www.roblox.com/Game/PlaceLauncher.ashx?request=RequestPrivateGame&browserTrackerId={trackerId}&placeId={placeId}&accessCode=&linkCode={linkCode}";
    public string LauncherFollowUrl { get; set; } = "https://www.roblox.com/Game/PlaceLauncher.ashx?request=RequestFollowUser&browserTrackerId={trackerId}&userId={userId}";

    public string PlayerProcessName { get; set; } = "RobloxPlayerBeta";
    public string PlayerProtocol { get; set; } = "roblox-player";
    public string TrayArgument { get; set; } = "--launch-to-tray";
    /// <summary>Object names Roblox uses to allow only one client. Whoever creates them first owns them.</summary>
    public string[] SingletonNames { get; set; } = ["ROBLOX_singletonEvent", "ROBLOX_singletonMutex"];
    /// <summary>Files shared by all clients, relative to %LocalAppData%\Roblox.</summary>
    public string[] SharedStorageFiles { get; set; } = [@"LocalStorage\RobloxCookies.dat", @"LocalStorage\appStorage.json"];

    /// <summary>Settings file of the player in %LocalAppData%\Roblox (not the one of Studio), and the name of the frame rate in it.</summary>
    public string SettingsFilePattern { get; set; } = @"^GlobalBasicSettings_(\d+)\.xml$";
    public string FrameRateSetting { get; set; } = "FramerateCap";

    /// <summary>Log folder relative to %LocalAppData%\Roblox, and the text patterns (regular expressions) of connection events.</summary>
    public string LogFolder { get; set; } = "logs";
    public string LogFilePattern { get; set; } = "*_Player_*.log";
    public string LogJoinedPattern { get; set; } = @"! Joining game '[^']*' place (\d+)";
    public string LogTeleportPattern { get; set; } = @"doTeleport:|SessionTransitionFSM\] Teleport";
    public string LogLeftPattern { get; set; } = @"leaveUGCGameInternal|returnToLuaApp: \(stage:UGCGame\)|SingleSurfaceApp\] shutDown:";
    /// <summary>Lines that only appear when the connection was lost or the server ended it.</summary>
    public string LogDisconnectPattern { get; set; } = @"(?:Disconnect reason received|Disconnection Notification\. Reason|Sending disconnect with reason)\s*:\s*(?<reason>-?\d+)|(?:Lost connection|has been disconnected) with reason(?:\s*:\s*(?<reason>\d+))?|Session Transition FSM: Error Occurred";
    /// <summary>The connection ended for any reason; the lines around it tell which one.</summary>
    public string LogConnectionEndPattern { get; set; } = @"Client:Disconnect";
    /// <summary>Reason codes that mean "the player left on purpose".</summary>
    public int[] LeftByUserReasons { get; set; } = [285];
    /// <summary>The account was opened somewhere else; rejoining would only throw out the other device.</summary>
    public int[] NoRejoinReasons { get; set; } = [264, 273];

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };

    /// <summary>Reads the first existing file. A damaged file is ignored in favour of the defaults.</summary>
    public static RobloxConfig Load(params string[] candidatePaths)
    {
        foreach (var path in candidatePaths)
        {
            try
            {
                if (File.Exists(path))
                    return JsonSerializer.Deserialize<RobloxConfig>(File.ReadAllText(path), Json) ?? new RobloxConfig();
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
            {
                // Next candidate, finally the defaults.
            }
        }
        return new RobloxConfig();
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);
}
