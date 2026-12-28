using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using LinePutScript;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VPet.Plugin.ChatVPet;
using VPet_Simulator.Core;
using VPet_Simulator.Windows.Interface;
using VPetLLM.Core.Abstractions.Base;
using VPetLLM.Core.Data.Database;
using VPetLLM.Core.Data.Managers;
using VPetLLM.Core.Providers.Chat;
using VPetLLM.Core.Routing;
using VPetLLM.Core.Services;
using VPetLLM.UI.Controls;
using VPetLLM.Utils.Common;
using Setting = VPetLLM.Setting;

// Load the actual WPF plugin without running its UI, file migration or save lifecycle.
// Both providers use this process's loopback listener and a new temporary SQLite file.
public class Host : DispatchProxy
{
    internal readonly List<MainPlugin> Plugins = [];
    internal ISetting? Settings;
    private readonly Line line = new();
    private readonly GameCore core = new() { Save = new GameSave("测试桌宠") { HostName = "测试主人" } };
    private readonly Main pet = (Main)RuntimeHelpers.GetUninitializedObject(typeof(Main));
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
    {
        "get_Plugins" => Plugins, "get_Core" => core, "get_Main" => pet, "get_Set" => Settings,
        "get_Item" => line, "get_GameSavesData" => null, "get_Language" => "zh-Hans", "get_EnableFunction" => true,
        _ => throw new NotSupportedException(method?.Name)
    };
}

internal static class Program
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static void Check(bool pass, string what)
    {
        if (!pass) throw new InvalidOperationException(what);
        Console.WriteLine("OK  " + what);
    }

    private static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    private static void Set<T>(T instance, string field, object value)
        => typeof(T).GetField(field, Private)!.SetValue(instance, value);

    private static RoutedChatCore Route(Setting settings, IMainWindow window, ChatHistoryDatabase db)
    {
        var route = Blank<RoutedChatCore>();
        var history = Blank<HistoryManager>();
        Set(history, "_historyLock", new object());
        Set(history, "_settings", settings);
        Set(history, "_database", db);
        Set(history, "_providerName", "OpenAI");
        history.ReplaceHistory(db.GetHistory("OpenAI"));
        Set<ChatCoreBase>(route, "<Settings>k__BackingField", settings);
        Set<ChatCoreBase>(route, "<MainWindow>k__BackingField", window);
        Set<ChatCoreBase>(route, "<HistoryManager>k__BackingField", history);
        Set<ChatCoreBase>(route, "<SystemMessageProvider>k__BackingField", new SystemMessageProvider(settings, null!, null!));
        Set(route, "_workers", new ConditionalWeakTable<Setting.ChannelNodeBase, ChatCoreBase>());
        Set(route, "_workerLock", new object());
        return route;
    }

    [STAThread]
    private static void Main()
    {
        var dir = Directory.CreateTempSubdirectory("vpet-chatvpet-");
        try { CheckEditors(); Run(dir.FullName).GetAwaiter().GetResult(); }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); dir.Delete(true); }
    }

    private static void CheckEditors()
    {
        var settings = Blank<Setting>();
        settings.ChatVPetNodes = [];
        var cv = new Setting.ChatVPetNodeSetting { Priority = 12 };
        settings.AddChannel(cv);
        var view = new ChannelManagerView();
        view.Attach(settings, () => null, () => { });
        typeof(ChannelManagerView).GetMethod("OpenEditor", Private)!.Invoke(view, [cv, null]);
        Check(new[] { "Ed_KeyRow", "Ed_UrlRow", "Ed_ModelRow", "Ed_ProxyRow", "Ed_CapabilitySection", "Ed_GenerationSection" }
            .All(name => view.FindName(name) is System.Windows.FrameworkElement { Visibility: System.Windows.Visibility.Collapsed }) &&
            typeof(ChannelManagerView).GetMethod("CollectForm", Private)!.Invoke(view, [true]) == null, "WPF channel editor hides provider credentials and validates");
        var quick = new QuickChannelPanel();
        Set(quick, "_settings", settings);
        quick.Reload();
        Check(!quick.NeedsApply && quick.BuildDraft() is Setting.ChatVPetNodeSetting { Priority: 12 }, "simple settings preserve ChatVPet");
    }

    private static async Task Run(string dir)
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        probe.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add(url);
        listener.Start();
        var window = DispatchProxy.Create<IMainWindow, Host>();
        var host = (Host)window;
        host.Settings = DispatchProxy.Create<ISetting, Host>();
        var plugin = new CVPPlugin(window, dir);
        var game = typeof(CVPPlugin).GetField("gameHost", Private)!;
        game.SetValue(plugin, Activator.CreateInstance(game.FieldType, window, plugin.VPetChatProcess, "test"));
        var settings = Blank<Setting>();
        settings.KeepContext = settings.EnableFallback = true;
        settings.LLMRequestTimeoutSeconds = 5;
        settings.Emphasis = "ordinary-format-only";
        settings.PromptLanguage = "zh";
        settings.OverflowMode = Setting.ContextOverflowMode.Overflow;
        settings.OpenAI = new();
        settings.ChatVPetNodes = [];
        var normal = new Setting.OpenAINodeSetting { Url = url + "normal/v1", Model = "ordinary", Priority = 20 };
        var cv = (Setting.ChatVPetNodeSetting)Setting.CreateChannel(Setting.ChannelKind.ChatVPet);
        cv.Priority = 10;
        settings.AddChannel(normal);
        settings.AddChannel(cv);
        Check(ChannelRouter.Plan(settings, "Chat").SequenceEqual([normal]), "ordinary requests never fail over to plugin account");
        Check(ChannelRouter.Plan(settings, "Compression").SequenceEqual([normal]) && ChannelRouter.Plan(settings, "Chat", true).Count == 0, "no background or vision routing");
        var clone = Setting.CloneChannel(cv);
        Check(clone.Kind == cv.Kind && Setting.GetNodePurposes(clone).SequenceEqual(["Chat"]) && !JsonConvert.SerializeObject(clone).Contains("ApiKey"), "channel roundtrip without credentials");
        using var db = new ChatHistoryDatabase(Path.Combine(dir, "chat.db"));
        var route = Route(settings, window, db);
        List<string> outputs = [], errors = [], chunks = [];
        void Connect() { route.SetResponseHandler(outputs.Add); route.SetErrorHandler(errors.Add); route.SetStreamingChunkHandler(chunks.Add); }
        Connect();
        Check(!(await route.TestChannelAsync(cv)).Success, "missing plugin");
        host.Plugins.Add(plugin);
        Check(!(await route.TestChannelAsync(cv)).Success, "missing plugin config");
        plugin.OpenAIConfig = new OpenAIChatConfig { ApiUrl = url + "plugin/v1", Model = "chatvpet", ApiKey = "local-test", UseChatVPetPrompt = true };
        plugin.ConfigureModels();
        Check((await route.TestChannelAsync(cv)).Success && plugin.TotalTokensUsage == 0, "ready check without billing");

        var timeout = TimeSpan.FromSeconds(8);
        async Task<JArray> Send(string prompt, string reply, bool viaPlugin, string finish = "stop", int status = 200, bool cancel = false)
        {
            InterruptManager.BeginSession();
            var pending = Task.Run(() => route.Chat(prompt));
            var next = listener.GetContextAsync();
            if (await Task.WhenAny(next, pending).WaitAsync(timeout) == pending)
                throw new Exception("No request: " + string.Join(" / ", errors));
            var ctx = await next;
            using var reader = new StreamReader(ctx.Request.InputStream);
            var request = JObject.Parse(await reader.ReadToEndAsync());
            Check(ctx.Request.Url!.AbsolutePath == (viaPlugin ? "/plugin" : "/normal") + "/v1/chat/completions" &&
                (string?)request["model"] == (viaPlugin ? "chatvpet" : "ordinary") && request["tools"] == null &&
                (!viaPlugin || ctx.Request.Headers["Authorization"] == "Bearer local-test"), "endpoint, model and plugin authorization");
            if (cancel) { InterruptManager.Interrupt(); await pending.WaitAsync(timeout); }
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json";
            ctx.Response.Close(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new {
                choices = new[] { new { finish_reason = finish, message = new { content = reply } } },
                usage = new { total_tokens = 13, prompt_tokens = 10 }, error = status == 200 ? null : "private-error"
            })), false);
            await pending.WaitAsync(timeout);
            return (JArray)request["messages"]!;
        }

        const string first = "<|say_begin|> \"早啊\", gentle <|say_end|><|move_begin|>hidden<|move_end|><|talk_begin|>\"你好\"<|talk_end|>";
        await Send("第一轮", first, false);
        Check(!route.LastCallFailed && outputs.Count == 1, "ordinary channel turn");
        cv.Priority = 30;
        Check(ChannelRouter.Plan(settings, "Chat").SequenceEqual([cv]), "no retry to another account");
        settings.Emphasis = "updated-format-only";
        var wire = await Send("第二轮", "[delegate][expression:cheerful]\r\n你好，主人！", true);
        Check(wire.Count == 4 && (string?)wire[0]!["content"] == plugin.VPetChatProcess.SystemDescription &&
              (string?)wire[1]!["content"] == "第一轮" && (string?)wire[2]!["content"] == "[expression:gentle]\n早啊\n你好" &&
              ((string)wire[3]!["content"]!).EndsWith("\n第二轮") && !wire.ToString().Contains("format-only"), "only dialogue and native state go to ChatVPet");
        Check(plugin.TotalTokensUsage == 13 && plugin.ChatTokens == 13 && cv.Stats.TotalTokens == 13 && cv.Stats.RequestCount == 1, "plugin usage recorded once");
        const string expected = "<|say_begin|> \"你好，主人！\", cheerful <|say_end|>";
        Check(outputs.Last() == expected && chunks.Count == 0 && route.GetChatHistory()[1].Content == first, "canonical callback and original history unchanged");
        route = Route(settings, window, db);
        Connect();
        cv.Enabled = false;
        var back = await Send("第三轮", first, false);
        Check(!back.ToString().Contains("[expression:") && !back.ToString().Contains("[delegate]") &&
              back.Any(m => (string?)m["content"] == expected) && plugin.TotalTokensUsage == 13, "SQLite reload then switch back without ChatVPet headers");
        cv.Enabled = true;
        foreach (var bad in new[] { ("[expression:fake] abc", "stop", 200), ("[expression:sad]", "stop", 200),
            ("[expression:angry] truncated", "length", 200), ("private-error", "stop", 402) })
        {
            int prior = errors.Count;
            await Send("bad", bad.Item1, true, bad.Item2, bad.Item3);
            Check(route.LastCallFailed && errors.Count == prior + 1 && !errors.Last().Contains("private-error") && outputs.Count == 3 && db.GetHistory("OpenAI").Count == 6, "failure without output, fallback or history");
        }
        settings.KeepContext = false;
        var single = await Send("fresh", "[expression:sad] hi\" <|say_end|><|move_begin|>5<|move_end|>", true);
        Check(single.Count == 2 && CommandFormatParser.Parse(outputs.Last()).Single().CommandType == "say" && db.GetHistory("OpenAI").Count == 6, "context disabled and nested commands inert");
        settings.KeepContext = true;
        await Send("interrupt", "[expression:gentle] late", true, cancel: true);
        InterruptManager.BeginSession();
        Check((await route.TestChannelAsync(cv)).Success && outputs.Count == 4 && db.GetHistory("OpenAI").Count == 6 && plugin.TotalTokensUsage == 78, "cancel discards late response, plugin counts actual requests");
        const string merged = "刚刚买了什么？\n[System.BuyFeedback: \"毒马铃薯，健康 -5\"][Plugin Result: 店铺] 已购买";
        var mixed = await Send(merged, "[expression:sad] 毒马铃薯。", true);
        var current = (string)mixed.Last!["content"]!;
        Check(current.Contains("[回执:") && current.Contains("毒马铃薯") && current.EndsWith("\n刚刚买了什么？") &&
            !current.Contains("System.BuyFeedback") && !current.Contains("Plugin Result") && db.GetHistory("OpenAI")[6].Content!.StartsWith(merged), "merged input uses a native receipt without rewriting SQLite");
        var followup = await Send("[Tool.Weather: \"晴天\"]", "[expression:gentle] 天气不错。", true);
        Check(followup.Any(m => (string?)m["content"] == "刚刚买了什么？") && !followup.ToString().Contains("已购买") &&
            ((string)followup.Last!["content"]!).Contains("[回执:") && plugin.TotalTokensUsage == 104, "feedback-only turn and subsequent history isolation");
        plugin.VPetChatProcess.MaxHistoryBeforeCompress = 0;
        plugin.VPetChatProcess.MaxHistoryCount = 0;
        var repeated = await Send("duplicate", "[expression:gentle]\n第一句\n[expression:sad] 第二句", true);
        Check(repeated.Count == 2 && route.LastCallFailed && outputs.Count == 6 && db.GetHistory("OpenAI").Count == 10 &&
            plugin.TotalTokensUsage == 117, "plugin zero-history preference and repeated header rejected without retry");
        plugin.VPetChatProcess.RequestCharacterLimit = 1;
        await route.Chat("too long").WaitAsync(timeout);
        Check(route.LastCallFailed && plugin.TotalTokensUsage == 117 && db.GetHistory("OpenAI").Count == 10, "over-budget prompt fails before billing");
        plugin.EndGame();
    }
}
