using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Ram.Core;

namespace Ram.Roblox.Tests;

public sealed class RobloxApiTests
{
    [Fact]
    public async Task AuthenticatedUserUsesConfiguredUrlAndSessionCookie()
    {
        var handler = new FakeHttpMessageHandler(
            _ => FakeResponses.Json("{\"id\":42,\"name\":\"Roblox\",\"displayName\":\"Roblox User\"}"));
        using var api = RobloxTestFactory.CreateApi(handler);
        var session = RobloxTestFactory.Session();

        var user = await api.GetAuthenticatedUserAsync(session);

        Assert.Equal(new RobloxUser(42, "Roblox", "Roblox User"), user);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(new RobloxConfig().AuthenticatedUserUrl, request.Uri!.AbsoluteUri);
        Assert.Equal(".ROBLOSECURITY=TEST-COOKIE-1", request.Header("Cookie"));
    }

    [Fact]
    public async Task AuthTicketUsesPostRefererJsonContentAndResponseHeader()
    {
        var handler = new FakeHttpMessageHandler(
            _ => FakeResponses.WithHeader(
                FakeResponses.Empty(), "rbx-authentication-ticket", "TICKET-123"));
        using var api = RobloxTestFactory.CreateApi(handler);

        var ticket = await api.GetAuthTicketAsync(RobloxTestFactory.Session());

        Assert.Equal("TICKET-123", ticket);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(new RobloxConfig().AuthTicketUrl, request.Uri!.AbsoluteUri);
        Assert.Equal("", request.Body);
        Assert.Equal("application/json", request.Header("Content-Type"));
        Assert.Equal(new RobloxConfig().Referer, request.Header("Referer"));
    }

    [Fact]
    public async Task FindUserPostsUsernameAndReturnsNullForEmptyData()
    {
        var handler = new FakeHttpMessageHandler(
            _ => FakeResponses.Json("{\"data\":[{\"id\":1,\"name\":\"Roblox\",\"displayName\":\"Roblox\"}]}"),
            _ => FakeResponses.Json("{\"data\":[]}"));
        using var api = RobloxTestFactory.CreateApi(handler);

        var user = await api.FindUserAsync("Roblox");
        var missing = await api.FindUserAsync("Missing");

        Assert.Equal(new RobloxUser(1, "Roblox", "Roblox"), user);
        Assert.Null(missing);
        Assert.Equal(2, handler.Requests.Count);
        using var body = JsonDocument.Parse(handler.Requests[0].Body!);
        Assert.Equal("Roblox", body.RootElement.GetProperty("usernames")[0].GetString());
        Assert.False(body.RootElement.GetProperty("excludeBannedUsers").GetBoolean());
        Assert.Equal(new RobloxConfig().UsernamesUrl, handler.Requests[0].Uri!.AbsoluteUri);
    }

    [Fact]
    public async Task PresenceSplitsRequestsAndMapsTypesAndOptionalIds()
    {
        var ids = Enumerable.Range(1, 51).Select(i => (long)i).ToArray();
        var handler = new FakeHttpMessageHandler(
            _ => FakeResponses.Json(PresenceJson(ids.Take(50))),
            _ => FakeResponses.Json(PresenceJson(ids.Skip(50))));
        using var api = RobloxTestFactory.CreateApi(handler);

        var result = await api.GetPresenceAsync(RobloxTestFactory.Session(), ids);

        Assert.Equal(51, result.Count);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(50, JsonDocument.Parse(handler.Requests[0].Body!).RootElement.GetProperty("userIds").GetArrayLength());
        Assert.Equal(1, JsonDocument.Parse(handler.Requests[1].Body!).RootElement.GetProperty("userIds").GetArrayLength());
        Assert.Equal(PresenceKind.InGame, result[0].Kind);
        Assert.Equal("job-1", result[0].JobId);
        Assert.Equal(1001, result[0].PlaceId);
    }

    [Fact]
    public async Task AvatarUrlsSplitAndKeepOnlyCompletedImages()
    {
        var ids = Enumerable.Range(1, 101).Select(i => (long)i).ToArray();
        var handler = new FakeHttpMessageHandler(
            _ => FakeResponses.Json(AvatarJson(ids.Take(100), includePending: true)),
            _ => FakeResponses.Json(AvatarJson(ids.Skip(100))));
        using var api = RobloxTestFactory.CreateApi(handler);

        var result = await api.GetAvatarUrlsAsync(ids);

        Assert.Equal(100, result.Count);
        Assert.Equal(2, handler.Requests.Count);
        Assert.False(result.ContainsKey(1));
        Assert.Equal("https://img/2", result[2]);
        Assert.Contains("userIds=", handler.Requests[0].Uri!.Query);
        Assert.Contains("userIds=", handler.Requests[1].Uri!.Query);
    }

    [Fact]
    public async Task ServersUsesSortCursorAndCachesForThirtySeconds()
    {
        var time = new ManualTimeProvider();
        var handler = new FakeHttpMessageHandler(
            _ => FakeResponses.Json("{\"nextPageCursor\":\"next\",\"data\":[{\"id\":\"job-1\",\"maxPlayers\":35,\"playing\":4,\"fps\":59.9,\"ping\":75}]}"),
            _ => FakeResponses.Json("{\"data\":[]}"));
        using var api = RobloxTestFactory.CreateApi(handler, time: time);

        var first = await api.GetServersAsync(123, true, "next cursor");
        var cached = await api.GetServersAsync(123, true, "next cursor");

        Assert.Same(first, cached);
        Assert.Single(handler.Requests);
        Assert.Equal("job-1", first.Servers[0].JobId);
        Assert.Equal(4, first.Servers[0].Playing);
        Assert.Equal(59.9, first.Servers[0].Fps);
        Assert.Equal(75, first.Servers[0].Ping);
        Assert.Equal("next", first.NextCursor);
        Assert.Contains("sortOrder=Asc", handler.Requests[0].Uri!.Query);
        Assert.Contains("cursor=next%20cursor", handler.Requests[0].Uri!.Query);

        time.Advance(TimeSpan.FromSeconds(31));
        await api.GetServersAsync(123, true, "next cursor");
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ServersTreatsMissingOptionalValuesAsDefaults()
    {
        var handler = new FakeHttpMessageHandler(
            _ => FakeResponses.Json("{\"data\":[{\"id\":\"job-1\",\"maxPlayers\":35}]}"));
        using var api = RobloxTestFactory.CreateApi(handler);

        var page = await api.GetServersAsync(123, false);

        Assert.Equal(0, page.Servers[0].Playing);
        Assert.Null(page.Servers[0].Fps);
        Assert.Null(page.Servers[0].Ping);
        Assert.Null(page.NextCursor);
        Assert.Contains("sortOrder=Desc", handler.Requests[0].Uri!.Query);
    }

    [Fact]
    public async Task GameByPlaceLoadsUniverseGameAndIcon()
    {
        var handler = new FakeHttpMessageHandler(
            _ => FakeResponses.Json("{\"universeId\":77}"),
            _ => FakeResponses.Json("{\"data\":[{\"id\":77,\"rootPlaceId\":123,\"name\":\"My Game\",\"playing\":9}]}"),
            _ => FakeResponses.Json("{\"data\":[{\"targetId\":77,\"state\":\"Completed\",\"imageUrl\":\"https://img/game\"}]}"));
        using var api = RobloxTestFactory.CreateApi(handler);

        var game = await api.GetGameByPlaceAsync(123);

        Assert.Equal(new GameInfo(77, 123, "My Game", "https://img/game", 9), game);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("/places/123/universe", handler.Requests[0].Uri!.AbsolutePath);
        Assert.Contains("universeIds=77", handler.Requests[1].Uri!.Query);
        Assert.Contains("universeIds=77", handler.Requests[2].Uri!.Query);
    }

    [Fact]
    public async Task GameByPlaceReturnsNullForMissingUniverseAndIgnoresIconFailure()
    {
        var missingHandler = new FakeHttpMessageHandler(_ => FakeResponses.Empty(HttpStatusCode.NotFound));
        using (var api = RobloxTestFactory.CreateApi(missingHandler))
            Assert.Null(await api.GetGameByPlaceAsync(123));

        var handler = new FakeHttpMessageHandler(
            _ => FakeResponses.Json("{\"universeId\":77}"),
            _ => FakeResponses.Json("{\"data\":[{\"id\":77,\"rootPlaceId\":123,\"name\":\"My Game\",\"playing\":9}]}"),
            _ => FakeResponses.Empty(HttpStatusCode.NotFound));
        using var apiWithBrokenIcon = RobloxTestFactory.CreateApi(handler);
        var game = await apiWithBrokenIcon.GetGameByPlaceAsync(123);
        Assert.NotNull(game);
        Assert.Null(game!.IconUrl);
    }

    [Fact]
    public async Task SearchGamesFiltersGroupsLimitsResultsAndLoadsIconsTogether()
    {
        var handler = new FakeHttpMessageHandler(
            _ => FakeResponses.Json(SearchJson(25)),
            _ => FakeResponses.Json(AvatarJson(Enumerable.Range(1, 24).Select(i => (long)i))));
        using var api = RobloxTestFactory.CreateApi(handler);

        var games = await api.SearchGamesAsync("my game");

        Assert.Equal(24, games.Count);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("searchQuery=my%20game", handler.Requests[0].Uri!.Query);
        Assert.Contains("universeIds=", handler.Requests[1].Uri!.Query);
        Assert.All(games, game => Assert.NotNull(game.IconUrl));
        Assert.DoesNotContain(games, game => game.Name == "Other");
    }

    [Fact]
    public async Task SearchGamesEmptyQueryDoesNotMakeARequest()
    {
        var handler = new FakeHttpMessageHandler();
        using var api = RobloxTestFactory.CreateApi(handler);
        Assert.Empty(await api.SearchGamesAsync("  "));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ResolveTargetResolvesShareCodeAndLeavesOtherTargetsUntouched()
    {
        var handler = new FakeHttpMessageHandler(
            _ => FakeResponses.Json("{\"privateServerInviteData\":{\"status\":\"Valid\",\"placeId\":123,\"linkCode\":\"LINK-1\"}}"));
        using var api = RobloxTestFactory.CreateApi(handler);
        var session = RobloxTestFactory.Session();
        var target = new LaunchTarget
        {
            Kind = LaunchTargetKind.PrivateServer,
            ShareCode = "SHARE-1",
            DisplayName = "Private",
        };

        var resolved = await api.ResolveTargetAsync(session, target);
        var other = new LaunchTarget { Kind = LaunchTargetKind.Place, PlaceId = 9 };
        var unchanged = await api.ResolveTargetAsync(session, other);

        Assert.Equal(123, resolved.PlaceId);
        Assert.Equal("LINK-1", resolved.LinkCode);
        Assert.Null(resolved.ShareCode);
        Assert.Equal("Private", resolved.DisplayName);
        Assert.Same(other, unchanged);
        using var body = JsonDocument.Parse(handler.Requests[0].Body!);
        Assert.Equal("SHARE-1", body.RootElement.GetProperty("linkId").GetString());
        Assert.Equal("Server", body.RootElement.GetProperty("linkType").GetString());
    }

    [Fact]
    public async Task ResolveTargetRejectsInvalidShareResponseWithoutLeakingCode()
    {
        var handler = new FakeHttpMessageHandler(
            _ => FakeResponses.Json("{\"privateServerInviteData\":{\"status\":\"Invalid\",\"placeId\":123,\"linkCode\":\"LINK-1\"}}"));
        using var api = RobloxTestFactory.CreateApi(handler);

        var error = await ExpectError(
            ErrorCode.PrivateServerUnavailable,
            async () => { _ = await api.ResolveTargetAsync(RobloxTestFactory.Session(), new LaunchTarget { Kind = LaunchTargetKind.PrivateServer, ShareCode = "SHARE-SECRET" }); });

        AssertDoesNotContainSecrets(error, "SHARE-SECRET", "LINK-1", "https://apis.roblox.com");
    }

    [Fact]
    public async Task CsrfTokenIsStoredAndSentOnOneRetry()
    {
        var handler = new FakeHttpMessageHandler(
            _ => FakeResponses.WithHeader(FakeResponses.Empty(HttpStatusCode.Forbidden), "x-csrf-token", "CSRF-1"),
            _ => FakeResponses.Json(PresenceJson([1])));
        using var api = RobloxTestFactory.CreateApi(handler);
        var session = RobloxTestFactory.Session();

        _ = await api.GetPresenceAsync(session, [1]);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Null(handler.Requests[0].Header("x-csrf-token"));
        Assert.Equal("CSRF-1", handler.Requests[1].Header("x-csrf-token"));
        Assert.Equal(".ROBLOSECURITY=TEST-COOKIE-1", handler.Requests[1].Header("Cookie"));
    }

    [Fact]
    public async Task CsrfDanceAlsoWorksWithoutSession()
    {
        var handler = new FakeHttpMessageHandler(
            _ => FakeResponses.WithHeader(FakeResponses.Empty(HttpStatusCode.Forbidden), "x-csrf-token", "CSRF-2"),
            _ => FakeResponses.Json("{\"data\":[]}"));
        using var api = RobloxTestFactory.CreateApi(handler);

        Assert.Null(await api.FindUserAsync("Nobody"));
        Assert.Equal("CSRF-2", handler.Requests[1].Header("x-csrf-token"));
    }

    [Fact]
    public async Task CookieIsRenewedBeforeSuccessAndErrorHandling()
    {
        var successHandler = new FakeHttpMessageHandler(
            _ => FakeResponses.WithHeader(
                FakeResponses.Json("{\"id\":1,\"name\":\"A\",\"displayName\":\"A\"}"),
                "Set-Cookie", ".ROBLOSECURITY=RENEWED-1; path=/"));
        using (var api = RobloxTestFactory.CreateApi(successHandler))
        {
            var session = RobloxTestFactory.Session();
            _ = await api.GetAuthenticatedUserAsync(session);
            Assert.Equal("RENEWED-1", session.Cookie);
        }

        var errorHandler = new FakeHttpMessageHandler(
            _ => FakeResponses.WithHeader(
                FakeResponses.Empty(HttpStatusCode.Unauthorized),
                "Set-Cookie", ".ROBLOSECURITY=RENEWED-2; path=/"));
        using var errorApi = RobloxTestFactory.CreateApi(errorHandler);
        var errorSession = RobloxTestFactory.Session();
        _ = await ExpectError(ErrorCode.SessionExpired, async () => { _ = await errorApi.GetAuthenticatedUserAsync(errorSession); });
        Assert.Equal("RENEWED-2", errorSession.Cookie);
    }

    [Fact]
    public async Task ParallelAccountsKeepCookiesAndCsrfTokensSeparate()
    {
        var handler = new FakeHttpMessageHandler();
        var counts = new ConcurrentDictionary<string, int>();
        handler.Responder = request =>
        {
            var cookie = request.Headers.TryGetValues("Cookie", out var values) ? string.Join(";", values) : "";
            var account = cookie.Contains("COOKIE-A", StringComparison.Ordinal) ? "A" : "B";
            var count = counts.AddOrUpdate(account, 1, (_, old) => old + 1);
            if (count == 1)
                return FakeResponses.WithHeader(
                    FakeResponses.Empty(HttpStatusCode.Forbidden), "x-csrf-token", $"CSRF-{account}");
            return FakeResponses.Json(PresenceJson([1]));
        };
        using var api = RobloxTestFactory.CreateApi(handler);
        var sessionA = RobloxTestFactory.Session("COOKIE-A", Guid.NewGuid());
        var sessionB = RobloxTestFactory.Session("COOKIE-B", Guid.NewGuid());

        await Task.WhenAll(
            api.GetPresenceAsync(sessionA, [1]),
            api.GetPresenceAsync(sessionB, [1]));

        foreach (var account in new[] { "A", "B" })
        {
            var requests = handler.Requests.Where(r => r.Header("Cookie")?.Contains($"COOKIE-{account}", StringComparison.Ordinal) == true).ToArray();
            Assert.Equal(2, requests.Length);
            Assert.Equal($"CSRF-{account}", requests[1].Header("x-csrf-token"));
        }
    }

    [Fact]
    public async Task ErrorMappingsCoverSessionRateLimitChallengeAndTicket()
    {
        using (var api = RobloxTestFactory.CreateApi(new FakeHttpMessageHandler(
                   _ => FakeResponses.Empty(HttpStatusCode.Unauthorized))))
        {
            _ = await ExpectError(ErrorCode.SessionExpired, async () => { _ = await api.GetAuthenticatedUserAsync(RobloxTestFactory.Session()); });
        }

        using (var api = RobloxTestFactory.CreateApi(new FakeHttpMessageHandler(
                   _ => FakeResponses.WithHeader(FakeResponses.Empty(HttpStatusCode.TooManyRequests), "Retry-After", "7"))))
        {
            var error = await ExpectError(ErrorCode.RateLimited, async () => { _ = await api.GetAuthenticatedUserAsync(RobloxTestFactory.Session()); });
            Assert.Equal(TimeSpan.FromSeconds(7), error.RetryAfter);
        }

        using (var api = RobloxTestFactory.CreateApi(new FakeHttpMessageHandler(
                   _ => FakeResponses.WithHeader(FakeResponses.Empty(HttpStatusCode.Forbidden), "rblx-challenge-platform", "yes"))))
        {
            var error = await ExpectError(ErrorCode.VerificationRequired, async () => { _ = await api.GetPresenceAsync(RobloxTestFactory.Session(), [1]); });
            Assert.Contains("Browserfenster", error.Hint);
        }

        using (var api = RobloxTestFactory.CreateApi(new FakeHttpMessageHandler(
                   _ => FakeResponses.Json("{\"error\":{\"message\":\"please complete a challenge\"}}", HttpStatusCode.Forbidden))))
        {
            _ = await ExpectError(ErrorCode.VerificationRequired, async () => { _ = await api.GetPresenceAsync(RobloxTestFactory.Session(), [1]); });
        }

        using (var api = RobloxTestFactory.CreateApi(new FakeHttpMessageHandler(
                   _ => FakeResponses.Empty(HttpStatusCode.Forbidden))))
        {
            _ = await ExpectError(ErrorCode.VerificationRequired, async () => { _ = await api.GetAuthTicketAsync(RobloxTestFactory.Session()); });
        }
    }

    [Fact]
    public async Task ChallengeInErrorStringIsVerificationRequired()
    {
        using var api = RobloxTestFactory.CreateApi(new FakeHttpMessageHandler(
            _ => FakeResponses.Json("{\"error\":\"please complete a challenge\"}", HttpStatusCode.Forbidden)));
        _ = await ExpectError(ErrorCode.VerificationRequired, async () => { _ = await api.GetPresenceAsync(RobloxTestFactory.Session(), [1]); });
    }

    [Fact]
    public async Task TicketChallengeIsNotRetriedEvenWithCsrfHeader()
    {
        var handler = new FakeHttpMessageHandler(
            _ =>
            {
                var response = FakeResponses.WithHeader(
                    FakeResponses.Empty(HttpStatusCode.Forbidden), "x-csrf-token", "CSRF-CHALLENGE");
                response.Headers.TryAddWithoutValidation("rblx-challenge-platform", "yes");
                return response;
            },
            _ => FakeResponses.WithHeader(FakeResponses.Empty(), "rbx-authentication-ticket", "SHOULD-NOT-BE-USED"));
        using var api = RobloxTestFactory.CreateApi(handler);

        _ = await ExpectError(ErrorCode.VerificationRequired, async () => { _ = await api.GetAuthTicketAsync(RobloxTestFactory.Session()); });
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RateLimitUsesResetHeaderAndDefaultsToThirtySeconds()
    {
        using (var api = RobloxTestFactory.CreateApi(new FakeHttpMessageHandler(
                   _ => FakeResponses.WithHeader(FakeResponses.Empty(HttpStatusCode.TooManyRequests), "x-ratelimit-reset", "12"))))
        {
            var error = await ExpectError(ErrorCode.RateLimited, async () => { _ = await api.GetAuthenticatedUserAsync(RobloxTestFactory.Session()); });
            Assert.Equal(TimeSpan.FromSeconds(12), error.RetryAfter);
        }
        using (var api = RobloxTestFactory.CreateApi(new FakeHttpMessageHandler(
                   _ => FakeResponses.Empty(HttpStatusCode.TooManyRequests))))
        {
            var error = await ExpectError(ErrorCode.RateLimited, async () => { _ = await api.GetAuthenticatedUserAsync(RobloxTestFactory.Session()); });
            Assert.Equal(TimeSpan.FromSeconds(30), error.RetryAfter);
        }
    }

    [Fact]
    public async Task GetRetriesTwoTimesAndPostDoesNotRetryServerErrors()
    {
        var getHandler = new FakeHttpMessageHandler(
            _ => FakeResponses.Empty(HttpStatusCode.InternalServerError),
            _ => FakeResponses.Empty(HttpStatusCode.BadGateway),
            _ => FakeResponses.Empty(HttpStatusCode.ServiceUnavailable));
        using (var api = RobloxTestFactory.CreateApi(getHandler))
        {
            var error = await ExpectError(ErrorCode.NetworkUnavailable, async () => { _ = await api.GetAuthenticatedUserAsync(RobloxTestFactory.Session()); });
            Assert.Contains("antwortet gerade nicht", error.Message);
            Assert.Equal(3, getHandler.Requests.Count);
        }

        var postHandler = new FakeHttpMessageHandler(_ => FakeResponses.Empty(HttpStatusCode.InternalServerError));
        using var postApi = RobloxTestFactory.CreateApi(postHandler);
        _ = await ExpectError(ErrorCode.NetworkUnavailable, async () => { _ = await postApi.FindUserAsync("Roblox"); });
        Assert.Single(postHandler.Requests);
    }

    [Fact]
    public async Task UnexpectedStatusJsonAndNetworkErrorsAreMappedWithoutSensitiveText()
    {
        using (var api = RobloxTestFactory.CreateApi(new FakeHttpMessageHandler(
                   _ => FakeResponses.Empty(HttpStatusCode.BadRequest))))
        {
            var error = await ExpectError(ErrorCode.RobloxChanged, async () => { _ = await api.GetAuthenticatedUserAsync(RobloxTestFactory.Session()); });
            Assert.Contains("neuere Version", error.Hint);
        }
        using (var api = RobloxTestFactory.CreateApi(new FakeHttpMessageHandler(
                   _ => FakeResponses.Json("not json"))))
        {
            _ = await ExpectError(ErrorCode.RobloxChanged, async () => { _ = await api.GetAuthenticatedUserAsync(RobloxTestFactory.Session()); });
        }
        using (var api = RobloxTestFactory.CreateApi(new FakeHttpMessageHandler(
                   _ => throw new HttpRequestException("https://secret.example TEST-COOKIE-1 TICKET-1 SHARE-1"))))
        {
            var error = await ExpectError(ErrorCode.NetworkUnavailable, async () => { _ = await api.FindUserAsync("Roblox"); });
            AssertDoesNotContainSecrets(error, "secret.example", "TEST-COOKIE-1", "TICKET-1", "SHARE-1");
        }
    }

    [Fact]
    public async Task UnexpectedSuccessStatusIsRobloxChanged()
    {
        using var api = RobloxTestFactory.CreateApi(new FakeHttpMessageHandler(
            _ => FakeResponses.Json("{\"id\":1,\"name\":\"A\",\"displayName\":\"A\"}", HttpStatusCode.Created)));
        _ = await ExpectError(ErrorCode.RobloxChanged, async () => { _ = await api.GetAuthenticatedUserAsync(RobloxTestFactory.Session()); });
    }

    [Fact]
    public async Task TicketWithoutHeaderAndCallerCancellationAreHandledCorrectly()
    {
        using (var api = RobloxTestFactory.CreateApi(new FakeHttpMessageHandler(_ => FakeResponses.Empty())))
        {
            _ = await ExpectError(ErrorCode.RobloxChanged, async () => { _ = await api.GetAuthTicketAsync(RobloxTestFactory.Session()); });
        }

        using var cancelApi = RobloxTestFactory.CreateApi(new FakeHttpMessageHandler());
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cancelApi.GetAuthenticatedUserAsync(RobloxTestFactory.Session(), cts.Token));
    }

    [Fact]
    public async Task CallerCancellationWinsOverTransportErrors()
    {
        using var cts = new CancellationTokenSource();
        var handler = new FakeHttpMessageHandler();
        handler.Responder = _ =>
        {
            cts.Cancel();
            throw new HttpRequestException("transport failed");
        };
        using var api = RobloxTestFactory.CreateApi(handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => api.FindUserAsync("Roblox", cts.Token));
    }

    [Fact]
    public async Task ForeignHostIsRefusedAndCdnDoesNotReceiveCookie()
    {
        var foreignHandler = new FakeHttpMessageHandler();
        var foreignConfig = new RobloxConfig { AuthenticatedUserUrl = "https://evil.example/users" };
        using (var api = RobloxTestFactory.CreateApi(foreignHandler, foreignConfig))
        {
            _ = await ExpectError(ErrorCode.RobloxChanged, async () => { _ = await api.GetAuthenticatedUserAsync(RobloxTestFactory.Session()); });
            Assert.Empty(foreignHandler.Requests);
        }

        var cdnHandler = new FakeHttpMessageHandler(
            _ => FakeResponses.Json("{\"id\":1,\"name\":\"A\",\"displayName\":\"A\"}"));
        var cdnConfig = new RobloxConfig { AuthenticatedUserUrl = "https://rbxcdn.com/users" };
        using var cdnApi = RobloxTestFactory.CreateApi(cdnHandler, cdnConfig);
        _ = await cdnApi.GetAuthenticatedUserAsync(RobloxTestFactory.Session());
        Assert.Null(Assert.Single(cdnHandler.Requests).Header("Cookie"));
    }

    private static async Task<RamException> ExpectError(ErrorCode code, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<RamException>(action);
        Assert.Equal(code, error.Code);
        return error;
    }

    private static void AssertDoesNotContainSecrets(RamException error, params string[] secrets)
    {
        var text = error.Message + "\n" + error.Hint + "\n" + error.ToString();
        foreach (var secret in secrets)
            Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
    }

    private static string PresenceJson(IEnumerable<long> ids) => JsonSerializer.Serialize(new
    {
        userPresences = ids.Select(id => new
        {
            userPresenceType = id == 51 ? 9 : 2,
            placeId = (long?)null,
            rootPlaceId = id + 1000,
            gameId = $"job-{id}",
            userId = id,
        }).ToArray(),
    });

    private static string AvatarJson(IEnumerable<long> ids, bool includePending = false) => JsonSerializer.Serialize(new
    {
        data = ids.Select(id => new
        {
            targetId = id,
            state = includePending && id == 1 ? "Pending" : "Completed",
            imageUrl = $"https://img/{id}",
        }).ToArray(),
    });

    private static string SearchJson(int count)
    {
        var contents = Enumerable.Range(1, count).Select(i => new
        {
            universeId = i,
            rootPlaceId = i + 1000,
            name = $"Game {i}",
            playerCount = i,
        }).ToArray();
        return JsonSerializer.Serialize(new
        {
            searchResults = new object[]
            {
                new { contentGroupType = "Game", contents },
                new { contentGroupType = "Other", contents = new[] { new { universeId = 999, rootPlaceId = 999, name = "Other", playerCount = 1 } } },
            },
        });
    }
}
