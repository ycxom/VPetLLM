using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using VPetLLM.Core.Abstractions.Base;
using VPetLLM.Core.Data.Database;
using VPetLLM.Core.Data.Managers;
using VPetLLM.Core.Providers.Chat;
using VPetLLM.Core.Services;
using VPetLLM.Handlers.Core;
using VPetLLM.Utils.Common;

namespace VPetLLM.PerfChecks;

// 固定输入，允许用相同的检查程序分别加载改动前后的 VPetLLM.dll。全程不读用户的设置和历史库。
internal static class ChatBench
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Question = "周末想去看什么电影？";

    public static int Run()
    {
        var history = Corpus(10000);
        Measure("tokens/10000", 3, () => TokenCounter.EstimateMessagesTokenCount(history));
        var core = new Probe();
        foreach (var (size, budget) in new[] { (20, 0), (240, 32768), (2000, 8192), (10000, 8192) })
        {
            core.Seed(history.GetRange(0, size), budget);
            var output = core.Build();
            Console.WriteLine($"{size} messages, budget={budget}, wire={Digest(output)}");
            Measure($"history+budget+display/{size}", Math.Max(2, 8000 / size), () => core.Build().Length);
        }

        var service = Golden.CreateService(history);
        var search = typeof(MemoryRetrievalService).GetMethod("BuildRawResultsAsync", Private)!
            .CreateDelegate<Func<string, int?, int?, Task<string>>>(service);
        string Search(int i) => search(Golden.Queries[i], null, 500).GetAwaiter().GetResult();
        var sample = string.Join('\n', Enumerable.Range(0, 6).Select(Search));
        if (sample.Length < 50) throw new Exception("Empty retrieval result");
        Console.WriteLine($"retrieval digest={Digest(sample)}");
        Measure("local search/10000 x 6 queries", 1, () =>
        {
            int length = 0;
            for (int i = 0; i < 6; i++) length += Search(i).Length;
            return length;
        });
        return 0;
    }

    // 复现 TalkBox 提交已收齐的多命令回复，计时至命令回调结束，不调用渲染或语音。
    public static int CompleteReply()
    {
        var host = (global::VPetLLM.VPetLLM)RuntimeHelpers.GetUninitializedObject(typeof(global::VPetLLM.VPetLLM));
        host.Settings = (Setting)RuntimeHelpers.GetUninitializedObject(typeof(Setting));
        var commands = new[] { "<|say_begin|>" + new string('好', 384) + "<|say_end|>",
            "<|happy_begin|>1<|happy_end|>", "<|say_begin|>收到🌱<|say_end|>" };
        var text = string.Concat(commands);
        var feed = typeof(StreamingCommandProcessor).GetMethod("AddCompleteMessage")?
            .CreateDelegate<Action<StreamingCommandProcessor, string>>();
        Measure("complete reply/3 commands", 4, () =>
        {
            var seen = new List<string>();
            var parser = new StreamingCommandProcessor(command => { seen.Add(command); return Task.CompletedTask; }, host);
            if (feed is not null) feed(parser, text);
            else foreach (char ch in text) parser.AddText(ch.ToString());
            parser.CompleteAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (!seen.SequenceEqual(commands) || parser.GetFullText() != text) throw new Exception("Complete reply changed");
            return seen.Count;
        });
        return 0;
    }

    // 单独计量 LLMEntryPoint 使用的独占路径，不包含网络、推理或气泡绘制。
    public static int Dispatch()
    {
        var field = typeof(ChatDispatcher).GetField("_sendStub", BindingFlags.NonPublic | BindingFlags.Static)!;
        Func<string, IReadOnlyList<byte[]>?, bool, Task<string>> send = (text, _, _) => Task.FromResult(text);
        field.SetValue(null, send);
        try
        {
            Measure("exclusive dispatch", 1, () =>
            {
                var reply = ChatDispatcher.SubmitAsync(Question, ChatPriority.Plugin, source: "bench", exclusive: true, isRetry: true)
                    .WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                if (reply != Question) throw new Exception("wrong exclusive reply");
                return reply.Length;
            });
            return 0;
        }
        finally { field.SetValue(null, null); }
    }

    // 独立运行于两套工坊 DLL，无 ChatVPetProcess 依赖，也不启动桌宠或读取用户配置。
    internal static async Task CheckChatVPetAsync(Setting.ChatVPetNodeSetting node)
    {
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var root = $"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}/";
        port.Stop();
        using var server = new HttpListener();
        server.Prefixes.Add(root);
        server.Start();
        node.ApiUrl = root;
        node.EnableAdvanced = true;
        node.Temperature = 0;
        node.MaxTokens = 160;
        var host = new Probe();
        var worker = (ChatCoreBase)Activator.CreateInstance(typeof(ChatCoreBase).Assembly.GetType(
            "VPetLLM.Core.Providers.Chat.ChatVPetChatCore")!, Private, null, [node, host], null)!;
        string? reply = null;
        worker.SetResponseHandler(s => reply = s);
        foreach (var lang in new[] { "zh", "en", "zh-Hant" })
        {
            host.UseLanguage(lang);
            var task = worker.Chat(Question);
            var ctx = await server.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(6));
            using var reader = new StreamReader(ctx.Request.InputStream);
            var request = Newtonsoft.Json.Linq.JObject.Parse(await reader.ReadToEndAsync());
            var prompt = (string)request["messages"]![0]!["content"]!;
            if (ctx.Request.Url!.AbsolutePath != "/v1/chat/completions" || ctx.Request.Headers["Authorization"] != null ||
                (int?)request["max_tokens"] != 160 || request["top_p"] != null || prompt.Contains("{name}") ||
                !prompt.Contains(lang switch { "en" => "Lolis", "zh-Hant" => "蘿莉斯", _ => "萝莉斯" }))
                throw new Exception("ChatVPet direct endpoint, language or sampling mismatch");
            ctx.Response.Close(Encoding.UTF8.GetBytes("""
                {"choices":[{"finish_reason":"stop","message":{"content":"[expression:gentle][quit]\n再见"}}],"usage":{"total_tokens":6}}
                """), false);
            await task;
            if (worker.LastCallFailed || worker.LastTokenUsage != 6 || reply != "<|say_begin|> \"再见\", gentle <|say_end|>")
                throw new Exception("ChatVPet direct usage or output mismatch");
            reply = null;
        }
        Console.WriteLine("ChatVPet direct loopback without plugin passed for zh, zh-Hant and en");
    }

    // 真正的 OpenAI 文本请求，含 HTTP、响应解析和两条历史的 SQLite 写入。没有模型推理时间。
    public static int Loopback(bool streaming = false, bool transportOnly = false, bool matched = false)
    {
        var directory = Directory.CreateTempSubdirectory("vpetllm-chat-");
        var path = Path.Combine(directory.FullName, "chat.db");
        // matched 对同一问题和 192 字符的相同回答分别跑两种传输，三种历史长度各占一份。
        var repetitions = matched ? 24 : streaming ? 256 : 0;
        var reply = "<|say_begin|>" + (repetitions == 0 ? "OK" : string.Concat(Enumerable.Repeat("周末看电影吧！", repetitions))) + "<|say_end|>";
        var frames = new StringBuilder();
        if (streaming)
        {
            for (int i = 0; i < reply.Length; i += 2)
            {
                var part = reply.Substring(i, Math.Min(2, reply.Length - i));
                frames.Append("data: ").Append(Newtonsoft.Json.JsonConvert.SerializeObject(new
                {
                    choices = new[] { new { delta = new { content = part } } }
                })).Append("\n\n");
            }
            frames.Append("data: {\"usage\":{\"total_tokens\":7}}\n\ndata: [DONE]\n\n");
        }
        var response = streaming ? Encoding.UTF8.GetBytes(frames.ToString())
            : Encoding.UTF8.GetBytes(Newtonsoft.Json.JsonConvert.SerializeObject(new
            {
                choices = new[] { new { message = new { content = reply } } }, usage = new { total_tokens = 7 }
            }));
        using var listener = new HttpListener();
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var url = $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        probe.Stop();
        listener.Prefixes.Add(url);
        listener.Start();
        string lastRequest = "";
        var server = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { break; }
                using var reader = new StreamReader(ctx.Request.InputStream);
                lastRequest = await reader.ReadToEndAsync();
                ctx.Response.ContentType = streaming ? "text/event-stream" : "application/json";
                ctx.Response.Close(response, false);
            }
        });
        try
        {
            using var db = new ChatHistoryDatabase(path);
            var core = new Probe();
            Set(core.HistoryManager, "_database", db);
            Set(core.HistoryManager, "_providerName", "OpenAI");
            var node = new Setting.OpenAINodeSetting { Name = "bench", Model = "local", Url = url + "v1", Enabled = true,
                EnableStreaming = streaming, EnableToolCall = false };
            var chat = (OpenAIChatCore)Activator.CreateInstance(typeof(OpenAIChatCore), Private, null, [node, core], null)!;
            var cases = streaming && !matched ? new[] { (20, 0) } : new[] { (20, 0), (240, 32768), (2000, 8192) };
            int calls = matched ? 6 : streaming ? 2 : 10;
            var chunks = new StringBuilder();
            int replies = 0;
            chat.SetResponseHandler(value => { if (value == reply) replies++; });
            chat.SetStreamingChunkHandler(value => chunks.Append(value));
            foreach (var (size, budget) in cases)
            {
                var messages = Corpus(size);
                core.Seed(messages, budget);
                int Send()
                {
                    chunks.Clear();
                    replies = 0;
                    chat.Chat(Question, false).GetAwaiter().GetResult();
                    if (chat.LastCallFailed || chat.LastTokenUsage != 7 || messages.Count != size + 2 || messages[^2].Content != Question ||
                        messages[^1].Content != reply || replies != 1 || (streaming && !chunks.Equals(reply.AsSpan())))
                        throw new Exception("OpenAI loopback did not complete");
                    messages.RemoveRange(size, 2);
                    return lastRequest.Length;
                }
                Send();
                var digest = Digest(lastRequest);
                if (transportOnly)
                {
                    // 用刚刚抓到的同一份请求测量本机 HTTP 往返，排除模型、消息组装、解析和数据库。
                    using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
                    using var content = new StringContent(lastRequest, Encoding.UTF8, "application/json");
                    var endpoint = new Uri(url + "v1/chat/completions");
                    Measure($"HTTP only/{size}", calls, () =>
                    {
                        using var result = client.PostAsync(endpoint, content).GetAwaiter().GetResult();
                        result.EnsureSuccessStatusCode();
                        return result.Content.ReadAsStringAsync().GetAwaiter().GetResult().Length;
                    });
                    if (Digest(lastRequest) != digest) throw new Exception("HTTP replay changed the request");
                    continue;
                }
                string mode = streaming ? "SSE" : "HTTP";
                Measure($"OpenAI {mode}+SQLite/{size}, {reply.Length} chars", calls, Send);
                if (Digest(lastRequest) != digest) throw new Exception("Request changed between iterations");
                Console.WriteLine($"wire={digest}, length={lastRequest.Length}");
            }
            var saved = db.GetHistory("OpenAI");
            int perCase = transportOnly ? 1 : 1 + calls * (3 + Samples);
            if (saved.Count != cases.Length * perCase * 2 ||
                saved.Where((message, i) => i % 2 == 0 ? message.Role != "user" || message.Content != Question
                    : message.Role != "assistant" || message.Content != reply).Any())
                throw new Exception("Unexpected number of persisted messages");
            return 0;
        }
        finally
        {
            listener.Stop();
            server.GetAwaiter().GetResult();
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

    private static List<Message> Corpus(int n)
    {
        var result = new List<Message>(n);
        string[] subjects = ["今天工作进展", "喜欢喝咖啡", "晚上吃饭", "VPet 插件", "周末去电影院", "昨晚睡得怎么样", "天气预报", "猫咪打盹", "准备出门"];
        var random = new Random(114);
        for (int i = 0; i < n; i++)
        {
            var text = $"第{i / 2}轮，{subjects[random.Next(subjects.Length)]}，{subjects[random.Next(subjects.Length)]}。";
            result.Add(i % 2 == 0
                ? new Message { Role = "user", Content = i % 22 == 0 ? "[Plugin Result: Weather] \"晴\"\n" + text : text,
                    UnixTime = 1710000000 + i, StatusInfo = i % 4 == 0 ? "[桌宠状态] 心情 80，体力 70" : null }
                : new Message { Role = "assistant", Content = $"<|say_begin|>{text}你想听听我的想法吗？<|say_end|>" });
        }
        return result;
    }

    private const int Samples = 11;

    internal static void Measure(string name, int count, Func<int> work)
    {
        var times = new double[Samples];
        var bytes = new long[Samples];
        for (int i = -3; i < Samples; i++)
        {
            var before = GC.GetTotalAllocatedBytes(true);
            var start = Stopwatch.GetTimestamp();
            int observed = 0;
            for (int n = 0; n < count; n++) observed += work();
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            if (observed <= 0) throw new Exception(name);
            if (i < 0) continue;
            times[i] = elapsed / count;
            bytes[i] = (GC.GetTotalAllocatedBytes(true) - before) / count;
        }
        Array.Sort(times);
        Array.Sort(bytes);
        Console.WriteLine($"{name,-36} {times[Samples / 2],10:F2} us/op {bytes[Samples / 2],12} B/op");
    }

    private static void Set(object obj, string name, object value) => obj.GetType().GetField(name, Private)!.SetValue(obj, value);

    private sealed class Probe : ChatCoreBase
    {
        public Probe()
        {
            var settings = (Setting)RuntimeHelpers.GetUninitializedObject(typeof(Setting));
            settings.KeepContext = true;
            settings.OverflowMode = Setting.ContextOverflowMode.Overflow;
            settings.PromptLanguage = "zh";
            settings.LLMRequestTimeoutSeconds = 5;
            var history = (HistoryManager)RuntimeHelpers.GetUninitializedObject(typeof(HistoryManager));
            Set(history, "_historyLock", new object());
            Set(history, "_settings", settings);
            typeof(ChatCoreBase).GetField("<Settings>k__BackingField", Private)!.SetValue(this, settings);
            typeof(ChatCoreBase).GetField("<HistoryManager>k__BackingField", Private)!.SetValue(this, history);
            typeof(ChatCoreBase).GetField("<SystemMessageProvider>k__BackingField", Private)!
                .SetValue(this, new SystemMessageProvider(settings, null!, null!));
        }

        public void UseLanguage(string language)
        {
            Settings!.PromptLanguage = language;
            Settings.KeepContext = false;
        }

        public void Seed(List<Message> history, int budget)
        {
            Settings!.MaxContextTokens = budget;
            Set(HistoryManager, "_history", history);
        }

        public string Build()
        {
            var history = CaptureOverflowCheckData(GetCoreHistoryCommonAsync(false).GetAwaiter().GetResult());
            history.Add(new Message { Role = "user", Content = Question });
            return string.Join('\n', InjectRecordsIntoHistory(history).Select(m => m.DisplayContent));
        }

        public override string Name => "bench";
        public override Task<string> Chat(string prompt) => throw new NotSupportedException();
        public override Task<string> Chat(string prompt, bool isRetry) => throw new NotSupportedException();
        public override Task<string> Summarize(string s, string u, string purpose) => throw new NotSupportedException();
    }
}
