using System.Net;
using System.Text;
using Ram.Core;

namespace Ram.Roblox.Tests;

public sealed record RecordedRequest(
    HttpMethod Method,
    Uri? Uri,
    string? Body,
    IReadOnlyDictionary<string, string> Headers)
{
    public string? Header(string name) =>
        Headers.TryGetValue(name, out var value) ? value : null;
}

public sealed class FakeHttpMessageHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();

    public FakeHttpMessageHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] responses)
    {
        foreach (var response in responses)
            _responses.Enqueue(response);
    }

    public List<RecordedRequest> Requests { get; } = [];

    public Func<HttpRequestMessage, HttpResponseMessage>? Responder { get; set; }

    public void Enqueue(Func<HttpRequestMessage, HttpResponseMessage> response) => _responses.Enqueue(response);

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var body = request.Content is null
            ? null
            : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.Headers)
            headers[header.Key] = string.Join(";", header.Value);
        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers)
                headers[header.Key] = string.Join(";", header.Value);
        }
        lock (Requests)
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri, body, headers));
        if (Responder is not null)
            return Responder(request);
        if (_responses.Count == 0)
            throw new InvalidOperationException("No fake response was queued.");
        return _responses.Dequeue()(request);
    }
}

public static class FakeResponses
{
    public static HttpResponseMessage Json(
        string json,
        HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Empty(HttpStatusCode status = HttpStatusCode.OK) => new(status);

    public static HttpResponseMessage WithHeader(
        HttpResponseMessage response,
        string name,
        string value)
    {
        response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }
}

public sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan amount) => _now += amount;
}

public static class RobloxTestFactory
{
    public static RobloxApi CreateApi(
        FakeHttpMessageHandler handler,
        RobloxConfig? config = null,
        TimeProvider? time = null) =>
        new(config ?? new RobloxConfig(), handler, time);

    public static RobloxSession Session(string cookie = "TEST-COOKIE-1", Guid? accountId = null) =>
        new(accountId ?? Guid.NewGuid(), cookie);
}
