using System.Collections;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using VPet_Simulator.Windows.Interface;

namespace VPetLLM.Core.Providers.Chat;

/// <summary>仅借用宿主已加载的 ChatVPetProcess 做一次对白推理，由它选择服务、鉴权并记录用量。</summary>
internal static class ChatVPetBackend
{
    private static readonly ConditionalWeakTable<object, SemaphoreSlim> Gates = new();

    internal static object Resolve(IMainWindow? window)
    {
        if (window == null) throw new BridgeException("桌宠主窗口尚未就绪，请在游戏加载完成后重试。");
        try
        {
#if VPET_AVALONIA
            var plugins = (window as VPet_Simulator.MutiPlatform.MainWindow)?.UnifiedPlugins;
#else
            var plugins = window.Plugins;
#endif
            if (plugins?.FirstOrDefault(p => p?.PluginName == "ChatVPetProcess") is { } plugin) return plugin;
        }
        catch (Exception)
        {
            throw new BridgeException("无法读取桌宠的插件列表，请检查插件是否加载成功。");
        }
        throw new BridgeException("此旧节点需要 WPF 宿主加载 ChatVPetProcess。请启用插件并重启桌宠，或在渠道中填写直连地址和模型。");
    }

    internal static Task CheckAsync(object plugin, CancellationToken token) =>
        RunAsync(plugin, null, "", token);

    // 与 ChatVPetProcess 自己的设置页读取同一累计量。查看时无需初始化模型或加载存档。
    internal static object? FindForQuota(IMainWindow? window)
    {
        try { return Resolve(window); }
        catch (BridgeException) { return null; }
    }

    internal static long? TotalUsage(object plugin) => Read(plugin, "TotalTokensUsage") switch
    {
        int n when n >= 0 => n,
        long n when n >= 0 => n,
        _ => null
    };

    internal static string? QuotaEndpoint(object plugin) => Read(plugin, "OpenAIConfig") is { } config
        ? Read(config, "ApiUrl") as string : null;

    internal static Task<ChannelBalance?> QueryQuotaAsync(object plugin, Uri endpoint, string path, CancellationToken token)
    {
        var config = Read(plugin, "OpenAIConfig") ?? throw Incompatible();
        // 查询期间配置可能被替换。只把当前密钥交给该配置自身的模型服务。
        if (ChannelQuota.Endpoint(Read(config, "ApiUrl") as string) != endpoint) throw Incompatible();
        var proxy = Read(config, "WebProxy") as string;
        return ChannelQuota.FetchAsync(endpoint, path, Read(config, "ApiKey") as string, false,
            string.IsNullOrWhiteSpace(proxy) ? null : new System.Net.WebProxy(proxy), token);
    }

    // 设置页只读取当前状态，不等待插件、切换存档或发起推理。
    internal static string? ActivationError(IMainWindow? window)
    {
        try
        {
            var plugin = Resolve(window);
            if (Read(plugin, "Ready") is not Task ready) throw Incompatible();
            if (!ready.IsCompletedSuccessfully)
                return "ChatVPetProcess 尚未就绪，请检查插件设置，或填写直连地址和模型。";
            ValidateConfig(plugin);
            if (Read(plugin, "VPetChatProcess") is not { } process || Read(process, "AIAPIAskFunction") is not Delegate)
                return "请在 ChatVPetProcess 中保存聊天设置并初始化模型，或填写直连地址和模型。";
            return null;
        }
        catch (BridgeException ex) { return ex.Message; }
        catch (Exception ex) { return Failure(ex).Message; }
    }

    private static void ValidateConfig(object plugin)
    {
        var config = Read(plugin, "OpenAIConfig");
        if (config == null || !Uri.TryCreate(Read(config, "ApiUrl") as string, UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(Read(config, "Model") as string))
            throw new BridgeException("ChatVPetProcess 缺少聊天 API 地址或模型名。请在插件中配置并保存，或在此渠道填写地址和模型改用直连。");
    }

    internal static async Task<(string Body, string? Expression, long Tokens)> AskAsync(object plugin,
        IReadOnlyList<(string Role, string Content)> messages, string receipt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (messages.Count == 0 || messages[^1].Role != "user" || (string.IsNullOrWhiteSpace(messages[^1].Content) && receipt.Length == 0)
            || messages.Any(m => m.Role is not ("user" or "assistant")))
            throw new InvalidOperationException("ChatVPet 需要以当前用户消息结尾的对话。");

        // OpenAIAsk 是不可取消的同步调用。调用方可立即停止等待，后台仍持锁到实际请求结束。
        var result = await RunAsync(plugin, messages.ToArray(), receipt, token).WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return result;
    }

    private static async Task<(string Body, string? Expression, long Tokens)> RunAsync(object plugin,
        (string Role, string Content)[]? messages, string receipt, CancellationToken token)
    {
        var gate = Gates.GetValue(plugin, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Read(plugin, "Ready") is not Task ready) throw Incompatible();
            try { await ready.WaitAsync(token).ConfigureAwait(false); }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                throw new BridgeException("ChatVPetProcess 初始化失败，请检查插件的配置文件和当前存档，修复后重启桌宠。");
            }
            return await Task.Run(() => Invoke(plugin, messages, receipt, token), token).ConfigureAwait(false);
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (BridgeException) { throw; }
        catch (Exception ex)
        {
            // 反射、初始化及服务端异常可能包含地址、凭据或请求文本，不向调用方传播原异常。
            throw Failure(ex);
        }
        finally { gate.Release(); }
    }

    private static BridgeException Failure(Exception error)
    {
        // GetBaseException 可能直接下钻到 SocketException，丢掉 HTTP 错误和超时信息。
        for (Exception? cause = error; cause != null; cause = cause.InnerException)
        {
            switch (cause)
            {
                case HttpRequestException { StatusCode: { } status }:
                    var hint = (int)status switch
                    {
                        401 or 403 => "请在插件中检查 API Key 和模型访问权限。",
                        402 => "请检查插件所用账户的余额。",
                        404 => "请检查插件中的 API 基础地址和模型名，插件会自动追加 /chat/completions。",
                        429 => "请检查插件所用账户的速率限制及额度。",
                        _ => "请检查插件中的聊天 API 地址、模型和服务状态。"
                    };
                    return new($"ChatVPet 服务请求失败（HTTP {(int)status}），{hint}");
                case HttpRequestException:
                    return new("无法连接 ChatVPet 的聊天服务，请检查插件中的 API 地址、代理和网络。");
                case OperationCanceledException or TimeoutException:
                    return new("ChatVPet 请求已超时或中断。");
                case InvalidDataException or JsonException or ArgumentOutOfRangeException:
                    return new("ChatVPet 无法解析服务响应，请检查插件中的聊天地址和模型是否支持 OpenAI Chat Completions。");
                case MissingMemberException or TypeLoadException or FileNotFoundException or FileLoadException or AmbiguousMatchException:
                    return Incompatible();
            }
        }
        return new("ChatVPetProcess 调用失败，请在插件内测试当前聊天模型并检查插件配置。");
    }

    private static (string Body, string? Expression, long Tokens) Invoke(object plugin,
        (string Role, string Content)[]? messages, string receipt, CancellationToken token)
    {
        var type = plugin.GetType();
        var ensureSave = type.GetMethod("EnsureSave", Type.EmptyTypes) ?? throw Incompatible();
        var sample = type.GetMethod("SampleState", Type.EmptyTypes) ?? throw Incompatible();
        var ask = type.GetMethod("OpenAIAsk") ?? throw Incompatible();
        ValidateConfig(plugin);

        // 与插件自身一致，存档加载在工作线程执行。切换存档后 EnsureSave 会替换整个 process。
        token.ThrowIfCancellationRequested();
        try { ensureSave.Invoke(plugin, null); }
        catch (TargetInvocationException)
        {
            throw new BridgeException("ChatVPetProcess 加载当前存档失败，请在插件中检查该存档的聊天数据及设置。");
        }
        var process = Read(plugin, "VPetChatProcess") ?? throw Incompatible();
        if (Read(process, "AIAPIAskFunction") is not Delegate)
            throw new BridgeException("ChatVPet 聊天模型尚未初始化，请在插件中保存聊天设置后重试。");
        if (Read(process, "SystemDescription") is not string system || string.IsNullOrWhiteSpace(system))
            throw new BridgeException("ChatVPet 的系统提示词尚未就绪。");

        // 从实际签名获取类型，确保列表、消息及协议解析器都来自该插件的加载上下文。
        var parameters = ask.GetParameters();
        if (parameters.Length != 3 || parameters[0].ParameterType != typeof(string)
            || !parameters[1].ParameterType.IsGenericType || parameters[1].ParameterType.GetGenericTypeDefinition() != typeof(IReadOnlyList<>)
            || !parameters[2].ParameterType.IsGenericType || parameters[2].ParameterType.GetGenericTypeDefinition() != typeof(List<>))
            throw Incompatible();
        var messageType = parameters[1].ParameterType.GetGenericArguments()[0];
        var create = messageType.GetConstructor([typeof(string), typeof(string), typeof(bool)]) ?? throw Incompatible();
        var protocol = messageType.Assembly.GetType("ChatVPet.ChatProcess.ChatProtocol") ?? throw Incompatible();
        var userMessage = protocol.GetMethod("UserMessage", BindingFlags.Public | BindingFlags.Static) ?? throw Incompatible();
        var parse = protocol.GetMethod("TryParse", BindingFlags.Public | BindingFlags.Static) ?? throw Incompatible();
        // 旧版 1.3.0 的 UserMessage 先后追加了 language 和 events，前七个字符串参数一致。
        var fields = userMessage.GetParameters();
        var parseFields = parse.GetParameters();
        if (fields.Length is < 7 or > 9 || fields.Any(p => p.ParameterType != typeof(string)) || userMessage.ReturnType != typeof(string)
            || parseFields.Length != 3 || parseFields[0].ParameterType != typeof(string) || parseFields[1].ParameterType != typeof(bool)
            || !parseFields[2].IsOut || parse.ReturnType != typeof(bool)) throw Incompatible();
        var (state, language) = Sample(plugin, sample, token);
        if (messages == null) return ("", null, 0); // 就绪检查到此为止，不发送测试消息。

        object?[] input = [messages[^1].Content, state, "", "", "", receipt, "", language, ""];
        var current = userMessage.Invoke(null, input[..fields.Length]) as string ?? throw Incompatible();
        messages[^1] = ("user", current);
        int start = FitHistory(process, messages, system.Length);
        var wire = Array.CreateInstance(messageType, messages.Length - start);
        for (int i = start; i < messages.Length; i++)
            wire.SetValue(create.Invoke([messages[i].Role, messages[i].Content, false]), i - start);
        var tools = Activator.CreateInstance(parameters[2].ParameterType) ?? throw Incompatible();
        token.ThrowIfCancellationRequested();
        var response = ask.Invoke(plugin, [system, wire, tools]) ?? throw Incompatible();
        token.ThrowIfCancellationRequested();

        // GenerateReply 会在格式错误时再次请求。这里只解析一次，不回放工具、气泡或存档历史。
        if (Read(response, "Completed") is not true)
            throw new BridgeException("ChatVPet 回复未正常结束，请检查插件中的输出长度上限和服务返回的 finish_reason。");
        if (Read(response, "ToolCalls") is not ICollection { Count: 0 })
            throw new BridgeException("ChatVPet 返回了工具调用，此节点仅支持文字对白。");
        if (Read(response, "Reply") is not string reply || string.IsNullOrWhiteSpace(reply))
            throw new BridgeException("ChatVPet 返回了空对白，请检查插件中的聊天模型。");
        object?[] args = [reply, false, null];
        if (parse.Invoke(null, args) is not true || args[2] is not object header
            || Read(header, "Body") is not string body || string.IsNullOrWhiteSpace(body))
            throw new BridgeException("ChatVPet 回复不符合对话协议，请检查插件中的聊天模型与提示词设置。");
        return (body, Read(header, "Expression") as string, Read(response, "Tokens") is long tokens ? tokens : 0);
    }

    private static (string State, string? Language) Sample(object plugin, MethodInfo sample, CancellationToken token)
    {
        (string, string?) Capture() => (sample.Invoke(plugin, null) as string ?? throw Incompatible(),
            Read(plugin, "CurrentLanguage") as string);
        token.ThrowIfCancellationRequested();
        try
        {
#if !VPET_AVALONIA
            // SampleState 访问 MW.Main 的当前活动。仅把状态采样交给 WPF 窗口，OpenAIAsk 仍在后台执行。
            if (plugin is MainPlugin { MW: System.Windows.Threading.DispatcherObject host } && !host.CheckAccess())
                return host.Dispatcher.Invoke(Capture, System.Windows.Threading.DispatcherPriority.Normal, token);
#endif
            return Capture();
        }
        catch (TargetInvocationException)
        {
            throw new BridgeException("ChatVPet 无法读取桌宠状态，请等待当前存档加载完毕后重试。");
        }
    }

    // 在本次请求的副本上从末尾保留完整轮次。先扣掉系统词和带状态的当前输入，不触发额外的摘要请求。
    private static int FitHistory(object process, (string Role, string Content)[] messages, int systemLength)
    {
        long remaining = Read(process, "RequestCharacterLimit") is int limit && limit > 0
            ? (long)limit - systemLength - messages[^1].Content.Length : long.MaxValue;
        if (remaining < 0)
            throw new BridgeException("当前消息和系统提示词超过 ChatVPet 请求字符上限，请缩短输入或调整 ChatVPet 设置。");
        if (Read(process, "HistoryCharacterBudget") is int budget && budget > 0)
            remaining = Math.Min(remaining, budget);

        var turns = Read(process, "MaxHistoryBeforeCompress") is int trigger && trigger <= 0 &&
            Read(process, "MaxHistoryCount") is int max ? Math.Max(0, max) : int.MaxValue;
        int start = messages.Length - 1;
        for (int i = start - 1; i > 0 && turns > 0; i--)
        {
            if (messages[i].Role != "assistant" || messages[i - 1].Role != "user") continue;
            long size = (long)messages[i - 1].Content.Length + messages[i].Content.Length;
            if (size > remaining) break;
            remaining -= size;
            turns--;
            messages[--start] = messages[i];
            messages[--start] = messages[--i];
        }
        return start;
    }

    private static object? Read(object target, string member) =>
        target.GetType().GetProperty(member)?.GetValue(target) ?? target.GetType().GetField(member)?.GetValue(target);

    private static BridgeException Incompatible() => new("ChatVPet 插件接口不兼容，请更新 ChatVPetProcess。");
    private sealed class BridgeException(string message) : InvalidOperationException(message);
}
