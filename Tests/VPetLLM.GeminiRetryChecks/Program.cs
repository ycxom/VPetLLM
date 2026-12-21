using System.Net;
using System.Net.Http.Headers;
using VPetLLM.Core.Providers.Chat;
using static System.Net.HttpStatusCode;

const string url = "https://example.invalid/chat";
const string json = "{\"text\":\"你好\"}";

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    Console.WriteLine($"PASS {name}");
}

foreach (var (first, second, delay, expected) in new[]
{
    (ServiceUnavailable, OK, 0, 2),
    (ServiceUnavailable, ServiceUnavailable, 0, 2),
    (ServiceUnavailable, OK, 30, 1),
    (Unauthorized, OK, 0, 1),
    (TooManyRequests, OK, 0, 1)
})
{
    var handler = new FakeHandler(first, second, delay);
    using var client = new HttpClient(handler);
    client.DefaultRequestHeaders.Add("x-goog-api-key", "demo");
    using var response = await GeminiChatRequest.PostAsync(client, url, json, default);
    Check(handler.Count == expected && response.StatusCode == (expected == 2 ? second : first)
        && await response.Content.ReadAsStringAsync() == $"body {expected}"
        && handler.Bodies.All(b => b == json) && handler.Keys.All(k => k == "demo"),
        $"{first} Retry-After={delay} -> {response.StatusCode}, {expected} POST(s)");
}

foreach (bool cancel in new[] { true, false })
{
    var handler = new FakeHandler(ServiceUnavailable, OK, null);
    using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(cancel ? 5000 : 100) };
    using var stop = new CancellationTokenSource();
    var task = GeminiChatRequest.PostAsync(client, url, json, stop.Token);
    if (cancel) stop.Cancel();
    try { using var unexpected = await task; throw new Exception("Expected cancellation"); }
    catch (OperationCanceledException) { Check(handler.Count == 1, cancel ? "cancel during delay" : "timeout includes delay"); }
}

var streamHandler = new FakeHandler(ServiceUnavailable, OK, 0, brokenStream: true);
using var streamClient = new HttpClient(streamHandler);
using var streaming = await GeminiChatRequest.PostAsync(streamClient, url, json, default, streaming: true);
using var stream = await streaming.Content.ReadAsStreamAsync();
Check(stream.ReadByte() == 42, "stream is not buffered");
try { stream.ReadByte(); throw new Exception("Expected broken stream"); }
catch (IOException) { Check(streamHandler.Count == 2, "no replay after partial output"); }

sealed class FakeHandler(HttpStatusCode first, HttpStatusCode second, int? delay, bool brokenStream = false) : HttpMessageHandler
{
    public int Count => Bodies.Count;
    public List<string> Bodies { get; } = [];
    public List<string?> Keys { get; } = [];
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Bodies.Add(await request.Content!.ReadAsStringAsync(token));
        Keys.Add(request.Headers.TryGetValues("x-goog-api-key", out var values) ? values.Single() : null);
        var response = new HttpResponseMessage(Count == 1 ? first : second)
        {
            Content = brokenStream && Count == 2 ? new StreamContent(new BrokenStream()) : new StringContent($"body {Count}")
        };
        if (delay.HasValue) response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(delay.Value));
        return response;
    }
}

sealed class BrokenStream() : MemoryStream([42])
{
    public override int ReadByte() => Position == 0 ? base.ReadByte() : throw new IOException();
}
