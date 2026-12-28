using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VPetLLM.Core.Abstractions.Base;
using VPetLLM.Core.Data.Database;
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

    public static async Task<int> RunAsync()
    {
        InterruptManager.BeginSession();
        CheckRequests();
        CheckEstimates();
        CheckConnectionPool();
        CheckTextTurn();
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
        StreamingCommandProcessor processor, string format, Action<string> onChunk) =>
        (Task<(string, long, string?)>)Read.Invoke(null, [content, processor, onChunk,
            Enum.Parse(Read.GetParameters()[3].ParameterType, format)])!;

    private static async Task CheckStream(string format, string frames, string expected, long usage, string? error = null)
    {
        var chunks = new StringBuilder();
        var commands = new List<string>();
        using var content = new StringContent(frames);
        await using var processor = new StreamingCommandProcessor(cmd => { commands.Add(cmd); return Task.CompletedTask; });
        var result = await ReadStream(content, processor, format, chunk => chunks.Append(chunk));
        await processor.CompleteAsync();
        if (result != (expected, usage, error) || chunks.ToString() != expected ||
            !commands.SequenceEqual(expected.StartsWith("<|") ? [expected] : Array.Empty<string>()))
            throw new Exception($"{format}: {result}");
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
