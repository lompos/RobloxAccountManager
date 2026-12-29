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
