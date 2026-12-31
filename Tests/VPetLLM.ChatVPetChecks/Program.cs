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
        try
        {
            CheckEditors();
            CheckQuotaWindow();
            Run(dir.FullName, direct: true).GetAwaiter().GetResult();
            Run(dir.FullName, direct: false).GetAwaiter().GetResult();
        }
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
        Check(view.FindName("Ed_UrlRow") is System.Windows.FrameworkElement { Visibility: System.Windows.Visibility.Visible } &&
            new[] { "Ed_KeyRow", "Ed_ModelRow", "Ed_ProxyRow", "Ed_CapabilitySection", "Ed_GenerationSection" }
            .All(name => view.FindName(name) is System.Windows.FrameworkElement { Visibility: System.Windows.Visibility.Collapsed }) &&
            typeof(ChannelManagerView).GetMethod("CollectForm", Private)!.Invoke(view, [true]) is string, "WPF editor blocks enabling an unavailable legacy plugin");
        ((System.Windows.Controls.CheckBox)view.FindName("Ed_Enabled")).IsChecked = false;
        Check(typeof(ChannelManagerView).GetMethod("CollectForm", Private)!.Invoke(view, [true]) == null && cv.Enabled,
            "unavailable plugin can be disabled without mutating the original before save");
        var quick = new QuickChannelPanel();
        Set(quick, "_settings", settings);
        quick.Reload();
        Check(!quick.NeedsApply && quick.BuildDraft() == null && cv.Priority == 12, "simple settings reject unavailable plugin without modifying channel");
        settings.Free = new();
        var free = new Setting.FreeNodeSetting { Priority = 14, MaxTokens = 2048 };
        settings.AddChannel(free);
        quick.Reload();
        ((System.Windows.Controls.RadioButton)quick.FindName("Rb_ChatVPet")).IsChecked = true;
        Check(quick.BuildDraft() == null && ChannelRouter.Plan(settings, "Chat").Single() == free, "failed selection keeps Free active");
        ((System.Windows.Controls.TextBox)quick.FindName("Tb_ChatVPetUrl")).Text = "http://localhost:8080/v1";
        Check(quick.BuildDraft() is Setting.ChatVPetNodeSetting { UsePlugin: false, Model: "chatvpet" }, "entering an address switches legacy selection to direct mode");
        cv.Enabled = false;
        quick.Reload();
        ((System.Windows.Controls.RadioButton)quick.FindName("Rb_ChatVPet")).IsChecked = true;
        Check(quick.BuildDraft() == null && ChannelRouter.Plan(settings, "Chat").Single() == free, "example URL never enables a new connection");
        typeof(ChannelManagerView).GetMethod("OpenEditor", Private)!.Invoke(view, [null, Setting.ChannelKind.ChatVPet]);
        Check(typeof(ChannelManagerView).GetMethod("CollectForm", Private)!.Invoke(view, [true]) is string,
            "new channel requires explicit URL in full editor");
        var direct = (Setting.ChatVPetNodeSetting)QuickSetupService.BuildDraft(settings, cv.Kind, null, "http://localhost:8080/v1", "cv-only", "chatvpet");
        direct.Priority = 25;
        settings.AddChannel(direct);
        quick.Reload();
        Check(!quick.NeedsApply && quick.BuildDraft() is Setting.ChatVPetNodeSetting { UsePlugin: false, ApiKey: "cv-only", Priority: 25 }, "quick settings preserve direct credentials");
        typeof(ChannelManagerView).GetMethod("OpenEditor", Private)!.Invoke(view, [direct, null]);
        Check(new[] { "Ed_KeyRow", "Ed_UrlRow", "Ed_ModelRow", "Ed_ProxyRow", "Ed_GenerationSection" }
            .All(name => view.FindName(name) is System.Windows.FrameworkElement { Visibility: System.Windows.Visibility.Visible }) &&
            view.FindName("Ed_CapabilitySection") is System.Windows.FrameworkElement { Visibility: System.Windows.Visibility.Collapsed } &&
            typeof(ChannelManagerView).GetMethod("CollectForm", Private)!.Invoke(view, [true]) == null, "direct editor and validation");
        Check(!JsonConvert.SerializeObject(direct).Contains("cv-only") &&
            Setting.ConvertChannel(direct, Setting.ChannelKind.OpenAIChat) is Setting.OpenAINodeSetting { ApiKey: null } &&
            Setting.ConvertChannel(new Setting.OpenAINodeSetting { ApiKey = "other" }, cv.Kind) is Setting.ChatVPetNodeSetting { ApiKey: null, UsePlugin: false }, "credential protection and type conversion");
    }

    private static void CheckQuotaWindow()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        probe.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add(url);
        listener.Start();
        var settings = Blank<Setting>();
        settings.Language = "zh-hans";
        settings.Free = new();
        settings.AddChannel(new Setting.FreeNodeSetting());
        settings.ChatVPetNodes = [];
        var direct = new Setting.ChatVPetNodeSetting { ApiUrl = url + "saved/v1", ApiKey = "own-key" };
        settings.AddChannel(direct);
        var type = typeof(RoutedChatCore).Assembly.GetType("VPetLLM.UI.Windows.winChannelQuota")!;
        var dialog = (System.Windows.Window)Activator.CreateInstance(type, Private, null, [settings, null, direct], null)!;
        T Control<T>(string name) => (T)type.GetField(name, Private)!.GetValue(dialog)!;
        var channels = Control<System.Windows.Controls.ComboBox>("channels");
        var query = Control<System.Windows.Controls.Button>("query");
        var balance = Control<System.Windows.Controls.TextBlock>("balance");
        var first = listener.GetContextAsync();
        Check(!first.IsCompleted && balance.Text == "未知" && query.IsEnabled, "opening quota window only reads local data");
        var task = (Task)type.GetMethod("QueryAsync", Private)!.Invoke(dialog, null)!;
        var request = first.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        Check(!query.IsEnabled && request.Request.RawUrl == "/saved/v1/quota", "one request pending on selected channel");
        channels.SelectedIndex = 0;
        try { request.Response.Close("""{"remaining":900}"""u8.ToArray(), false); } catch (HttpListenerException) { }
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timeout = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        timeout.Tick += (_, _) => frame.Continue = false;
        timeout.Start();
        _ = task.ContinueWith(_ => dialog.Dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        timeout.Stop();
        Check(task.IsCompletedSuccessfully && !query.IsEnabled && balance.Text == "未知" &&
            Control<System.Windows.Controls.TextBlock>("status").Text.Contains("Free"), "switch to Free cancels pending quota and discards stale balance");
        dialog.Close();
    }

    private static async Task Run(string dir, bool direct)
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
        var plugin = direct ? null : new CVPPlugin(window, dir);
        var settings = Blank<Setting>();
        settings.KeepContext = settings.EnableFallback = true;
        settings.LLMRequestTimeoutSeconds = 5;
        settings.Emphasis = "ordinary-format-only";
        settings.PromptLanguage = "zh";
        settings.FollowVPetName = true;
        settings.OverflowMode = Setting.ContextOverflowMode.Overflow;
        settings.OpenAI = new();
        settings.ChatVPetNodes = [];
        var normal = new Setting.OpenAINodeSetting { Url = url + "normal/v1", Model = "ordinary", Priority = 20 };
        var cv = direct ? (Setting.ChatVPetNodeSetting)QuickSetupService.BuildDraft(settings, Setting.ChannelKind.ChatVPet,
            null, url + "model/v1/chat/completions", "direct-key", "chatvpet") : new Setting.ChatVPetNodeSetting();
        cv.Priority = 10;
        settings.AddChannel(normal);
        settings.AddChannel(cv);
        Check(ChannelRouter.Plan(settings, "Chat").SequenceEqual([normal]), "ordinary requests never fail over to plugin account");
        Check(ChannelRouter.Plan(settings, "Compression").SequenceEqual([normal]) && ChannelRouter.Plan(settings, "Chat", true).Count == 0, "no background or vision routing");
        var clone = (Setting.ChatVPetNodeSetting)Setting.CloneChannel(cv);
        Check(clone.Kind == cv.Kind && Setting.GetNodePurposes(clone).SequenceEqual(["Chat"]) && clone.ApiKey == cv.ApiKey && clone.ApiUrl == cv.ApiUrl, "channel roundtrip");
        using var db = new ChatHistoryDatabase(Path.Combine(dir, direct ? "direct.db" : "chat.db"));
        var route = Route(settings, window, db);
        List<string> outputs = [], errors = [], chunks = [];
        void Connect() { route.SetResponseHandler(outputs.Add); route.SetErrorHandler(errors.Add); route.SetStreamingChunkHandler(chunks.Add); }
        Connect();
        var timeout = TimeSpan.FromSeconds(8);
        if (plugin != null)
        {
            string? ActivationError() => (string?)typeof(RoutedChatCore).GetMethod("LegacyChatVPetError",
                BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [route]);
            var game = typeof(CVPPlugin).GetField("gameHost", Private)!;
            game.SetValue(plugin, Activator.CreateInstance(game.FieldType, window, plugin.VPetChatProcess, "test"));
            Check(!(await route.TestChannelAsync(cv)).Success, "missing plugin");
            host.Plugins.Add(plugin);
            Check(!(await route.TestChannelAsync(cv)).Success && ActivationError() != null, "missing plugin config");
            plugin.OpenAIConfig = new OpenAIChatConfig { ApiUrl = url + "plugin/v1", Model = "chatvpet", ApiKey = "local-test", UseChatVPetPrompt = true };
            var backend = typeof(RoutedChatCore).Assembly.GetType("VPetLLM.Core.Providers.Chat.ChatVPetBackend")!;
            var source = typeof(RoutedChatCore).GetMethod("ChatVPetForQuota", Private)!.Invoke(route, null);
            Check(ReferenceEquals(source, plugin), "discover real ChatVPetProcess for quota before model configuration");
            object? Read(string method, params object?[] args) => backend.GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, args);
            plugin.TotalTokensUsage = 519;
            Check(Read("TotalUsage", source) is 519L, "read cumulative plugin usage independently of channel stats");
            var service = new Uri((string)Read("QuotaEndpoint", source)!);
            var quota = (Task)Read("QueryQuotaAsync", source, service, "/plugin/v1/quota", CancellationToken.None)!;
            var get = await listener.GetContextAsync().WaitAsync(timeout);
            Check(get.Request.HttpMethod == "GET" && get.Request.RawUrl == "/plugin/v1/quota" &&
                get.Request.Headers["Authorization"] == "Bearer local-test" && !get.Request.HasEntityBody, "plugin quota uses only its own endpoint and credentials");
            get.Response.Close("""{"remaining_tokens":4.5}"""u8.ToArray(), false);
            await quota;
            var result = quota.GetType().GetProperty("Result")!.GetValue(quota)!;
            Check(result.GetType().GetProperty("Remaining")!.GetValue(result) is 4.5m && plugin.TotalTokensUsage == 519 && cv.Stats.RequestCount == 0,
                "provider balance does not change plugin usage or VPetLLM accounting");
            plugin.TotalTokensUsage = 0;
            Check(!(await route.TestChannelAsync(cv)).Success, "configuration alone does not initialize the plugin");
            plugin.ConfigureModels();
            Check((await route.TestChannelAsync(cv)).Success && ActivationError() == null && plugin.TotalTokensUsage == 0, "ready check without billing");
        }
        else
        {
            foreach (var found in new[] { false, true })
            {
                var check = route.TestChannelAsync(cv);
                var context = await listener.GetContextAsync().WaitAsync(timeout);
                Check(context.Request.HttpMethod == "GET" && context.Request.Url!.AbsolutePath == "/model/v1/models" &&
                    context.Request.Headers["Authorization"] == "Bearer direct-key", "GET models without inference");
                context.Response.Close(Encoding.UTF8.GetBytes(found ? "{\"data\":[{\"id\":\"chatvpet\"}]}" : "{\"data\":[]}"), false);
                Check((await check).Success == found && cv.Stats.RequestCount == 0, "check configured model without usage");
            }
        }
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
            Check(ctx.Request.Url!.AbsolutePath == (viaPlugin ? direct ? "/model" : "/plugin" : "/normal") + "/v1/chat/completions" &&
                (string?)request["model"] == (viaPlugin ? "chatvpet" : "ordinary") && request["tools"] == null &&
                ctx.Request.Headers["Authorization"] == (viaPlugin ? direct ? "Bearer direct-key" : "Bearer local-test" : null), "endpoint, model and authorization");
            if (viaPlugin && direct) Check((double?)request["temperature"] == 0.7 && (double?)request["top_p"] == 0.9 &&
                (double?)request["repetition_penalty"] == 1.08 && (double?)request["frequency_penalty"] == 0.2 &&
                (int?)request["max_tokens"] == 512, "model sampling defaults");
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
        // 直连跟随上游源码模板，旧插件的内置模板可能来自另一个版本。
        var system = plugin?.VPetChatProcess.SystemDescription ?? File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "system-chatvpet-template.txt")).Replace("{name}", "测试桌宠").Replace("{hostname}", "测试主人");
        Check(wire.Count == 4 && (string?)wire[0]!["content"] == system &&
              (string?)wire[1]!["content"] == "第一轮" && (string?)wire[2]!["content"] == "[expression:gentle]\n早啊\n你好" &&
              ((string)wire[3]!["content"]!).EndsWith("\n第二轮") && !wire.ToString().Contains("format-only"), "only dialogue and native state go to ChatVPet");
        Check((plugin == null || (plugin.TotalTokensUsage == 13 && plugin.ChatTokens == 13)) && cv.Stats.TotalTokens == 13 && cv.Stats.RequestCount == 1, "usage recorded once");
        const string expected = "<|say_begin|> \"你好，主人！\", cheerful <|say_end|>";
        Check(outputs.Last() == expected && chunks.Count == 0 && route.GetChatHistory()[1].Content == first, "canonical callback and original history unchanged");
        route = Route(settings, window, db);
        Connect();
        cv.Enabled = false;
        var back = await Send("第三轮", first, false);
        Check(!back.ToString().Contains("[expression:") && !back.ToString().Contains("[delegate]") &&
              back.Any(m => (string?)m["content"] == expected) && cv.Stats.TotalTokens == 13, "SQLite reload then switch back without ChatVPet headers");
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
        Check((direct || (await route.TestChannelAsync(cv)).Success) && outputs.Count == 4 && db.GetHistory("OpenAI").Count == 6 &&
            (direct ? cv.Stats.TotalTokens == 65 : plugin!.TotalTokensUsage == 78), "cancel discards late response, count reported usage");
        const string merged = "刚刚买了什么？\n[System.BuyFeedback: \"毒马铃薯，健康 -5\"][Plugin Result: 店铺] 已购买";
        var mixed = await Send(merged, "[expression:sad] 毒马铃薯。", true);
        var current = (string)mixed.Last!["content"]!;
        Check(current.Contains("[回执:") && current.Contains("毒马铃薯") && current.EndsWith("\n刚刚买了什么？") &&
            !current.Contains("System.BuyFeedback") && !current.Contains("Plugin Result") && db.GetHistory("OpenAI")[6].Content!.StartsWith(merged), "merged input uses a native receipt without rewriting SQLite");
        var followup = await Send("[Tool.Weather: \"晴天\"]", "[expression:gentle] 天气不错。", true);
        Check(followup.Any(m => (string?)m["content"] == "刚刚买了什么？") && !followup.ToString().Contains("已购买") &&
            ((string)followup.Last!["content"]!).Contains("[回执:") && (direct ? cv.Stats.TotalTokens == 91 : plugin!.TotalTokensUsage == 104), "feedback-only turn and subsequent history isolation");
        if (plugin == null) return;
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
