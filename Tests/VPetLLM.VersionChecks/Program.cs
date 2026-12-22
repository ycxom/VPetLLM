using System.Net;
using System.Net.Http;
using System.Reflection;
using VPetLLM.Services;
using PluginStoreSetting = VPetLLM.Setting.PluginStoreSetting;

var failures = new List<string>();

void Check(bool condition, string message)
{
    if (!condition)
    {
        failures.Add(message);
    }
}

var pluginAssembly = typeof(global::VPetLLM.VPetLLM).Assembly;
var serviceType = pluginAssembly.GetType("VPetLLM.Services.VersionCheckService");
Check(serviceType is not null, "VersionCheckService must exist.");

if (serviceType is not null)
{
    var parseVersion = serviceType.GetMethod(
        "ParseVersion",
        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
    var isUpdateAvailable = serviceType.GetMethod(
        "IsUpdateAvailable",
        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

    Check(parseVersion is not null, "ParseVersion must be available.");
    Check(isUpdateAvailable is not null, "IsUpdateAvailable must be available.");

    if (parseVersion is not null)
    {
        const string info = "vupmod#VPetLLM:|author#ycxom:|gamever#11068:|ver#21201:|\nintro#VPetLLM_Description:|";
        var parsed = parseVersion.Invoke(null, [info]);
        var numericValue = parsed?.GetType().GetProperty("NumericValue")?.GetValue(parsed);
        var displayText = parsed?.GetType().GetProperty("DisplayText")?.GetValue(parsed)?.ToString();

        Check(numericValue is 21201, "The ver field must parse as 21201, not gamever 11068.");
        Check(displayText == "2.12.01", "Version 21201 must display as 2.12.01.");
        Check(parseVersion.Invoke(null, ["gamever#11068:|"]) is null,
            "Missing ver field must not be treated as a plugin version.");
    }

    if (isUpdateAvailable is not null)
    {
        Check((bool)isUpdateAvailable.Invoke(null, [21201, 21202])!,
            "A larger remote version must be reported as an update.");
        Check(!(bool)isUpdateAvailable.Invoke(null, [21201, 21201])!,
            "The same version must be reported as current.");
        Check(!(bool)isUpdateAvailable.Invoke(null, [21202, 21201])!,
            "An older remote version must not be reported as an update.");
    }
}

const string rawHost = "raw.githubusercontent.com";
const string apiHost = "api.github.com";
const string proxyHost = "ghfast.top";
const string remoteInfo = "vupmod#VPetLLM:|author#ycxom:|ver#99999:|";
var proxySettings = new PluginStoreSetting { UseProxy = true, ProxyUrl = $"https://{proxyHost}" };
var noProxy = new PluginStoreSetting { UseProxy = false, ProxyUrl = proxySettings.ProxyUrl };
var requests = new List<(string Host, string? Accept, bool UsesHttpProxy)>();

VersionCheckService WithResponses(PluginStoreSetting settings,
    Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond)
{
    requests.Clear();
    var constructor = typeof(VersionCheckService).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
        null, [typeof(PluginStoreSetting), typeof(Func<HttpClientHandler, HttpClient>)], null)!;
    HttpClient CreateClient(HttpClientHandler route)
    {
        var usesHttpProxy = route.UseProxy;
        route.Dispose();
        return new HttpClient(new StubHandler((request, token) =>
        {
            requests.Add((request.RequestUri!.Host, request.Headers.Accept.SingleOrDefault()?.MediaType, usesHttpProxy));
            return respond(request, token);
        }));
    }
    return (VersionCheckService)constructor.Invoke([settings, (Func<HttpClientHandler, HttpClient>)CreateClient]);
}

static HttpResponseMessage Ok(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content) };
static HttpRequestException DnsFailure() => new(HttpRequestError.NameResolutionError, "Test DNS failure");

var result = await WithResponses(proxySettings, (_, _) => Ok(remoteInfo)).CheckAsync();
Check(result.UpdateAvailable && requests.Select(r => r.Host).SequenceEqual([proxyHost]),
    "A healthy configured proxy must be used first and stop the lookup.");

result = await WithResponses(proxySettings, (request, _) => request.RequestUri!.Host == proxyHost
    ? throw DnsFailure() : Ok(remoteInfo)).CheckAsync();
Check(result.UpdateAvailable && requests.Select(r => r.Host).SequenceEqual([proxyHost, rawHost]),
    "Proxy DNS failure must fall back to GitHub Raw.");

result = await WithResponses(proxySettings, (request, _) => request.RequestUri!.Host == proxyHost
    ? throw new TaskCanceledException("Test request timeout") : Ok(remoteInfo)).CheckAsync();
Check(result.UpdateAvailable && requests.Select(r => r.Host).SequenceEqual([proxyHost, rawHost]),
    "A request timeout must try the next source when the caller has not canceled.");

result = await WithResponses(noProxy, (request, _) => request.RequestUri!.Host == rawHost
    ? Ok("<html>Proxy error page</html>") : Ok(remoteInfo)).CheckAsync();
Check(result.UpdateAvailable && requests.Select(r => r.Host).SequenceEqual([rawHost, apiHost])
    && requests.Last().Accept == "application/vnd.github.raw+json",
    "Invalid Raw content must fall back to the GitHub Contents API in raw format.");

result = await WithResponses(new PluginStoreSetting { UseProxy = true, ProxyUrl = "http://127.0.0.1:1234" },
    (_, _) => requests.Last().UsesHttpProxy ? throw DnsFailure() : Ok(remoteInfo)).CheckAsync();
Check(result.UpdateAvailable && requests.Select(r => r.UsesHttpProxy).SequenceEqual([true, false]),
    "A broken HTTP proxy must be disabled for the GitHub Raw retry.");

result = await WithResponses(proxySettings, (request, _) => request.RequestUri!.Host == proxyHost
    ? throw DnsFailure() : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)).CheckAsync();
Check(!result.Succeeded && result.CurrentVersion is not null && result.LatestVersion is null
    && result.ErrorMessage == $"{proxyHost} (NameResolutionError), {rawHost} (HTTP 503), {apiHost} (HTTP 503)",
    "Total outage must retain the local version and report the failed sources.");

using (var cancellation = new CancellationTokenSource())
{
    var service = WithResponses(proxySettings, (_, token) =>
    {
        cancellation.Cancel();
        token.ThrowIfCancellationRequested();
        return Ok(remoteInfo);
    });
    try
    {
        await service.CheckAsync(cancellation.Token);
        Check(false, "Caller cancellation must propagate.");
    }
    catch (OperationCanceledException)
    {
        Check(requests.Count == 1, "Caller cancellation must skip fallback requests.");
    }
}

if (args.Contains("--integration", StringComparer.OrdinalIgnoreCase))
{
    var remoteResult = await new VersionCheckService(proxySettings).CheckAsync();
    Check(remoteResult.Succeeded,
        $"Remote info.lps must be reachable and parseable: {remoteResult.ErrorMessage}");
    Check(remoteResult.LatestVersion?.NumericValue is > 0,
        "Remote info.lps must provide a positive plugin version.");
}

if (failures.Count > 0)
{
    Console.Error.WriteLine("Version regression checks failed:");
    foreach (var failure in failures)
    {
        Console.Error.WriteLine($"- {failure}");
    }
    return 1;
}

Console.WriteLine("Version regression checks passed.");
return 0;

sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(respond(request, cancellationToken));
}
