using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace VPetLLM.Core.Providers.Chat;

// ChatVPet 4e56960 的模型协议。只借用训练时的对白模板，不启动另一个聊天插件或工具代理。
internal sealed partial class ChatVPetChatCore
{
    private static readonly Lazy<string> Chinese = Template("");
    private static readonly Lazy<string> Traditional = Template(".zh-Hant");
    private static readonly Lazy<string> English = Template(".en");

    private static Lazy<string> Template(string suffix) => new(() =>
    {
        using var stream = typeof(ChatVPetChatCore).Assembly.GetManifestResourceStream(
            $"ChatVPet.system-chatvpet-template{suffix}.txt") ?? throw new InvalidOperationException("缺少 ChatVPet 模型提示模板。");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    private string ModelId() => string.IsNullOrWhiteSpace(Node.Model)
        ? throw new InvalidOperationException("请填写 ChatVPet 服务中的模型名。") : Node.Model.Trim();

    internal async Task<List<string>> ModelsAsync(CancellationToken token)
    {
        var json = await RequestAsync(null, token).ConfigureAwait(false);
        if (json["data"] is not JArray data)
            throw new InvalidOperationException("ChatVPet 服务未返回兼容的模型列表，请检查 /models 接口。");
        return data.OfType<JObject>().Select(item => (item["id"] as JValue)?.Value).OfType<string>()
            .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).Order().ToList();
    }

    internal static string? BaseUrl(string? input)
    {
        var url = input?.Trim().TrimEnd('/');
        const string suffix = "/chat/completions";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0) return null;
        if (url.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return url[..^suffix.Length];
        return uri.AbsolutePath == "/" ? url + "/v1" : url;
    }

    private async Task<JObject> RequestAsync(JObject? body, CancellationToken token)
    {
        var url = BaseUrl(Node.ApiUrl) ?? throw new InvalidOperationException("请填写 ChatVPet 的 HTTP(S) 基础地址，密钥请填入独立的 API Key 栏。");
        var key = Node.ApiKey?.Trim();
        if (key?.Any(c => c <= ' ' || c >= 127 || c is ',' or ';' or '|') == true)
            throw new InvalidOperationException("ChatVPet 渠道只接受一个 API Key。");
        try
        {
            using var client = GetClient();
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post,
                url + (body == null ? "/models" : "/chat/completions"));
            if (!string.IsNullOrEmpty(key)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            if (body != null) request.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var hint = (int)response.StatusCode switch
                {
                    401 or 403 => "请检查该渠道的独立 API Key 和访问权限。",
                    402 or 429 => "请检查模型服务的额度和请求限制。",
                    404 when body == null => "该地址不支持 /models，可手动填写模型名并保存。",
                    _ => "请检查模型服务地址和模型名。"
                };
                throw new InvalidOperationException($"ChatVPet 服务返回 HTTP {(int)response.StatusCode}，{hint}");
            }
            var text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            return JObject.Parse(text);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new InvalidOperationException("ChatVPet 模型请求超时。"); }
        catch (HttpRequestException) { throw new InvalidOperationException("无法连接 ChatVPet 模型服务，请检查服务、地址和代理。"); }
        catch (Newtonsoft.Json.JsonException) { throw new InvalidOperationException("ChatVPet 模型服务未返回有效的 JSON。"); }
    }

    private static string Field(string value) => value.Replace('[', '(').Replace(']', ')').Replace('\n', ' ').Replace('\r', ' ');

    private (string System, string Current) FormatInput(string question, string receipt)
    {
        var language = Settings?.PromptLanguage?.ToLowerInvariant();
        var en = language?.StartsWith("en") == true;
        var hant = language is "zh-tw" or "zh-hk" or "zh-hant" ||
            (language == "zh" && Settings?.Language?.ToLowerInvariant() is "zh-hant" or "zh-tw" or "zh-hk");
        var save = MainWindow?.Core?.Save;
        var pet = Settings?.FollowVPetName == false ? Settings.AiName : save?.Name;
        var owner = Settings?.FollowVPetName == false ? Settings.UserName : save?.HostName;
        var system = (en ? English : hant ? Traditional : Chinese).Value
            .Replace("{name}", string.IsNullOrWhiteSpace(pet) ? (en ? "Lolis" : hant ? "蘿莉斯" : "萝莉斯") : Field(pet.Trim()))
            .Replace("{hostname}", string.IsNullOrWhiteSpace(owner) ? (en ? "Master" : "主人") : Field(owner.Trim()));
        var now = DateTime.Now;
        var weekday = en ? now.ToString("ddd", CultureInfo.InvariantCulture) : (hant ? "週" : "周") + "日一二三四五六"[(int)now.DayOfWeek];
        var state = $"{now:yyyy-MM-dd} {weekday} {now:HH:mm}";
        if (save != null && MainWindow?.Set?.EnableFunction == true)
        {
            var mood = save.Mode.ToString() switch
            {
                "Ill" => en ? "Sick" : "生病",
                "Happy" => en ? "Happy" : hant ? "開心" : "开心",
                "PoorCondition" => en ? "Unhappy" : hant ? "不開心" : "不开心",
                _ => en ? "Normal" : "普通"
            };
            state += $", {(en ? "State" : hant ? "狀態" : "状态")}:{mood}";
        }
        if (MainWindow?.Main is { } main)
        {
            var activity = main.State.ToString() switch
            {
                "Sleep" => en ? "Sleeping" : hant ? "睡覺" : "睡觉",
                "Work" => main.NowWork?.NameTrans ?? (en ? "Working" : "工作"),
                "Travel" => en ? "Traveling" : "旅行",
                _ => en ? "Idle" : hant ? "空閒" : "空闲"
            };
            state += $", {(en ? "Activity" : hant ? "目前活動" : "当前活动")}:{activity}";
        }
        var prefix = $"[{Field(state)}]";
        if (receipt.Length != 0) prefix += $"[{(en ? "Receipt" : hant ? "回執" : "回执")}:{Field(receipt)}]";
        return (system, prefix + "\n" + question);
    }

    private async Task<string> SendModelAsync(List<(string Role, string Content)> turns, string receipt, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(turns[^1].Content) && receipt.Length == 0)
            throw new InvalidOperationException("ChatVPet 需要当前用户消息或宿主回执。");
        var (system, current) = FormatInput(turns[^1].Content, receipt);
        turns[^1] = ("user", current);
        // 与上游默认请求上限一致。只裁剪完整的历史问答，不截断最新输入或混用其它服务生成摘要。
        int remaining = 48000 - system.Length - current.Length;
        if (remaining < 0) throw new InvalidOperationException("当前消息超过 ChatVPet 请求字符上限，请缩短输入。");
        int start = turns.Count - 1;
        while (start >= 2 && (remaining -= turns[start - 2].Content.Length + turns[start - 1].Content.Length) >= 0) start -= 2;
        var wire = new JArray(new JObject { ["role"] = "system", ["content"] = system });
        foreach (var (role, content) in turns.Skip(start)) wire.Add(new JObject { ["role"] = role, ["content"] = content });
        var temperature = Node.EnableAdvanced ? Node.Temperature : 0.7;
        var maxTokens = Node.EnableAdvanced ? Node.MaxTokens : 512;
        if (!double.IsFinite(temperature) || temperature < 0 || maxTokens <= 0)
            throw new InvalidOperationException("请检查 ChatVPet 温度和最大输出设置。");
        var payload = new JObject
        {
            ["model"] = ModelId(), ["messages"] = wire, ["temperature"] = temperature, ["max_tokens"] = maxTokens,
            ["frequency_penalty"] = 0.2, ["repetition_penalty"] = 1.08
        };
        if (temperature > 0) payload["top_p"] = 0.9;
        var json = await RequestAsync(payload, token).ConfigureAwait(false);
        // 即使本地拒绝了截断/格式错误的回复，服务端本次已经消耗的用量也要记入该节点。
        if (json["usage"] is JObject usage && long.TryParse(usage["total_tokens"]?.ToString(), out var tokens) && tokens > 0)
            LastTokenUsage = tokens;
        if (json["choices"] is not JArray { Count: > 0 } choices || choices[0] is not JObject choice ||
            choice["finish_reason"]?.ToString() != "stop" || choice["message"] is not JObject message ||
            message["tool_calls"] is JArray { Count: > 0 } || message["content"] is not JValue { Value: string reply })
            throw new InvalidOperationException("ChatVPet 未返回完整对白，请检查模型和最大输出长度。");
        return ParseModelReply(ReasoningFilter.Strip(reply).Trim());
    }

    private static readonly Regex Header = new(@"\G[ \t]*\[([a-zA-Z][a-zA-Z0-9_]*)(?::([a-zA-Z]+))?\]", RegexOptions.CultureInvariant);

    private static string ParseModelReply(string reply)
    {
        const string invalid = "ChatVPet 回复协议不正确，请确认服务加载的是 ChatVPet 对话模型。";
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? expression = null;
        var offset = 0;
        while (Header.Match(reply, offset) is { Success: true } match)
        {
            var name = match.Groups[1].Value;
            if (!tags.Add(name)) throw new InvalidOperationException(invalid);
            if (name.Equals("expression", StringComparison.OrdinalIgnoreCase))
            {
                expression = match.Groups[2].Value.ToLowerInvariant();
                if (!IsExpression(expression)) throw new InvalidOperationException(invalid);
            }
            else if (match.Groups[2].Success) throw new InvalidOperationException(invalid);
            offset += match.Length;
        }
        if ((offset < reply.Length && reply[offset] == '[') || (expression == null && !tags.Contains("animation")) ||
            (tags.Contains("quit") && (expression == null || tags.Count != 2))) throw new InvalidOperationException(invalid);
        // delegate、quit 等仅表示意图，不能作为 VPetLLM 的操作授权。
        return ToSay(reply[offset..], expression);
    }
}
