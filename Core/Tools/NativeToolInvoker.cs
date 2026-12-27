using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VPetLLM.Core.Abstractions.Interfaces.Plugin;
using VPetLLM.Core.Abstractions.Models;
using VPetLLM.Utils.System;
using HostPlugin = VPetLLM.Core.Abstractions.Interfaces.Plugin.IVPetLLMPlugin;
using HostActionPlugin = VPetLLM.Core.Abstractions.Interfaces.Plugin.IActionPlugin;

namespace VPetLLM.Core.Tools
{
    /// <summary>
    /// 执行模型发起的原生工具调用。
    ///
    /// 旧版插件的入口是 <c>Function(string arguments)</c>，吃的是标记协议里那套
    /// <c>name(value), other(value)</c> 文本；而 function calling 给的是 JSON。
    /// 所以这里要做一次回译。<see cref="NativeToolDefinition.ArgumentStyle"/> 决定怎么译
    /// —— 这正是之前给插件加结构化 schema 时顺带拿到的信息。
    /// </summary>
    public static class NativeToolInvoker
    {
        /// <summary>单次工具调用的兜底超时，防止某个插件把整轮对话挂死。</summary>
        public static TimeSpan CallTimeout { get; set; } = TimeSpan.FromMinutes(2);

        private static readonly JsonSerializerOptions ReceiptJson = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
        };

        public static Task<NativeToolResult> InvokeAsync(
            NativeToolCall call,
            IReadOnlyList<NativeToolDefinition> definitions,
            IEnumerable<HostPlugin> plugins) => InvokeAsync(call, definitions, plugins, CancellationToken.None);

        public static async Task<NativeToolResult> InvokeAsync(
            NativeToolCall call,
            IReadOnlyList<NativeToolDefinition> definitions,
            IEnumerable<HostPlugin> plugins,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var definition = definitions.FirstOrDefault(d =>
                string.Equals(d.Name, call.Name, StringComparison.OrdinalIgnoreCase));

            if (definition is null)
            {
                // 模型经常把**标记指令**当成工具来调（实测 see_screen_begin）。
                // 回一句泛泛的 "Unknown tool" 它只会放弃 —— 日志里那次就是直接
                // 不看屏幕了，用户的请求静默落空。既然我们知道它想要什么，就直说怎么调。
                var marker = MatchMarkerCommand(call.Name);
                if (marker is not null)
                {
                    return Fail(call,
                        $"'{call.Name}' is not a callable tool. '{marker}' is a marker command, not a function: " +
                        $"write <|{marker}_begin|> your arguments <|{marker}_end|> directly in your reply text. " +
                        $"Do not call it through the tool interface.");
                }

                var available = string.Join(", ", definitions.Select(d => d.Name));
                return Fail(call, $"Unknown tool '{call.Name}'. Available tools: {available}");
            }

            var plugin = plugins.FirstOrDefault(p =>
                string.Equals(p.Name, definition.PluginName, StringComparison.OrdinalIgnoreCase));

            if (plugin is null)
            {
                return Fail(call, $"Plugin '{definition.PluginName}' is not loaded.");
            }
            if (!plugin.Enabled)
            {
                return Fail(call, $"Plugin '{definition.PluginName}' is disabled.");
            }
            if (plugin is not HostActionPlugin actionPlugin)
            {
                return Fail(call, $"Plugin '{definition.PluginName}' cannot be invoked.");
            }

            if (plugin is IStructuredToolPlugin structured &&
                definition.ArgumentStyle == NativeToolArgumentStyle.NamedArguments)
            {
                return await InvokeStructuredAsync(call, definition, structured, cancellationToken);
            }

            var arguments = BuildPluginArguments(definition, call.Arguments);
            Logger.Log($"NativeToolInvoker: {call.Name} -> {definition.PluginName}(\"{arguments}\")");

            try
            {
                RemoteChat.RemoteChatSessionContext.PluginStarted(definition.PluginName, arguments);

                var task = actionPlugin.Function(arguments);
                var finished = await Task.WhenAny(task, Task.Delay(CallTimeout));
                if (finished != task)
                {
                    // 不取消任务（插件接口没有取消通道），只是不再等它
                    RemoteChat.RemoteChatSessionContext.PluginCompleted(definition.PluginName, "timeout", false);
                    return Fail(call, $"Plugin '{definition.PluginName}' did not finish within {CallTimeout.TotalSeconds:F0}s.",
                        definition.PluginName, arguments);
                }

                var result = await task ?? "";
                RemoteChat.RemoteChatSessionContext.PluginCompleted(definition.PluginName, result, true);

                if (string.IsNullOrWhiteSpace(result))
                {
                    // 空结果对 function calling 是非法的（必须回一条 tool 消息）。
                    // 措辞要说清这是**成功且终态**：原来那句 "(no output)" 太含糊，
                    // 模型读成"这次没拿到东西"，会用一模一样的参数再调一遍。
                    result = "Executed successfully. No text output.";
                }

                return new NativeToolResult
                {
                    Call = call,
                    Content = result,
                    PluginName = definition.PluginName,
                    MarkerArguments = arguments,
                    Succeeded = true
                };
            }
            catch (Exception ex)
            {
                RemoteChat.RemoteChatSessionContext.PluginCompleted(definition.PluginName, ex.Message, false);
                Logger.Log($"NativeToolInvoker: {call.Name} 抛出异常: {ex.Message}");
                return Fail(call, $"Plugin error: {ex.Message}", definition.PluginName, arguments);
            }
        }

        private static async Task<NativeToolResult> InvokeStructuredAsync(NativeToolCall call,
            NativeToolDefinition definition, IStructuredToolPlugin plugin, CancellationToken cancellationToken)
        {
            var input = call.Arguments;
            string? invalidAction = null;
            if (definition.Parameters["properties"]?["action"]?["enum"] is JArray { Count: 1 } actions &&
                actions[0].Type == JTokenType.String)
            {
                var action = actions[0].Value<string>()!;
                if (input["action"] is not { Type: JTokenType.String } supplied ||
                    supplied.Value<string>() != action)
                {
                    invalidAction = $"Tool '{call.Name}' requires action '{action}'.";
                }
            }

            var arguments = BuildPluginArguments(definition, input);
            RemoteChat.RemoteChatSessionContext.PluginStarted(definition.PluginName, arguments);
            string content;
            bool succeeded;
            byte[]? image = null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(CallTimeout);
            Task<ToolExecutionResult>? execution = null;
            try
            {
                ToolExecutionResult receipt;
                if (invalidAction is not null)
                {
                    receipt = new(ToolExecutionStatus.Rejected, invalidAction);
                }
                else
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    var json = JsonSerializer.Deserialize<JsonElement>(input.ToString(Newtonsoft.Json.Formatting.None));
                    execution = plugin.ExecuteToolAsync(call.Id, json, deadline.Token);
                    receipt = await execution.WaitAsync(deadline.Token);
                }

                content = SerializeReceipt(call.Id, receipt);
                succeeded = receipt.Status is ToolExecutionStatus.Succeeded or ToolExecutionStatus.Partial;
                if (succeeded) image = receipt.PngImage;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ObserveFault(execution);
                RemoteChat.RemoteChatSessionContext.PluginCompleted(definition.PluginName, "cancelled", false);
                throw;
            }
            catch (Exception ex)
            {
                ObserveFault(execution);
                var message = deadline.IsCancellationRequested
                    ? "Tool timed out. Check the current state before retrying."
                    : "Tool execution was interrupted. Check the current state before retrying. " + ex.Message;
                content = SerializeReceipt(call.Id, new(ToolExecutionStatus.Unknown, message));
                succeeded = false;
            }

            RemoteChat.RemoteChatSessionContext.PluginCompleted(definition.PluginName, content, succeeded);
            return new NativeToolResult
            {
                Call = call,
                Content = content,
                PngImage = image,
                PluginName = definition.PluginName,
                MarkerArguments = arguments,
                Succeeded = succeeded
            };
        }

        private static string SerializeReceipt(string callId, ToolExecutionResult receipt) =>
            JsonSerializer.Serialize(new { callId, receipt.Status, receipt.Message, receipt.Data }, ReceiptJson);

        private static void ObserveFault(Task? execution)
        {
            if (execution is not null)
            {
                _ = execution.ContinueWith(task => Logger.Log($"NativeToolInvoker: {task.Exception}"),
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        /// <summary>
        /// 模型给的函数名是不是其实指向一条标记指令？是就返回那条指令的关键字。
        ///
        /// 会带上 <c>_begin</c> / <c>_end</c> 后缀，因为模型是照着提示词里
        /// <c>&lt;|see_screen_begin|&gt;</c> 这种写法把整个 token 当函数名用的。
        /// </summary>
        public static string? MatchMarkerCommand(string? toolName)
        {
            if (string.IsNullOrWhiteSpace(toolName)) return null;

            var name = toolName.Trim().ToLowerInvariant();
            foreach (var suffix in new[] { "_begin", "_end" })
            {
                if (name.EndsWith(suffix, StringComparison.Ordinal))
                {
                    name = name.Substring(0, name.Length - suffix.Length);
                    break;
                }
            }
            if (name.Length == 0) return null;

            try
            {
                var handlers = VPetLLM.Instance?.ActionProcessor?.Handlers;
                if (handlers is null) return null;

                foreach (var handler in handlers)
                {
                    if (string.Equals(handler.Keyword, name, StringComparison.OrdinalIgnoreCase))
                        return handler.Keyword;
                }
            }
            catch
            {
                // 拿不到注册表就退回泛泛的报错，不值得为此让整次调用失败
            }

            return null;
        }

        /// <summary>把 JSON 入参还原成插件认识的文本参数。</summary>
        public static string BuildPluginArguments(NativeToolDefinition definition, JObject arguments)
        {
            if (definition.ArgumentStyle == NativeToolArgumentStyle.RawText)
            {
                var key = definition.RawTextParameter;

                // 先按声明的字段取；取不到就退而用对象里的第一个值，
                // 模型偶尔会把字段名写成别的东西，没必要为此整个失败
                var token = (!string.IsNullOrEmpty(key) ? arguments[key] : null)
                            ?? arguments.Properties().FirstOrDefault()?.Value;

                var text = TokenToText(token);

                // 把参数名里编码的动词前缀拼回去（"search|" + 关键词）。
                // 模型偶尔会自己把前缀也写进值里，那就别拼第二遍。
                var prefix = definition.RawTextPrefix;
                if (!string.IsNullOrEmpty(prefix) && !text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    text = prefix + text;
                }

                return text;
            }

            var parts = new List<string>();
            foreach (var property in arguments.Properties())
            {
                var value = TokenToText(property.Value);
                if (string.IsNullOrEmpty(value)) continue;
                parts.Add($"{property.Name}({value})");
            }

            return string.Join(", ", parts);
        }

        private static string TokenToText(JToken? token)
        {
            if (token is null || token.Type == JTokenType.Null) return "";

            return token.Type switch
            {
                JTokenType.String => token.Value<string>() ?? "",
                JTokenType.Boolean => token.Value<bool>() ? "true" : "false",
                // 对象/数组原样序列化，插件自己解析（OneBot 就吃 JSON）
                JTokenType.Object or JTokenType.Array => token.ToString(Newtonsoft.Json.Formatting.None),
                _ => token.ToString()
            };
        }

        private static NativeToolResult Fail(
            NativeToolCall call, string message, string pluginName = "", string markerArguments = "")
        {
            Logger.Log($"NativeToolInvoker: {message}");
            return new NativeToolResult
            {
                Call = call,
                Content = "[error] " + message,
                PluginName = pluginName,
                MarkerArguments = markerArguments,
                Succeeded = false
            };
        }
    }
}
