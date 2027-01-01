using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VPetLLM.Core.Abstractions.Base;
using VPetLLM.Core.Data.Database;
using VPetLLM.Core.Providers.Chat;
using VPetLLM.Core.Routing;
using VPetLLM.Core.Services;
using VPetLLM.Core.Tools;
using VPetLLM.Handlers.Core;
using VPetLLM.Utils.Common;

namespace VPetLLM.PerfChecks;

internal static class ProtocolChecks
{
    private static readonly Assembly Core = typeof(ChatCoreBase).Assembly;
    private static readonly MethodInfo Read = Core.GetType("VPetLLM.Core.Providers.Chat.ChatStream")!.GetMethod("ReadAsync")!;

    private static void CheckSayQuotes()
    {
        foreach (var (open, close) in new[] { ('"', '"'), ('“', '”'), ('‘', '’'), ('"', '”'), ('‘', '"') })
        {
            var quoted = $"{open}好{close}";
            var simple = CommandFormatParser.ExtractSayText(quoted);
            var wrapped = CommandFormatParser.ExtractSayText($"say({quoted}, happy)");
            var multiline = CommandFormatParser.ExtractSayText($"{open}好\n呀{close}, happy, touch_head");
            if (simple != "好" || wrapped != "好" || multiline != "好\n呀")
                throw new Exception($"Say {open}{close} lengths: simple={simple.Length}, wrapped={wrapped.Length}, multiline={multiline.Length}");
            if (CommandFormatParser.ParseSayParameters($"say({quoted}, happy, touch_head)") != ("好", "happy", "touch_head") ||
                CommandFormatParser.ParseSayParameters($"{quoted}, “happy”, \"touch_head\"") != ("好", "happy", "touch_head") ||
                CommandFormatParser.ParseSayParameters($"{quoted}, , touch_body") != ("好", null, "touch_body"))
                throw new Exception("Bubble text and animation parameters must stay separate");
        }
        const string reply = "<|say_begin|>“早上好”, happy, touch_head<|say_end|>"
            + "<|talk_begin|>‘第一行\n第二行’<|talk_end|>";
        var texts = CommandFormatParser.ExtractAllSayTexts(reply);
        if (!texts.SequenceEqual(new[] { "早上好", "第一行\n第二行" }))
            throw new Exception($"TTS preload expected 2 smart-quoted lines, got {texts.Count}");
        if (CommandFormatParser.ParseSayParameters("“早安”，happy，touch_head") != ("早安", "happy", "touch_head") ||
            CommandFormatParser.ExtractSayText("\"早安\", happy, touch_head, extra") != "早安" ||
            CommandFormatParser.ExtractSayText("‘早安’。") != "早安")
            throw new Exception("Unusual punctuation or extra parameters suppressed speech");
        foreach (var line in new[] { "他说“好”, 然后走了", "I’m here", "她说‘早点睡’", SmartMessageProcessor.SanitizeForSayMarker("他说 \"hi\", 然后走了") })
            if (CommandFormatParser.ExtractSayText($"\"{line}\", happy") != line ||
                CommandFormatParser.ExtractSayText($"“{line}”, happy") != line)
                throw new Exception("Quotes inside say text were changed or truncated");
        if (CommandFormatParser.ExtractSayText("I’m here, don’t worry") != "" ||
            CommandFormatParser.ExtractSayText("“未闭合") != "" ||
            CommandFormatParser.ExtractSayText("“I’m here") != "")
            throw new Exception("Unquoted or incomplete text must not trigger TTS preload");
        Console.WriteLine("say/talk: OK (TTS preload, bubble animations, mixed quotes, nested text, multiline)");
    }

    public static async Task<int> RunAsync()
    {
        CheckSayQuotes();
        InterruptManager.BeginSession();
        CheckRequests();
        CheckEstimates();
        CheckConnectionPool();
        CheckTextTurn();
        CheckChannelSwitch();
        await CheckChannelQuotaAsync();
        await CheckFreeProbeAsync();
        var settings = (Setting)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Setting));
        settings.ChatVPetNodes = [new Setting.ChatVPetNodeSetting { Priority = 50 }];
        settings.OpenAI = new();
        settings.AddChannel(new Setting.OpenAINodeSetting { Priority = 10 });
        settings.SyncPrimaryProvider();
#if WINDOWS
        const Setting.LLMType expected = Setting.LLMType.ChatVPet;
#else
        const Setting.LLMType expected = Setting.LLMType.OpenAI;
#endif
        var primary = ChannelRouter.Plan(settings, "Chat").Single();
        if (settings.Provider != expected || primary != QuickSetupService.GetPrimaryChannel(settings) ||
            !settings.ChatVPetNodes.Single().Enabled || (primary is Setting.ChatVPetNodeSetting) != (expected == Setting.LLMType.ChatVPet))
            throw new Exception("Host channel availability must match settings and preserve the other host's configuration");
        var direct = (Setting.ChatVPetNodeSetting)Setting.CreateChannel(Setting.ChannelKind.ChatVPet);
        direct.Priority = 100;
        settings.AddChannel(direct);
        settings.SyncPrimaryProvider();
        if (settings.Provider != Setting.LLMType.ChatVPet || ChannelRouter.Plan(settings, "Chat").Single() != direct ||
            direct.UsePlugin || QuickSetupService.GetPrimaryChannel(settings) != direct)
            throw new Exception("Direct ChatVPet must be available on both hosts");
        await ChatBench.CheckChatVPetAsync(direct);
        await CheckStream("Completions", """
            : heartbeat
            data: not-json
            data: {"choices":[]}
            data:{"choices":[{"delta":{"content":"<|say_be"}}]}
            data: {"choices":[{"delta":{"content":"gin|>😀\n你好<|say_end|>"}}]}
            data: {"usage":{"total_tokens":19},"choices":[]}
            data: [DONE]
            data: {"choices":[{"delta":{"content":"extra"}}]}
            """, "<|say_begin|>😀\n你好<|say_end|>", 19);
        await CheckStream("Responses", """
            event: response.output_text.delta
            data: {"type":"response.output_text.delta","delta":"好"}
            data: {"type":"response.output_text.done","text":"好"}
            data: {"type":"response.completed","response":{"usage":{"total_tokens":23}}}
            """, "好", 23);
        await CheckStream("Responses", """
            data: {"type":"response.failed","response":{"error":{"message":"limit"}}}
            data: {"type":"error","message":"second"}
            """, "", 0, "limit");
        await CheckStream("Responses", """data: {"type":"error","error":{"message":"busy"}}""", "", 0, "busy");
        await CheckStream("Gemini", """
            data: {"candidates":[{"content":{"parts":[{"text":"电影"}]}}]}
            data: {"usageMetadata":{"totalTokenCount":9}}
            """, "电影", 9);
        await CheckStream("Ollama", """
            {"message":{"content":"a"},"done":false}
            {"message":{"content":"b"},"done":true,"prompt_eval_count":11,"eval_count":2}
            {"message":{"content":"extra"}}
            """, "ab", 13);

        using var source = new StalledStream();
        using var content = new StreamContent(source);
        await using var processor = new StreamingCommandProcessor(_ => Task.CompletedTask);
        var pending = ReadStream(content, processor, "Completions", _ => { });
        await source.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(2));
        InterruptManager.Interrupt();
        var partial = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        InterruptManager.BeginSession();
        if (partial.Text != "前半段") throw new Exception("interrupted text lost");
        Console.WriteLine("protocols: OK (JSON, tools, fallback, edited history, proxy isolation, atomic turns, four stream formats, errors, cancellation)");
        return 0;
    }

    private static async Task CheckChannelQuotaAsync()
    {
        var quota = Core.GetType("VPetLLM.Core.Providers.Chat.ChannelQuota")!;
        MethodInfo Method(string name) => quota.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;
        object? Field(object? data, string name) => data?.GetType().GetProperty(name)!.GetValue(data);
        void Parse(string body, decimal? left, string? unit, string host = "example.test", bool unlimited = false)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var result = Method("Parse").Invoke(null, [doc.RootElement, host]);
            if ((decimal?)Field(result, "Remaining") != left || (string?)Field(result, "Unit") != unit ||
                (Field(result, "Unlimited") is true) != unlimited) throw new Exception("Unexpected quota for " + body);
        }
        Parse("""{"balance_infos":[{"currency":"CNY","total_balance":"3.05"}]}""", 3.05m, "CNY");
        Parse("""{"data":{"totalBalance":"0"}}""", 0, "CNY", "api.siliconflow.cn");
        Parse("""{"data":{"available_balance":23.5}}""", 23.5m, "USD", "api.moonshot.ai");
        Parse("""{"data":{"limit_remaining":0.125,"usage":10}}""", .125m, "USD", "openrouter.ai");
        Parse("""{"data":{"limit_remaining":null,"usage":3}}""", null, null, "openrouter.ai");
        Parse("""{"data":{"total_available":0,"unlimited_quota":true}}""", null, "", unlimited:true);
        Parse("""{"vpet_quota":{"limit":5000000,"remaining":-0.25}}""", -.25m, "tokens");
        Parse("""{"usage":{"total_tokens":300}}""", null, null);
        Parse("""{"success":false,"data":{"balance":10}}""", null, null);
        foreach (var invalid in new[] { "http://example.test/v1", "https://user@example.test/", "https://example.test/?key=test" })
            if (Method("Endpoint").Invoke(null, [invalid]) != null) throw new Exception("Invalid quota endpoint accepted");

        using var port = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var prefix = $"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}/";
        port.Stop();
        using var server = new HttpListener();
        server.Prefixes.Add(prefix);
        server.Start();
        var settings = (Setting)RuntimeHelpers.GetUninitializedObject(typeof(Setting));
        var url = prefix + "tenant/v1";
        var nodes = new Setting.ChannelNodeBase[] {
            new Setting.OpenAINodeSetting { Url = url + "/responses", ApiKey = "first,second" },
            new Setting.GeminiNodeSetting { Url = url, ApiKey = "first" },
            new Setting.GeminiNodeSetting { Url = url, ApiKey = "first", UseOpenAIAuth = true },
            new Setting.ChatVPetNodeSetting { ApiUrl = url + "/chat/completions", ApiKey = "first" },
            new Setting.OllamaNodeSetting { Url = url }, new Setting.LMStudioNodeSetting { Url = url } };
        foreach (var node in nodes)
        {
            var endpoint = new Uri(node.Endpoint!);
            var path = ((string[])Method("Paths").Invoke(null, [endpoint])!)[0];
            var task = (Task)Method("QueryAsync").Invoke(null, [settings, node, endpoint, path, CancellationToken.None])!;
            var ctx = await server.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(3));
            var native = node is Setting.GeminiNodeSetting { UseOpenAIAuth: false };
            var bearer = !native && node is not (Setting.OllamaNodeSetting or Setting.LMStudioNodeSetting);
            if (ctx.Request.HttpMethod != "GET" || ctx.Request.HasEntityBody || ctx.Request.RawUrl != "/tenant/v1/quota" ||
                ctx.Request.Headers["Authorization"] != (bearer ? "Bearer first" : null) ||
                ctx.Request.Headers["x-goog-api-key"] != (native ? "first" : null)) throw new Exception("Quota request isolation");
            ctx.Response.Close("""{"data":{"remaining_tokens":12.25}}"""u8.ToArray(), false);
            await task;
            if (Field(Field(task, "Result"), "Remaining") is not 12.25m || node.Stats.RequestCount != 0)
                throw new Exception("Quota read changed channel accounting");
        }
        Console.WriteLine("quota: OK (provider units, usage vs balance, GET, per-channel auth, no inference)");
    }

    private static void CheckConnectionPool()
    {
        var pool = Core.GetType("VPetLLM.Utils.Network.HttpHandlerPool")!;
        var create = pool.GetMethod("CreateForProxy")!.CreateDelegate<Func<IWebProxy?, TimeSpan, HttpClient>>();
        var get = pool.GetMethod("GetHandler")!.CreateDelegate<Func<Func<HttpClientHandler>, HttpClientHandler>>();
        var clear = pool.GetMethod("InvalidateAll")!.CreateDelegate<Action>();
        clear();
        var proxy = new WebProxy("http://127.0.0.1:18801");
        using var first = create(proxy, TimeSpan.FromSeconds(1));
        first.DefaultRequestHeaders.Add("X-Test", "only-first");
        using var next = create(new WebProxy(proxy.Address!), TimeSpan.FromSeconds(2));
        using var direct = create(null, TimeSpan.FromSeconds(3));
        var shared = get(() => new HttpClientHandler { Proxy = new WebProxy(proxy.Address!) });
        var other = get(() => new HttpClientHandler { Proxy = new WebProxy("http://127.0.0.1:18802") });
        var system = get(() => new HttpClientHandler { UseProxy = true });
        var none = get(() => new HttpClientHandler { UseProxy = false });
        if (!ReferenceEquals(shared.Proxy, proxy) || !shared.UseProxy || other == shared || none.UseProxy ||
            system == none || shared == system || next.DefaultRequestHeaders.Contains("X-Test") ||
            first.Timeout.TotalSeconds != 1 || next.Timeout.TotalSeconds != 2)
            throw new Exception("handler reuse or proxy/client isolation failed");
        clear();
        if (get(() => new HttpClientHandler { Proxy = proxy }) == shared) throw new Exception("stale proxy after rotation");
    }

    private static void CheckTextTurn()
    {
        var directory = Directory.CreateTempSubdirectory("vpet-turn-");
        try
        {
            string path = Path.Combine(directory.FullName, "history;test.db");
            using var db = new ChatHistoryDatabase(path);
            var add = typeof(ChatHistoryDatabase).GetMethod("AddTextTurn", BindingFlags.Instance | BindingFlags.NonPublic)!
                .CreateDelegate<Action<string, Message, Message>>(db);
            var user = new Message { Role = "user", Content = "a\n'😀", UnixTime = 1710000000, StatusInfo = "状态" };
            var assistant = new Message { Role = "assistant", Content = "reply" };
            add("chat", user, assistant);
            using (var connection = global::VPetLLM.Utils.Data.SQLiteHelper.OpenConnection(path))
            using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    CREATE TRIGGER reject_reply BEFORE INSERT ON chat_history WHEN NEW.role = 'assistant'
                    BEGIN SELECT RAISE(ABORT, 'reply rejected'); END;
                    """;
                command.ExecuteNonQuery();
            }
            try { add("chat", user, assistant); throw new Exception("write failure not propagated"); }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19) { }
            using var reopened = new ChatHistoryDatabase(path);
            var rows = reopened.GetHistory("chat");
            if (rows.Count != 2 || rows[0].Role != user.Role || rows[0].Content != user.Content ||
                rows[0].StatusInfo != user.StatusInfo || rows[0].UnixTime != user.UnixTime ||
                rows[1].Role != assistant.Role || rows[1].Content != assistant.Content || rows[1].UnixTime is not null ||
                rows[1].StatusInfo is not null || reopened.GetHistory("other").Count != 0)
                throw new Exception("partial or incorrect turn in history");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    private static Task<(string Text, long Usage, string? Error)> ReadStream(HttpContent content,
        StreamingCommandProcessor processor, string format, Action<string> onChunk, ulong? freeAccount = null) =>
        (Task<(string, long, string?)>)Read.Invoke(null, [content, processor, onChunk,
            Enum.Parse(Read.GetParameters()[3].ParameterType, format), freeAccount])!;

    private static async Task CheckStream(string format, string frames, string expected, long usage, string? error = null,
        ulong? freeAccount = null)
    {
        var chunks = new StringBuilder();
        var commands = new List<string>();
        using var content = new StringContent(frames);
        await using var processor = new StreamingCommandProcessor(cmd => { commands.Add(cmd); return Task.CompletedTask; });
        var result = await ReadStream(content, processor, format, chunk => chunks.Append(chunk), freeAccount);
        await processor.CompleteAsync();
        if (result != (expected, usage, error) || chunks.ToString() != expected ||
            !commands.SequenceEqual(expected.StartsWith("<|") ? [expected] : Array.Empty<string>()))
            throw new Exception($"{format}: {result}");
    }

    private static async Task CheckFreeQuotaAsync()
    {
        var quota = Core.GetType("VPetLLM.Core.Providers.Chat.FreeChatQuota")!;
        var read = quota.GetMethod("ReadResponseAsync", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<ulong, HttpResponseMessage, CancellationToken, Task<bool>>>();
        decimal? Left() => (decimal?)quota.GetProperty("Remaining")!.GetValue(null);
        long? Limit() => (long?)quota.GetProperty("Limit")!.GetValue(null);
        if (Limit() != null || Left() != null) throw new Exception("unsynced Free quota must be unknown");
        var offset = TimeSpan.FromHours(8);
        long Midnight() => new DateTimeOffset(DateTimeOffset.UtcNow.ToOffset(offset).Date.AddDays(1), offset).ToUnixTimeSeconds();
        async Task<bool> Reply(int status, string? left, string body = "{}", ulong account = 0, long? reset = null, string limit = "5000000")
        {
            using var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) };
            if (left != null)
            {
                response.Headers.Add("X-VPet-Quota-Limit", limit);
                response.Headers.Add("X-VPet-Quota-Remaining", left);
                response.Headers.Add("X-VPet-Quota-Reset", (reset ?? Midnight()).ToString());
            }
            return await read(account, response, CancellationToken.None);
        }

        const string daily = """{"error":{"code":"free_daily_token_limit","remaining_tokens":0}}""";
        var expiry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action notify = () => { if (Left() == null) expiry.TrySetResult(); };
        var changed = quota.GetEvent("Changed")!;
        changed.AddEventHandler(null, notify);
        try
        {
            long reset = Math.Min(Midnight(), DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 2);
            if (await Reply(200, "-0.25", reset: reset) || Left() != -0.25m) throw new Exception("last answer dropped");
            await expiry.Task.WaitAsync(TimeSpan.FromSeconds(4));
            if (await Reply(429, "0", daily, reset: reset) || Left() != null || Limit() != null) throw new Exception("stale 429 relocked quota");
        }
        finally { changed.RemoveEventHandler(null, notify); }

        if (await Reply(429, null, """{"error":{"code":"free_tps_limit"}}""") || Left() != null ||
            !await Reply(429, null, daily, account: 77) || Left() != null ||
            await Reply(429, null, """{"error":{"code":"free_daily_token_limit","remaining_tokens":1}}""") || Left() != 1 || Limit() != null ||
            await Reply(429, "0.75", """{"error":{"code":"free_tps_limit"}}""") || Left() != 0.75m)
            throw new Exception("TPS, legacy daily balance or account isolation");
        string frames = $$$"""
            data: {"choices":[{"delta":{"content":"OK"}}],"usage":{"total_tokens":19}}
            data: {"choices":[],"vpet_quota":{"limit":5000000,"remaining":-0.25,"reset":{{{Midnight()}}}}}
            data: [DONE]
            """;
        await CheckStream("Completions", frames, "OK", 19);
        if (Left() != 0.75m) throw new Exception("non-Free stream changed quota");
        await CheckStream("Completions", frames, "OK", 19, freeAccount: 0);
        if (Left() != -0.25m || await Reply(200, "100") || Left() != -0.25m || !await Reply(429, "-0.25"))
            throw new Exception("SSE balance or stale same-day response");
        await CheckBlockedRoutingAsync();
        var refresh = quota.GetMethod("ReadFrame", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<ulong, System.Text.Json.JsonElement, bool>>();
        using var data = System.Text.Json.JsonDocument.Parse($$$"""{"limit":10000000,"remaining":4999999.75,"reset":{{{Midnight()}}}}""");
        if (!refresh(0, data.RootElement) || Limit() != 10_000_000 || Left() != 4999999.75m ||
            await Reply(200, "42") || Limit() != 10_000_000 ||
            !await Reply(429, "-0.25", limit: "5000000") || Limit() != 5_000_000 || Left() != -.25m ||
            await Reply(200, "123456.75", limit: "5123457") || Limit() != 5_123_457 || Left() != 123456.75m ||
            !await Reply(429, "0", limit: "5123457") || Left() != 0)
            throw new Exception("same-day Free quota change, refresh or stale balance");
        Console.WriteLine("Free quota headers, legacy 429, TPS, SSE, expiry, account isolation and dispatch passed");
    }

    private sealed class Alternate : ChatCoreBase
    {
        public override string Name => "alternate";
        public override Task<string> Chat(string prompt) => Chat(prompt, false);
        public override Task<string> Chat(string prompt, bool isRetry) { ResponseHandler("OK"); return Task.FromResult(""); }
        public override Task<string> Summarize(string s, string u, string purpose) => Task.FromResult("OK");
    }

    private static async Task CheckBlockedRoutingAsync()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var host = (global::VPetLLM.VPetLLM)RuntimeHelpers.GetUninitializedObject(typeof(global::VPetLLM.VPetLLM));
        host.Settings = (Setting)RuntimeHelpers.GetUninitializedObject(typeof(Setting));
        var free = new Setting.FreeNodeSetting { Priority = 9, EnableVision = true };
        var alternate = new Setting.OpenAINodeSetting { Priority = 1 };
        host.Settings.EnableFallback = true;
        host.Settings.Free = new() { FreeNodes = [free] };
        host.Settings.OpenAI = new();
        host.Settings.AddChannel(alternate);
        var route = (RoutedChatCore)RuntimeHelpers.GetUninitializedObject(typeof(RoutedChatCore));
        typeof(ChatCoreBase).GetField("<Settings>k__BackingField", flags)!.SetValue(route, host.Settings);
        typeof(RoutedChatCore).GetField("_workerLock", flags)!.SetValue(route, new object());
        var workers = new ConditionalWeakTable<Setting.ChannelNodeBase, ChatCoreBase>();
        workers.Add(alternate, new Alternate());
        typeof(RoutedChatCore).GetField("_workers", flags)!.SetValue(route, workers);
        var errors = new List<string>();
        var replies = new List<string>();
        route.SetErrorHandler(errors.Add);
        route.SetResponseHandler(replies.Add);
        host.ChatCore = route;
        var instance = typeof(global::VPetLLM.VPetLLM).GetProperty("Instance")!;
        instance.SetValue(null, host);
        ChatDispatcher.MarkHostReady();
        try
        {
            foreach (var source in new[] { ChatPriority.Plugin, ChatPriority.Interaction, ChatPriority.System, ChatPriority.User })
                await ChatDispatcher.SubmitAsync("test", source, newRound: true).WaitAsync(TimeSpan.FromSeconds(3));
            await route.ChatWithImages("image", [new byte[] { 42 }]);
            if (errors.Count != 2 || errors.Any(e => !e.Contains("UTC+8")) || replies.Count != 0 ||
                route.LastChannel != null || workers.TryGetValue(free, out _) || free.Stats.RequestCount != 0)
                throw new Exception("exhausted Free triggered dispatch, automatic notice or fallback");
            alternate.Priority = 15;
            await ChatDispatcher.SubmitAsync("test", ChatPriority.User, newRound: true).WaitAsync(TimeSpan.FromSeconds(3));
            if (errors.Count != 2 || replies.Single() != "OK" || route.LastChannel != alternate)
                throw new Exception("exhausted Free affected another primary channel");
        }
        finally { instance.SetValue(null, null); }
    }

    private static void CheckRequests()
    {
        var type = Core.GetType("VPetLLM.Core.Providers.Chat.ChatRequest")!;
        var messages = new List<Message>
        {
            new() { Role = "system", Content = "" },
            new() { Role = "user", Content = "[Plugin Result: 天气] ☃\r\n\"ha\"\\", UnixTime = 1710000000, RequestNote = "附注" },
            new() { Role = "assistant", Content = "你好😀\u2028\t" },
            new() { Role = null, Content = null }
        };
        var text = Activator.CreateInstance(Core.GetType("VPetLLM.Core.Providers.Chat.TextMessages")!, messages)!;
        var old = messages.Select(m => new { role = m.Role, content = m.DisplayContent });
        if (JsonConvert.SerializeObject(text) != JsonConvert.SerializeObject(old) ||
            !JToken.DeepEquals(JToken.FromObject(text), JToken.FromObject(old)))
            throw new Exception("text messages changed");
        var definitions = new[] { new NativeToolDefinition { Name = "weather", Description = "天气" } };
        var tools = (NativeToolSession)Activator.CreateInstance(typeof(NativeToolSession),
            BindingFlags.NonPublic | BindingFlags.Instance, null, [definitions, null], null)!;
        foreach (var style in Enum.GetValues<ReasoningApiStyle>())
        foreach (var effort in Enum.GetValues<Setting.ThinkingEffort>())
        {
            object data = style == ReasoningApiStyle.Gemini
                ? new { contents = new[] { new { parts = new[] { new { text = "你好" } } } }, generationConfig = new { temperature = 0.8 } }
                : new { model = "local", stream = true, messages = new[] { new { role = "user", content = "\"图\"\n😀" } } };
            var body = Activator.CreateInstance(type, data, effort, style)!;
            var legacy = JObject.FromObject(data);
            ReasoningEffortHelper.Apply(legacy, effort, style);
            var original = legacy.ToString(Formatting.None);
            string Serialize() => (string)type.GetMethod("Serialize")!.Invoke(body, null)!;
            if (Serialize() != original) throw new Exception($"{style}/{effort} payload changed");
            if (style == ReasoningApiStyle.Gemini) tools.AttachGeminiTools(legacy);
            else
            {
                if (style == ReasoningApiStyle.OpenAIResponses) tools.AttachOpenAiResponsesTools(legacy);
                else tools.AttachOpenAiTools(legacy);
                legacy["stream"] = false;
            }
            var withTools = (JObject)type.GetMethod("WithTools")!.Invoke(body, [tools])!;
            if (!JToken.DeepEquals(withTools, legacy) || Serialize() != original)
                throw new Exception($"{style}/{effort} tools or fallback changed");
        }
    }

    private static void CheckChannelSwitch()
    {
        var settings = (Setting)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Setting));
        var free = new Setting.FreeNodeSetting { Id = 13, Priority = 14, MaxTokens = 2048, EnableStreaming = false };
        var legacy = new Setting.ChatVPetNodeSetting { Id = 15, Enabled = false };
        settings.ChatVPetNodes = [legacy];
        settings.Free = new() { FreeNodes = [free] };
        foreach (var fallback in new[] { false, true })
        {
            settings.EnableFallback = fallback;
            var cv = QuickSetupService.ApplyChannel(settings, QuickSetupService.BuildDraft(settings,
                Setting.ChannelKind.ChatVPet, null, "http://127.0.0.1:8080/v1", null, "chatvpet"));
            settings.SyncPrimaryProvider();
            if (settings.Provider != Setting.LLMType.ChatVPet || ChannelRouter.Plan(settings, "Chat").Single() != cv ||
                cv == legacy || legacy.Enabled || !legacy.UsePlugin) throw new Exception("direct/legacy channel mix-up");
            cv.Stats.FailureCount++;
            var restored = QuickSetupService.ApplyChannel(settings, QuickSetupService.BuildDraft(settings,
                Setting.ChannelKind.Free, null, null, null, null));
            settings.SyncPrimaryProvider();
            if (restored != free || settings.Provider != Setting.LLMType.Free || free.MaxTokens != 2048 ||
                free.EnableStreaming || free.Stats.FailureCount != 0 || settings.ChatVPetNodes.Count != 2 ||
                ChannelRouter.Plan(settings, "Chat").Single() != free) throw new Exception("switch back to Free failed");
            if (!fallback) settings.Free.FreeNodes.Insert(0, new Setting.FreeNodeSetting { Id = 17, Mode = Setting.ChannelMode.CompressionOnly });
        }
        Console.WriteLine("Free -> ChatVPet failure -> original Free, with and without fallback, passed");
    }

    private static async Task CheckFreeProbeAsync()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var worker = (FreeChatCore)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(FreeChatCore));
        var settings = (Setting)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Setting));
        typeof(ChatCoreBase).GetField("<Settings>k__BackingField", flags)!.SetValue(worker, settings);
        var attempt = typeof(FreeChatCore).GetMethod("TryChatWithNativeToolsAsync", flags)!;
        var request = Core.GetType("VPetLLM.Core.Providers.Chat.ChatRequest")!;
        var data = new { model = "local", stream = false, messages = new[] { new { role = "user", content = "hello" } } };
        var body = Activator.CreateInstance(request, data, Setting.ThinkingEffort.Default, ReasoningApiStyle.OpenAIChat)!;
        var tools = (NativeToolSession)Activator.CreateInstance(typeof(NativeToolSession), flags, null,
            [new[] { new NativeToolDefinition { Name = "weather" } }, null], null)!;
        async Task Check(int status, int? seconds, bool fallback, bool started = false, bool retry = false, bool cancel = false,
            bool quotaExhausted = false)
        {
            int calls = 0;
            async Task<HttpResponseMessage> Send(HttpContent content, CancellationToken token)
            {
                var payload = JObject.Parse(await content.ReadAsStringAsync(token));
                if (payload["tools"] == null) throw new Exception("missing probe tools");
                if (++calls == 1 && started) return new(HttpStatusCode.OK) { Content = new StringContent("""
                    {"choices":[{"message":{"tool_calls":[{"id":"x","function":{"name":"unregistered","arguments":"{}"}}]}}]}
                    """) };
                var r = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("""
                    {"error":{"message":"openai_error","type":"bad_response_status_code","param":"","code":"bad_response_status_code"}}
                    """) };
                if (seconds.HasValue) r.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds.Value));
                return r;
            }
            Func<HttpContent, CancellationToken, Task<HttpResponseMessage>> send = Send;
            var task = (Task)attempt.Invoke(worker, [body, tools, send, true, !retry])!;
            if (cancel) InterruptManager.Interrupt();
            try { await task.WaitAsync(TimeSpan.FromSeconds(4)); }
            catch (OperationCanceledException) when (cancel) { InterruptManager.BeginSession(); return; }
            catch (Exception ex) when (quotaExhausted && calls == 1 && ex.GetType().Name == "FreeQuotaExceededException") { return; }
            var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
            if (cancel || quotaExhausted || calls != (started ? 2 : 1) || (bool)result.GetType().GetField("FallBack")!.GetValue(result)! != fallback ||
                (bool)result.GetType().GetField("Completed")!.GetValue(result)! ||
                (string)request.GetMethod("Serialize")!.Invoke(body, null)! != JsonConvert.SerializeObject(data))
                throw new Exception($"unexpected Free probe result {status}/{seconds}/{started}/{retry}");
        }
        FreeToolCapability.ApplyCloudConfig(null);
        FreeToolCapability.Reset();
        await Check(503, null, true);
        await Check(503, 4, false);
        await Check(503, 0, false, retry: true);
        await Check(429, null, false);
        await Check(401, null, false);
        await Check(503, 0, false, started: true);
        await Check(503, 2, false, cancel: true);
        if (!FreeToolCapability.IsProbing()) throw new Exception("503 poisoned capability cache");
        FreeToolCapability.MarkSupported();
        await Check(503, 0, false);
        FreeToolCapability.Reset();
        Console.WriteLine("Free tool probe 503 recovery, retry cap, 401/429, after tool, cancellation and verdict passed");
        await CheckFreeQuotaAsync();
        await Check(200, null, false, started: true, quotaExhausted: true);
        var errors = new List<string>();
        worker.SetErrorHandler(errors.Add);
        if (await worker.Chat("blocked") != "" || await worker.ChatWithImages("blocked", [new byte[] { 1 }]) != "" ||
            errors.Count != 2 || errors.Any(e => !e.Contains("UTC+8"))) throw new Exception("Free preflight skipped");
        Console.WriteLine("Free worker preflight and exhausted tool response stopped without another call");
    }

    private static void CheckEstimates()
    {
        var message = new Message { Role = "user", Content = "中文", UnixTime = 1710000000 };
        void Check(Message m)
        {
            int expected = TokenCounter.EstimateTokenCount(m.DisplayContent);
            if (TokenCounter.EstimateMessagesTokenCount([m]) != (expected > 0 ? expected + 4 : 0))
                throw new Exception("stale token estimate");
        }
        Check(message);
        Check(message.WithContent("[Plugin Result: Weather] \"晴\"\n"));
        message.StatusInfo = "[Pet Status] hungry";
        Check(message);
        message.Content = "main\nquote \" and \\ \t";
        Check(message);
        message.MessageType = "System";
        message.RequestNote = "please try again";
        Check(message);
        message.UnixTime = null;
        Check(message);
        message.Role = "assistant";
        Check(message);
    }

    private sealed class StalledStream() : MemoryStream(Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"前半段\"}}]}\n"))
    {
        public readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length) return await base.ReadAsync(buffer, cancellationToken);
            Waiting.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
