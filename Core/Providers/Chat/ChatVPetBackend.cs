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
#if VPET_AVALONIA
        var plugins = (window as VPet_Simulator.MutiPlatform.MainWindow)?.UnifiedPlugins;
#else
        var plugins = window?.Plugins;
#endif
        return plugins?.FirstOrDefault(p => p.PluginName == "ChatVPetProcess")
            ?? throw new InvalidOperationException("当前宿主未加载 ChatVPetProcess，请先安装并启用兼容的 ChatVPet 插件。");
    }

    internal static Task CheckAsync(object plugin, CancellationToken token) =>
        RunAsync(plugin, null, "", token);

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
            await ready.WaitAsync(token).ConfigureAwait(false);
            return await Task.Run(() => Invoke(plugin, messages, receipt, token), token).ConfigureAwait(false);
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (BridgeException) { throw; }
        catch (Exception ex)
        {
            // 反射、初始化及服务端异常可能包含地址、凭据或请求文本，不向调用方传播原异常。
            var cause = ex.GetBaseException();
            throw new InvalidOperationException(cause switch
            {
                HttpRequestException { StatusCode: { } status } => $"ChatVPet 服务请求失败（HTTP {(int)status}），请在 ChatVPet 中检查配置及额度。",
                HttpRequestException => "无法连接 ChatVPet 配置的聊天服务。",
                OperationCanceledException or TimeoutException => "ChatVPet 请求已超时或中断。",
                _ => "ChatVPet 调用失败，请检查插件版本、存档和聊天配置。"
            });
        }
        finally { gate.Release(); }
    }

    private static (string Body, string? Expression, long Tokens) Invoke(object plugin,
        (string Role, string Content)[]? messages, string receipt, CancellationToken token)
    {
        var type = plugin.GetType();
        var ensureSave = type.GetMethod("EnsureSave", Type.EmptyTypes) ?? throw Incompatible();
        var sample = type.GetMethod("SampleState", Type.EmptyTypes) ?? throw Incompatible();
        var ask = type.GetMethod("OpenAIAsk") ?? throw Incompatible();
        if (messages != null) ensureSave.Invoke(plugin, null);
        var config = Read(plugin, "OpenAIConfig");
        if (config == null || !Uri.TryCreate(Read(config, "ApiUrl") as string, UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(Read(config, "Model") as string))
            throw new BridgeException("请先在 ChatVPet 中配置聊天 API 地址和模型并保存。");

        var process = Read(plugin, "VPetChatProcess") ?? throw Incompatible();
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
        if (userMessage.GetParameters().Length != 9 || parse.GetParameters().Length != 3) throw Incompatible();
        if (messages == null) return ("", null, 0); // 就绪检查到此为止，不发送测试消息。

        var state = sample.Invoke(plugin, null) as string ?? throw Incompatible();
        var current = userMessage.Invoke(null, [messages[^1].Content, state, "", "", "", receipt, "", Read(plugin, "CurrentLanguage"), ""])
            as string ?? throw Incompatible();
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
        if (Read(response, "Completed") is not true || Read(response, "ToolCalls") is not ICollection { Count: 0 }
            || Read(response, "Reply") is not string reply)
            throw new BridgeException("ChatVPet 未返回完整的纯文本对白。");
        object?[] args = [reply, false, null];
        if (parse.Invoke(null, args) is not true || args[2] is not object header
            || Read(header, "Body") is not string body || string.IsNullOrWhiteSpace(body))
            throw new BridgeException("ChatVPet 回复不符合对话协议，请检查插件中的聊天模型与提示词设置。");
        return (body, Read(header, "Expression") as string, Read(response, "Tokens") is long tokens ? tokens : 0);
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
