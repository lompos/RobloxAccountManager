using System.Globalization;
using Ram.Core;

namespace Ram.Roblox;

/// <summary>Recognizes the small set of Roblox links that can be used as launch targets.</summary>
public sealed class LaunchTargetParser : ILaunchTargetParser
{
    public LaunchTarget? Parse(string? text, string? jobId = null)
    {
        try
        {
            return ParseCore(text, jobId);
        }
        catch
        {
            // Pasted links are untrusted input; malformed input simply is not a target.
            return null;
        }
    }

    private static LaunchTarget? ParseCore(string? text, string? jobId)
    {
        var value = text?.Trim();
        if (value is not null && value.StartsWith("roblox-player:", StringComparison.OrdinalIgnoreCase))
            return null;

        var jobText = jobId?.Trim();
        if (!string.IsNullOrEmpty(jobText))
        {
            var jobLink = ParseLinkOnly(jobText);
            if (jobLink?.Kind == LaunchTargetKind.PrivateServer)
                return jobLink;
        }

        if (string.IsNullOrEmpty(value))
            return null;

        LaunchTarget? result;
        if (IsDigits(value))
        {
            if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var placeId) || placeId <= 0)
                return null;
            result = new LaunchTarget { Kind = LaunchTargetKind.Place, PlaceId = placeId };
        }
        else if (value.StartsWith("roblox://", StringComparison.OrdinalIgnoreCase))
        {
            result = ParseRoblox(value);
        }
        else
        {
            result = ParseWeb(value);
        }

        if (result is null)
            return null;
        if (string.IsNullOrEmpty(jobText))
            return result;
        if (!Guid.TryParse(jobText, out _))
            return null;
        return result.Kind == LaunchTargetKind.Place
            ? result with { Kind = LaunchTargetKind.Server, JobId = jobText }
            : result;
    }

    private static LaunchTarget? ParseLinkOnly(string value)
    {
        if (value.StartsWith("roblox-player:", StringComparison.OrdinalIgnoreCase))
            return null;
        return value.StartsWith("roblox://", StringComparison.OrdinalIgnoreCase)
            ? ParseRoblox(value)
            : ParseWeb(value);
    }

    private static LaunchTarget? ParseWeb(string value)
    {
        if (value.StartsWith("//", StringComparison.Ordinal))
            value = "https:" + value;
        else if (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                 !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            value = "https://" + value;

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
            !IsRobloxHost(uri.Host))
            return null;

        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Decode)
            .ToArray();
        if (segments.Length > 1 && IsLanguage(segments[0]))
            segments = segments.Skip(1).ToArray();
        if (segments.Length == 0)
            return null;

        var query = ParseQuery(uri.Query);
        if (segments[0].Equals("games", StringComparison.OrdinalIgnoreCase))
        {
            if (segments.Length > 1 && segments[1].Equals("start", StringComparison.OrdinalIgnoreCase))
                return ParseStart(query);
            if (segments.Length > 1 && TryPositiveId(segments[1], out var placeId))
                return ParseGame(placeId, query);
            return null;
        }

        if ((segments[0].Equals("share", StringComparison.OrdinalIgnoreCase) ||
             segments[0].Equals("share-links", StringComparison.OrdinalIgnoreCase)) && segments.Length == 1)
            return ParseShare(query);

        if (segments[0].Equals("users", StringComparison.OrdinalIgnoreCase) &&
            segments.Length >= 3 && segments[2].Equals("profile", StringComparison.OrdinalIgnoreCase) &&
            TryPositiveId(segments[1], out var userId))
            return new LaunchTarget { Kind = LaunchTargetKind.FollowUser, FollowUserId = userId };
        return null;
    }

    private static LaunchTarget? ParseRoblox(string value)
    {
        var rest = value["roblox://".Length..].TrimStart('/');
        if (rest.StartsWith("experiences/start", StringComparison.OrdinalIgnoreCase))
        {
            var question = rest.IndexOf('?');
            var path = question < 0 ? rest : rest[..question];
            if (!path.TrimEnd('/').Equals("experiences/start", StringComparison.OrdinalIgnoreCase))
                return null;
            return ParseStart(ParseQuery(question < 0 ? "" : rest[(question + 1)..]), custom: true);
        }

        var query = ParseQuery(rest);
        if (query.TryGetValue("userId", out var userIdText) && TryPositiveId(userIdText, out var userId))
            return new LaunchTarget { Kind = LaunchTargetKind.FollowUser, FollowUserId = userId };
        if (query.ContainsKey("placeId"))
            return ParseStart(query, custom: true);
        return null;
    }

    private static LaunchTarget? ParseGame(long placeId, IReadOnlyDictionary<string, string> query)
    {
        if (TryNonEmpty(query, "privateServerLinkCode", out var linkCode))
            return new LaunchTarget
            {
                Kind = LaunchTargetKind.PrivateServer,
                PlaceId = placeId,
                LinkCode = linkCode,
            };
        if (TryJobId(query, out var jobId))
            return new LaunchTarget
            {
                Kind = LaunchTargetKind.Server,
                PlaceId = placeId,
                JobId = jobId,
            };
        return new LaunchTarget { Kind = LaunchTargetKind.Place, PlaceId = placeId };
    }

    private static LaunchTarget? ParseStart(
        IReadOnlyDictionary<string, string> query,
        bool custom = false)
    {
        if (!query.TryGetValue("placeId", out var placeText) || !TryPositiveId(placeText, out var placeId))
            return null;
        if (custom && (TryNonEmpty(query, "linkCode", out var linkCode) ||
                       TryNonEmpty(query, "privateServerLinkCode", out linkCode)))
            return new LaunchTarget
            {
                Kind = LaunchTargetKind.PrivateServer,
                PlaceId = placeId,
                LinkCode = linkCode,
            };
        if (TryJobId(query, out var jobId))
            return new LaunchTarget
            {
                Kind = LaunchTargetKind.Server,
                PlaceId = placeId,
                JobId = jobId,
            };
        return new LaunchTarget { Kind = LaunchTargetKind.Place, PlaceId = placeId };
    }

    private static LaunchTarget? ParseShare(IReadOnlyDictionary<string, string> query)
    {
        if (!query.TryGetValue("type", out var type) ||
            !type.Equals("Server", StringComparison.OrdinalIgnoreCase) ||
            !TryNonEmpty(query, "code", out var code))
            return null;
        return new LaunchTarget
        {
            Kind = LaunchTargetKind.PrivateServer,
            PlaceId = 0,
            ShareCode = code,
        };
    }

    private static bool TryJobId(IReadOnlyDictionary<string, string> query, out string jobId)
    {
        if (query.TryGetValue("gameInstanceId", out var instance) && Guid.TryParse(instance, out _))
        {
            jobId = instance;
            return true;
        }
        if (query.TryGetValue("gameId", out var game) && Guid.TryParse(game, out _))
        {
            jobId = game;
            return true;
        }
        jobId = "";
        return false;
    }

    private static bool TryNonEmpty(
        IReadOnlyDictionary<string, string> query,
        string name,
        out string value)
    {
        if (query.TryGetValue(name, out value!) && !string.IsNullOrWhiteSpace(value))
            return true;
        value = "";
        return false;
    }

    private static bool TryPositiveId(string? text, out long id) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;

    private static bool IsDigits(string value)
    {
        if (value.Length == 0)
            return false;
        foreach (var c in value)
            if (c is < '0' or > '9')
                return false;
        return true;
    }

    private static bool IsRobloxHost(string host)
    {
        host = host.TrimEnd('.');
        return host.Equals("roblox.com", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLanguage(string segment)
    {
        var parts = segment.Split('-');
        if (parts[0].Length != 2 || !parts[0].All(IsAsciiLetter))
            return false;
        return parts.Skip(1).All(part => part.Length > 0 && part.All(c => IsAsciiLetter(c) || char.IsAsciiDigit(c)));
    }

    private static bool IsAsciiLetter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    private static Dictionary<string, string> ParseQuery(string? query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query))
            return result;
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            var key = Decode(equals < 0 ? part : part[..equals]);
            var value = Decode(equals < 0 ? "" : part[(equals + 1)..]);
            if (!result.ContainsKey(key))
                result[key] = value;
        }
        return result;
    }

    private static string Decode(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value.Replace("+", " "));
        }
        catch (UriFormatException)
        {
            return value;
        }
    }
}
