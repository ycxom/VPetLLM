using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;

namespace VPetLLM.Core.Providers.Chat;

// null 代表服务未报告此项。货币、Token 和中转站内部计量单位不可混算。
internal sealed record ChannelBalance(decimal? Remaining, string Unit, decimal? Limit = null,
    decimal? Used = null, bool Unlimited = false, DateTimeOffset? Reset = null);

internal static class ChannelQuota
{
    internal static Uri? Endpoint(string? address)
    {
        if (!Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback)) return null;
        return uri;
    }

    // 只提供已知的只读接口。兼容服务由用户选协议，不轮询、不尝试不同账户。
    internal static string[] Paths(Uri endpoint)
    {
        var prefix = endpoint.AbsolutePath.TrimEnd('/');
        foreach (var suffix in new[] { "/chat/completions", "/responses", "/models" })
            if (prefix.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) { prefix = prefix[..^suffix.Length]; break; }
        var root = prefix.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? prefix[..^3] : prefix;
        var first = endpoint.IdnHost switch
        {
            "api.deepseek.com" => "/user/balance",
            "api.siliconflow.cn" or "api.siliconflow.com" => "/v1/user/info",
            "openrouter.ai" => "/api/v1/key",
            "api.moonshot.cn" or "api.moonshot.ai" => "/v1/users/me/balance",
            _ => (prefix.Length == 0 ? "/v1" : prefix) + "/quota"
        };
        if (endpoint.IdnHost == "openrouter.ai") return [first, "/api/v1/credits"];
        return new[] { first, root + "/api/usage/token/", root + "/user/balance", root + "/v1/user/info",
            root + "/v1/users/me/balance", root + "/v1/quota", root + "/quota", root + "/v1/balance",
            root + "/dashboard/billing/credit_grants" }.Distinct().ToArray();
    }

    internal static Task<ChannelBalance?> QueryAsync(Setting settings, Setting.ChannelNodeBase node, Uri endpoint,
        string path, CancellationToken token)
    {
        if (Endpoint(node.Endpoint) != endpoint || node is Setting.FreeNodeSetting) throw new InvalidOperationException();
        var key = node switch
        {
            Setting.OpenAINodeSetting o => RoutedChatCore.FirstKey(o.ApiKey),
            Setting.ChatVPetNodeSetting cv => cv.ApiKey,
            Setting.GeminiNodeSetting g => RoutedChatCore.FirstKey(g.ApiKey),
            _ => null
        };
        var proxy = ChatCoreBase.ResolveChannelProxy(settings, node.ProxyMode, Setting.FamilyOf(node.Kind).ToString());
        return FetchAsync(endpoint, path, key, node is Setting.GeminiNodeSetting { UseOpenAIAuth: false }, proxy, token);
    }

    internal static async Task<ChannelBalance?> FetchAsync(Uri endpoint, string path, string? key, bool gemini,
        IWebProxy? proxy, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Endpoint(endpoint.AbsoluteUri) == null || !Paths(endpoint).Contains(path)) throw new InvalidOperationException();
        var uri = new UriBuilder(endpoint) { Path = path }.Uri;
        using var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, Proxy = proxy, UseProxy = proxy != null
        }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 128 * 1024 };
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(key))
        {
            key = key.Trim();
            if (key.Any(c => c <= ' ' || c >= 127 || c is ',' or ';' or '|')) throw new FormatException();
            if (gemini) request.Headers.Add("x-goog-api-key", key);
            else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
        using var response = await client.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) return null;
        response.EnsureSuccessStatusCode();
        token.ThrowIfCancellationRequested();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        return Parse(doc.RootElement, endpoint.IdnHost);
    }

    private static JsonElement Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    private static decimal? Number(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            var value = Field(obj, name);
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var n)) return n;
            if (value.ValueKind == JsonValueKind.String && decimal.TryParse(value.GetString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out n)) return n;
        }
        return null;
    }

    private static string Unit(JsonElement obj, string fallback)
    {
        var value = Field(obj, "currency");
        if (value.ValueKind != JsonValueKind.String) value = Field(obj, "unit");
        var unit = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return unit is { Length: > 0 and <= 10 } && unit.All(char.IsAsciiLetter) ? unit : fallback;
    }

    internal static ChannelBalance? Parse(JsonElement root, string host)
    {
        if (Field(root, "success").ValueKind == JsonValueKind.False ||
            Field(root, "error").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False)) return null;
        var data = Field(root, "data");
        if (data.ValueKind != JsonValueKind.Object) data = root;
        var infos = Field(data, "balance_infos");
        if (infos.ValueKind == JsonValueKind.Array)
            foreach (var item in infos.EnumerateArray())
                if (Number(item, "total_balance") is { } total) return new(total, Unit(item, ""));
        var currency = host switch
        {
            "api.siliconflow.cn" or "api.moonshot.cn" => "CNY",
            "api.siliconflow.com" or "api.moonshot.ai" or "openrouter.ai" => "USD",
            _ => ""
        };
        if (Number(data, "totalBalance", "available_balance") is { } money) return new(money, Unit(data, currency));
        if (Number(data, "total_credits") is { } credits && Number(data, "total_usage") is { } spent)
            return new(credits - spent, Unit(data, currency), credits, spent);
        if (Field(data, "limit_remaining").ValueKind != JsonValueKind.Undefined)
        {
            // OpenRouter 的 key 未设上限时账户余额仍未知。
            var left = Number(data, "limit_remaining");
            return left == null ? null : new(left, Unit(data, currency), Number(data, "limit"), Number(data, "usage"));
        }
        if (Field(data, "unlimited_quota").ValueKind == JsonValueKind.True)
            return new(null, Unit(data, ""), Used: Number(data, "total_used", "used_quota"), Unlimited: true);
        if (Number(data, "total_available") is { } available)
            return new(available, Unit(data, Field(data, "object").ToString() == "credit_summary" ? "USD" : ""),
                Number(data, "total_granted"), Number(data, "total_used"));
        foreach (var name in new[] { "vpet_quota", "quota" })
            if (Field(data, name).ValueKind == JsonValueKind.Object) data = Field(data, name);
        var remaining = Number(data, "remaining", "remaining_tokens", "remaining_quota", "remain_quota", "balance", "total_balance");
        var limit = Number(data, "limit", "daily_tokens", "total_quota", "total_tokens");
        var used = Number(data, "used", "used_tokens", "used_quota");
        remaining ??= limit - used;
        if (remaining == null) return null;
        var reset = Number(data, "reset", "reset_at");
        var tokens = Number(data, "remaining_tokens", "daily_tokens", "used_tokens") != null || Field(root, "vpet_quota").ValueKind == JsonValueKind.Object;
        return new(remaining, Unit(data, tokens ? "tokens" : ""), limit, used,
            Reset: reset is > 0 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds((long)reset) : null);
    }
}
