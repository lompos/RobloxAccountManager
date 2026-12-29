using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Ram.Core;

namespace Ram.Roblox;

/// <summary>Roblox web API client. Sensitive values are deliberately kept out of error text.</summary>
public sealed class RobloxApi : IRobloxApi, IDisposable
{
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1.5)];
    private static readonly TimeSpan ServerCacheLifetime = TimeSpan.FromSeconds(30);

    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(20);

    private readonly RobloxConfig _config;
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<Guid, string> _csrfTokens = new();
    private readonly ConcurrentDictionary<ServerCacheKey, ServerCacheEntry> _serverCache = new();
    private readonly string _searchSessionId = Guid.NewGuid().ToString("N");

    public RobloxApi(RobloxConfig config)
        : this(config, CreateProductionHandler())
    {
    }

    internal RobloxApi(RobloxConfig config, HttpMessageHandler handler, TimeProvider? time = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        ArgumentNullException.ThrowIfNull(handler);
        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan, // SendAsync limits every attempt itself.
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("RobloxAccountManager/1.0");
        _time = time ?? TimeProvider.System;
    }

    public void Dispose() => _http.Dispose();

    public async Task<RobloxUser> GetAuthenticatedUserAsync(
        RobloxSession session,
        CancellationToken ct = default)
    {
        var response = await SendAsync(
            HttpMethod.Get, _config.AuthenticatedUserUrl, session, null, ct: ct).ConfigureAwait(false);
        using var document = ParseObject(response);
        var root = document.RootElement;
        var name = ReadString(root, "name") ?? "";
        return new RobloxUser(
            ReadInt64(root, "id") ?? 0,
            name,
            ReadString(root, "displayName") ?? name);
    }

    public async Task<string> GetAuthTicketAsync(
        RobloxSession session,
        CancellationToken ct = default)
    {
        var response = await SendAsync(
            HttpMethod.Post,
            _config.AuthTicketUrl,
            session,
            "",
            isTicket: true,
            ct: ct).ConfigureAwait(false);
        var ticket = response.Header("rbx-authentication-ticket");
        if (string.IsNullOrWhiteSpace(ticket))
            throw Changed();
        return ticket;
    }

    public async Task<LaunchTarget> ResolveTargetAsync(
        RobloxSession session,
        LaunchTarget target,
        CancellationToken ct = default)
    {
        if (target.Kind != LaunchTargetKind.PrivateServer || string.IsNullOrEmpty(target.ShareCode))
            return target;

        var body = JsonSerializer.Serialize(new { linkId = target.ShareCode, linkType = "Server" });
        var response = await SendAsync(
            HttpMethod.Post,
            _config.ShareLinkUrl,
            session,
            body,
            allowNotFound: true,
            ct: ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw PrivateServerUnavailable();

        using var document = ParseObject(response);
        if (!document.RootElement.TryGetProperty("privateServerInviteData", out var data) ||
            data.ValueKind != JsonValueKind.Object)
            throw PrivateServerUnavailable();

        var status = ReadString(data, "status");
        var placeId = ReadInt64(data, "placeId");
        var linkCode = ReadString(data, "linkCode");
        if (!string.Equals(status, "Valid", StringComparison.Ordinal) ||
            placeId is null or <= 0 || string.IsNullOrEmpty(linkCode))
            throw PrivateServerUnavailable();

        return target with
        {
            PlaceId = placeId.Value,
            LinkCode = linkCode,
            ShareCode = null,
        };
    }

    public async Task<IReadOnlyList<UserPresence>> GetPresenceAsync(
        RobloxSession session,
        IReadOnlyCollection<long> userIds,
        CancellationToken ct = default)
    {
        var result = new List<UserPresence>();
        if (userIds is null || userIds.Count == 0)
            return result;

        var ids = userIds.ToArray();
        for (var offset = 0; offset < ids.Length; offset += 50)
        {
            var chunk = ids.Skip(offset).Take(50).ToArray();
            var body = JsonSerializer.Serialize(new { userIds = chunk });
            var response = await SendAsync(
                HttpMethod.Post, _config.PresenceUrl, session, body, ct: ct).ConfigureAwait(false);
            using var document = ParseObject(response);
            var presences = ArrayProperty(document.RootElement, "userPresences");
            if (presences is not { } array)
                continue;
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var userId = ReadInt64(item, "userId");
                if (userId is null)
                    continue;
                var type = ReadInt32(item, "userPresenceType") ?? -1;
                var kind = type is >= 0 and <= 3 ? (PresenceKind)type : PresenceKind.Unknown;
                var placeId = ReadInt64(item, "placeId") ?? ReadInt64(item, "rootPlaceId");
                result.Add(new UserPresence(userId.Value, kind, placeId, ReadString(item, "gameId")));
            }
        }
        return result;
    }

    public async Task<RobloxUser?> FindUserAsync(
        string username,
        CancellationToken ct = default)
    {
        var body = JsonSerializer.Serialize(new { usernames = new[] { username }, excludeBannedUsers = false });
        var response = await SendAsync(
            HttpMethod.Post, _config.UsernamesUrl, null, body, ct: ct).ConfigureAwait(false);
        using var document = ParseObject(response);
        var data = ArrayProperty(document.RootElement, "data");
        if (data is not { } array || array.GetArrayLength() == 0)
            return null;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            var name = ReadString(item, "name") ?? "";
            return new RobloxUser(
                ReadInt64(item, "id") ?? 0,
                name,
                ReadString(item, "displayName") ?? name);
        }
        return null;
    }

    public async Task<IReadOnlyDictionary<long, string>> GetAvatarUrlsAsync(
        IReadOnlyCollection<long> userIds,
        CancellationToken ct = default) =>
        await GetThumbnailsAsync(userIds, _config.AvatarUrl, "{userIds}", ct).ConfigureAwait(false);

    public async Task<GameInfo?> GetGameByPlaceAsync(
        long placeId,
        CancellationToken ct = default)
    {
        var universeUrl = _config.PlaceUniverseUrl.Replace(
            "{placeId}", placeId.ToString(CultureInfo.InvariantCulture));
        var universeResponse = await SendAsync(
            HttpMethod.Get, universeUrl, null, null, allowNotFound: true, ct: ct).ConfigureAwait(false);
        if (universeResponse.StatusCode == HttpStatusCode.NotFound)
            return null;

        long? universeId;
        using (var document = ParseObject(universeResponse))
            universeId = ReadInt64(document.RootElement, "universeId");
        if (universeId is null or <= 0)
            return null;

        var gamesUrl = _config.GamesUrl.Replace(
            "{universeIds}", universeId.Value.ToString(CultureInfo.InvariantCulture));
        var gamesResponse = await SendAsync(
            HttpMethod.Get, gamesUrl, null, null, ct: ct).ConfigureAwait(false);
        JsonElement game;
        using (var document = ParseObject(gamesResponse))
        {
            var data = ArrayProperty(document.RootElement, "data");
            if (data is not { } array)
                return null;
            game = default;
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    game = item.Clone();
                    break;
                }
            }
            if (game.ValueKind == JsonValueKind.Undefined)
                return null;
        }

        var id = ReadInt64(game, "id") ?? universeId.Value;
        var name = ReadString(game, "name") ?? "";
        var playing = ReadInt32(game, "playing") ?? 0;
        var icons = await GetIconsAsync([universeId.Value], ct).ConfigureAwait(false);
        return new GameInfo(id, placeId, name, icons.GetValueOrDefault(universeId.Value), playing);
    }

    private async Task<IReadOnlyDictionary<long, string>> GetIconsAsync(long[] universeIds, CancellationToken ct)
    {
        try
        {
            return await GetThumbnailsAsync(universeIds, _config.GameIconUrl, "{universeIds}", ct).ConfigureAwait(false);
        }
        catch (RamException)
        {
            // Missing icons must not make the games themselves unavailable.
            return new Dictionary<long, string>();
        }
    }

    public async Task<IReadOnlyList<GameInfo>> SearchGamesAsync(
        string query,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var url = _config.SearchUrl
            .Replace("{query}", Uri.EscapeDataString(query))
            .Replace("{sessionId}", _searchSessionId);
        var response = await SendAsync(
            HttpMethod.Get, url, null, null, ct: ct).ConfigureAwait(false);
        var games = new List<GameInfo>();
        using (var document = ParseObject(response))
        {
            var groups = ArrayProperty(document.RootElement, "searchResults");
            if (groups is not { } array)
                return games;
            foreach (var group in array.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Object ||
                    !string.Equals(ReadString(group, "contentGroupType"), "Game", StringComparison.OrdinalIgnoreCase))
                    continue;
                var contents = ArrayProperty(group, "contents");
                if (contents is not { } contentArray)
                    continue;
                foreach (var content in contentArray.EnumerateArray())
                {
                    if (content.ValueKind != JsonValueKind.Object)
                        continue;
                    var universeId = ReadInt64(content, "universeId");
                    if (universeId is null)
                        continue;
                    games.Add(new GameInfo(
                        universeId.Value,
                        ReadInt64(content, "rootPlaceId") ?? 0,
                        ReadString(content, "name") ?? "",
                        null,
                        ReadInt32(content, "playerCount") ?? 0));
                    if (games.Count == 24)
                        break;
                }
                if (games.Count == 24)
                    break;
            }
        }

        if (games.Count == 0)
            return games;
        var icons = await GetIconsAsync(games.Select(game => game.UniverseId).ToArray(), ct).ConfigureAwait(false);
        return games.Select(game => game with
        {
            IconUrl = icons.TryGetValue(game.UniverseId, out var icon) ? icon : null,
        }).ToArray();
    }

    public async Task<ServerPage> GetServersAsync(
        long placeId,
        bool smallestFirst,
        string? cursor = null,
        CancellationToken ct = default)
    {
        var key = new ServerCacheKey(placeId, smallestFirst, cursor);
        var now = _time.GetUtcNow();
        if (_serverCache.TryGetValue(key, out var cached) &&
            now >= cached.CreatedAt && now - cached.CreatedAt < ServerCacheLifetime)
            return cached.Page;

        var url = _config.ServersUrl
            .Replace("{placeId}", placeId.ToString(CultureInfo.InvariantCulture))
            .Replace("{sortOrder}", smallestFirst ? "Asc" : "Desc")
            .Replace("{cursor}", Uri.EscapeDataString(cursor ?? ""));
        var response = await SendAsync(
            HttpMethod.Get, url, null, null, ct: ct).ConfigureAwait(false);
        var servers = new List<ServerInfo>();
        string? nextCursor;
        using (var document = ParseObject(response))
        {
            nextCursor = ReadString(document.RootElement, "nextPageCursor");
            var data = ArrayProperty(document.RootElement, "data");
            if (data is { } array)
            {
                foreach (var item in array.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    var jobId = ReadString(item, "id");
                    if (string.IsNullOrEmpty(jobId))
                        continue;
                    servers.Add(new ServerInfo(
                        jobId,
                        ReadInt32(item, "playing") ?? 0,
                        ReadInt32(item, "maxPlayers") ?? 0,
                        ReadInt32(item, "ping"),
                        ReadDouble(item, "fps")));
                }
            }
        }
        var page = new ServerPage(servers, nextCursor);
        foreach (var old in _serverCache.Where(e => now - e.Value.CreatedAt >= ServerCacheLifetime))
            _serverCache.TryRemove(old.Key, out _);
        _serverCache[key] = new ServerCacheEntry(_time.GetUtcNow(), page);
        return page;
    }

    private async Task<IReadOnlyDictionary<long, string>> GetThumbnailsAsync(
        IReadOnlyCollection<long>? ids,
        string urlTemplate,
        string placeholder,
        CancellationToken ct)
    {
        var result = new Dictionary<long, string>();
        if (ids is null || ids.Count == 0)
            return result;
        var values = ids.ToArray();
        for (var offset = 0; offset < values.Length; offset += 100)
        {
            var chunk = values.Skip(offset).Take(100).ToArray();
            var url = urlTemplate.Replace(
                placeholder, string.Join(",", chunk.Select(id => id.ToString(CultureInfo.InvariantCulture))));
            var response = await SendAsync(
                HttpMethod.Get, url, null, null, ct: ct).ConfigureAwait(false);
            using var document = ParseObject(response);
            var data = ArrayProperty(document.RootElement, "data");
            if (data is not { } array)
                continue;
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !string.Equals(ReadString(item, "state"), "Completed", StringComparison.Ordinal))
                    continue;
                var targetId = ReadInt64(item, "targetId");
                var imageUrl = ReadString(item, "imageUrl");
                if (targetId is not null && !string.IsNullOrEmpty(imageUrl))
                    result[targetId.Value] = imageUrl;
            }
        }
        return result;
    }

    private async Task<ResponseData> SendAsync(
        HttpMethod method,
        string url,
        RobloxSession? session,
        string? body,
        bool isTicket = false,
        bool allowNotFound = false,
        CancellationToken ct = default)
    {
        var retry = 0;
        var csrfRetried = false;
        string? csrfToken = null;
        if (session is not null && _csrfTokens.TryGetValue(session.AccountId, out var cachedToken))
            csrfToken = cachedToken;

        while (true)
        {
            // HttpClient.Timeout ends with the headers, so the body needs a limit of its own.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(RequestTimeout);
            try
            {
                var requestUri = ValidateUrl(url);
                using var request = CreateRequest(method, requestUri, session, body, isTicket, csrfToken);
                using var response = await _http.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                await RenewFromSetCookieAsync(session, response, ct).ConfigureAwait(false);
                var data = await ReadResponseAsync(response, limit.Token).ConfigureAwait(false);

                if (method == HttpMethod.Post && data.StatusCode == HttpStatusCode.Forbidden && !csrfRetried &&
                    !(isTicket && IsChallenge(data)))
                {
                    var newToken = data.Header("x-csrf-token");
                    if (!string.IsNullOrWhiteSpace(newToken))
                    {
                        csrfToken = newToken;
                        csrfRetried = true;
                        if (session is not null)
                            _csrfTokens[session.AccountId] = newToken;
                        continue;
                    }
                }

                if (method == HttpMethod.Get && IsServerError(data.StatusCode) && retry < RetryDelays.Length)
                {
                    retry++;
                    await Task.Delay(RetryDelays[retry - 1], _time, ct).ConfigureAwait(false);
                    continue;
                }

                if (allowNotFound && data.StatusCode == HttpStatusCode.NotFound)
                    return data;
                ThrowForStatus(data, isTicket, session is not null);
                return data;
            }
            catch (HttpRequestException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            catch (HttpRequestException)
            {
                if (method == HttpMethod.Get && retry < RetryDelays.Length)
                {
                    retry++;
                    await Task.Delay(RetryDelays[retry - 1], _time, ct).ConfigureAwait(false);
                    continue;
                }
                throw NetworkUnavailable();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                if (method == HttpMethod.Get && retry < RetryDelays.Length)
                {
                    retry++;
                    await Task.Delay(RetryDelays[retry - 1], _time, ct).ConfigureAwait(false);
                    continue;
                }
                throw NetworkUnavailable();
            }
        }
    }

    private HttpRequestMessage CreateRequest(
        HttpMethod method,
        Uri uri,
        RobloxSession? session,
        string? body,
        bool isTicket,
        string? csrfToken)
    {
        var request = new HttpRequestMessage(method, uri);
        if (method == HttpMethod.Post)
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body ?? ""));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Content = content;
        }
        if (session is not null && HostMatches(uri.Host, "roblox.com"))
            request.Headers.TryAddWithoutValidation("Cookie", $"{_config.SessionCookieName}={session.Cookie}");
        if (method == HttpMethod.Post && !string.IsNullOrEmpty(csrfToken))
            request.Headers.TryAddWithoutValidation("x-csrf-token", csrfToken);
        if (isTicket)
            request.Headers.TryAddWithoutValidation("Referer", _config.Referer);
        return request;
    }

    private Uri ValidateUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !_config.AllowedHosts.Any(allowed => HostMatches(uri.Host, allowed)))
            throw Changed();
        return uri;
    }

    private static bool HostMatches(string host, string allowed)
    {
        if (string.IsNullOrWhiteSpace(allowed))
            return false;
        host = host.TrimEnd('.');
        allowed = allowed.Trim().TrimEnd('.');
        return host.Equals(allowed, StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith("." + allowed, StringComparison.OrdinalIgnoreCase);
    }

    private async Task RenewFromSetCookieAsync(
        RobloxSession? session,
        HttpResponseMessage response,
        CancellationToken ct)
    {
        if (session is null)
            return;
        foreach (var header in GetHeaders(response, "Set-Cookie"))
        {
            var pairEnd = header.IndexOf(';');
            var pair = pairEnd < 0 ? header : header[..pairEnd];
            var equals = pair.IndexOf('=');
            if (equals <= 0 ||
                !string.Equals(pair[..equals].Trim(), _config.SessionCookieName, StringComparison.OrdinalIgnoreCase))
                continue;
            var value = pair[(equals + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(value) || IsExpiredCookie(header))
                continue;
            await session.RenewAsync(value).ConfigureAwait(false);
        }
    }

    private bool IsExpiredCookie(string header)
    {
        var parts = header.Split(';');
        foreach (var part in parts.Skip(1))
        {
            var equals = part.IndexOf('=');
            var name = (equals < 0 ? part : part[..equals]).Trim();
            var value = equals < 0 ? "" : part[(equals + 1)..].Trim();
            if (name.Equals("Max-Age", StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxAge) && maxAge <= 0)
                return true;
            if (name.Equals("Expires", StringComparison.OrdinalIgnoreCase) &&
                DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires) &&
                expires <= _time.GetUtcNow())
                return true;
        }
        return false;
    }

    private static async Task<ResponseData> ReadResponseAsync(
        HttpResponseMessage response,
        CancellationToken ct)
    {
        var body = response.Content is null
            ? ""
            : await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in response.Headers)
            headers[header.Key] = header.Value.ToArray();
        if (response.Content is not null)
        {
            foreach (var header in response.Content.Headers)
            {
                if (headers.TryGetValue(header.Key, out var existing))
                    headers[header.Key] = [.. existing, .. header.Value];
                else
                    headers[header.Key] = header.Value.ToArray();
            }
        }
        return new ResponseData(response.StatusCode, body, headers);
    }

    private static IEnumerable<string> GetHeaders(HttpResponseMessage response, string name)
    {
        if (response.Headers.TryGetValues(name, out var values))
            foreach (var value in values)
                yield return value;
        if (response.Content is not null && response.Content.Headers.TryGetValues(name, out var contentValues))
            foreach (var value in contentValues)
                yield return value;
    }

    private void ThrowForStatus(ResponseData response, bool isTicket, bool hasSession)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized && hasSession)
            throw new RamException(
                ErrorCode.SessionExpired,
                "Die Roblox-Sitzung ist abgelaufen.",
                "Melde dich erneut bei Roblox an.");
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw RateLimited(response);
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            if (IsChallenge(response) || isTicket)
                throw VerificationRequired();
            throw Changed();
        }
        if (IsServerError(response.StatusCode))
            throw new RamException(
                ErrorCode.NetworkUnavailable,
                "Roblox antwortet gerade nicht.",
                "Versuche es später erneut.");
        if (response.StatusCode != HttpStatusCode.OK)
            throw Changed();
    }

    private RamException RateLimited(ResponseData response)
    {
        var seconds = ReadSeconds(response.Header("Retry-After"));
        if (seconds is null)
            seconds = ReadSeconds(response.Header("x-ratelimit-reset"));
        if (seconds is null)
        {
            var retryAfter = response.Header("Retry-After");
            if (retryAfter is not null && DateTimeOffset.TryParse(
                    retryAfter, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
                seconds = Math.Max(0, (date - _time.GetUtcNow()).TotalSeconds);
        }
        var retry = TimeSpan.FromSeconds(seconds ?? 30);
        return new RamException(
            ErrorCode.RateLimited,
            "Roblox hat zu viele Anfragen erhalten.",
            "Bitte warte einen Moment und versuche es erneut.")
        {
            RetryAfter = retry,
        };
    }

    private static double? ReadSeconds(string? value)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
            !double.IsFinite(seconds) || seconds < 0 || seconds > TimeSpan.MaxValue.TotalSeconds)
            return null;
        return seconds;
    }

    private static bool IsChallenge(ResponseData response) =>
        HasChallengeHeader(response) || ContainsChallengeMessage(response.Body);

    private static bool HasChallengeHeader(ResponseData response) =>
        response.Headers.Keys.Any(name => name.StartsWith("rblx-challenge-", StringComparison.OrdinalIgnoreCase));

    private static bool ContainsChallengeMessage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return ContainsChallengeMessage(document.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool ContainsChallengeMessage(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if ((property.Name.Equals("message", StringComparison.OrdinalIgnoreCase) ||
                     property.Name.Equals("errorMessage", StringComparison.OrdinalIgnoreCase) ||
                     property.Name.Equals("error", StringComparison.OrdinalIgnoreCase)) &&
                    property.Value.ValueKind == JsonValueKind.String &&
                    property.Value.GetString()?.Contains("challenge", StringComparison.OrdinalIgnoreCase) == true)
                    return true;
                if (ContainsChallengeMessage(property.Value))
                    return true;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                if (ContainsChallengeMessage(item))
                    return true;
        }
        return false;
    }

    private static bool IsServerError(HttpStatusCode status) => (int)status is >= 500 and <= 599;

    private static JsonDocument ParseObject(ResponseData response)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(response.Body);
        }
        catch (JsonException)
        {
            throw Changed();
        }
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw Changed();
        }
        return document;
    }

    private static JsonElement? ArrayProperty(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.Array)
            throw Changed();
        return value;
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long? ReadInt64(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
            return number;
        return null;
    }

    private static int? ReadInt32(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
            return number;
        return null;
    }

    private static double? ReadDouble(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String &&
            double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            return number;
        return null;
    }

    private static RamException NetworkUnavailable() => new(
        ErrorCode.NetworkUnavailable,
        "Roblox ist gerade nicht erreichbar.",
        "Prüfe deine Internetverbindung und versuche es erneut.");

    private static RamException VerificationRequired() => new(
        ErrorCode.VerificationRequired,
        "Roblox verlangt eine Bestätigung.",
        "Öffne den Account im Browserfenster der App und schließe die Prüfung ab.");

    private static RamException Changed() => new(
        ErrorCode.RobloxChanged,
        "Roblox hat eine unerwartete Antwort gesendet.",
        "Roblox hat vermutlich etwas geändert. Versuche es später erneut oder installiere eine neuere Version der App.");

    private static RamException PrivateServerUnavailable() => new(
        ErrorCode.PrivateServerUnavailable,
        "Der private Server ist nicht verfügbar.",
        "Prüfe den Einladungslink und versuche es erneut.");

    private static SocketsHttpHandler CreateProductionHandler() => new()
    {
        UseCookies = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(10),
    };

    private readonly record struct ServerCacheKey(long PlaceId, bool SmallestFirst, string? Cursor);

    private sealed record ServerCacheEntry(DateTimeOffset CreatedAt, ServerPage Page);

    private sealed class ResponseData
    {
        public ResponseData(
            HttpStatusCode statusCode,
            string body,
            IReadOnlyDictionary<string, string[]> headers)
        {
            StatusCode = statusCode;
            Body = body;
            Headers = headers;
        }

        public HttpStatusCode StatusCode { get; }
        public string Body { get; }
        public IReadOnlyDictionary<string, string[]> Headers { get; }

        public string? Header(string name) =>
            Headers.TryGetValue(name, out var values) && values.Length > 0 ? values[0] : null;
    }
}
