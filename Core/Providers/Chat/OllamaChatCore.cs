using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.Net.Http;
using VPet_Simulator.Windows.Interface;
using VPetLLM.Infrastructure.Exceptions;

namespace VPetLLM.Core.Providers.Chat
{
    public class OllamaChatCore : ChatCoreBase
    {
        public override string Name => "Ollama";
        private readonly Setting.OllamaSetting _ollamaSetting;
        private readonly Setting _setting;
        public OllamaChatCore(Setting.OllamaSetting ollamaSetting, Setting setting, IMainWindow mainWindow, ActionProcessor actionProcessor)
            : base(setting, mainWindow, actionProcessor)
        {
            _ollamaSetting = ollamaSetting;
            _setting = setting;
        }

        /// <summary>路由模式的工作 core：只服务 <paramref name="node"/> 这一个渠道，服务全部借宿主的。</summary>
        internal OllamaChatCore(Setting.OllamaNodeSetting node, ChatCoreBase host)
            : base(host)
        {
            _ollamaSetting = new Setting.OllamaSetting
            {
                OllamaNodes = new List<Setting.OllamaNodeSetting> { node }
            };
            _setting = Settings!;
            PinnedChannel = node;
        }

        /// <summary>
        /// 本次请求用的节点。单节点构造（几乎总是这条路）时就是那一个节点，读的是它的实时值；
        /// 只有整份设置构造且没有节点时，才用容器上的旧字段拼一个。
        ///
        /// 以前这里读的是容器字段，而单节点构造只往容器里拷了一部分（没拷 EnableToolCall /
        /// EnableVision），于是本渠道的原生工具调用和识图开关实际上一直不生效。
        /// </summary>
        private Setting.OllamaNodeSetting Node => _ollamaSetting.OllamaNodes.Count >= 1
            ? _ollamaSetting.OllamaNodes[0]
            : _legacyNode ??= new Setting.OllamaNodeSetting
            {
                Url = _ollamaSetting.Url,
                Model = _ollamaSetting.Model ?? "",
                Temperature = _ollamaSetting.Temperature,
                MaxTokens = _ollamaSetting.MaxTokens,
                EnableAdvanced = _ollamaSetting.EnableAdvanced,
                EnableStreaming = _ollamaSetting.EnableStreaming,
                EnableVision = _ollamaSetting.EnableVision,
                EnableToolCall = _ollamaSetting.EnableToolCall
            };
        private Setting.OllamaNodeSetting? _legacyNode;

        public OllamaChatCore(Setting.OllamaNodeSetting ollamaNodeSetting, Setting setting, IMainWindow mainWindow, ActionProcessor actionProcessor)
            : base(setting, mainWindow, actionProcessor)
        {
            _ollamaSetting = new Setting.OllamaSetting
            {
                Url = ollamaNodeSetting.Url,
                Model = ollamaNodeSetting.Model,
                Temperature = ollamaNodeSetting.Temperature,
                MaxTokens = ollamaNodeSetting.MaxTokens,
                EnableAdvanced = ollamaNodeSetting.EnableAdvanced,
                EnableStreaming = ollamaNodeSetting.EnableStreaming,
                OllamaNodes = new List<Setting.OllamaNodeSetting> { ollamaNodeSetting }
            };
            _setting = setting;
        }

        /// <summary>
        /// 渠道级代理模式。单节点构造时 OllamaNodes 里就是那一个节点；
        /// 整份设置构造时按当前选中节点取。取不到就跟随默认（与本类过去的行为一致）。
        /// </summary>
        protected override Setting.ChannelProxyMode GetChannelProxyMode()
        {
            // 注意：本方法可能在**基类构造函数**执行期间被调到
            // （ChatCoreBase ctor → CreateEmbeddingService → NewEmbeddingHttpClient →
            //  CreateHttpClientHandler → GetProxy → 本虚方法），
            // 那时派生类的 _xxxSetting 还没赋值（派生 ctor 体在 base(...) 之后才跑）。
            // 所以这里必须容忍字段为 null，否则整个 EmbeddingService 会被一个 NRE 静默干掉。
            if (_ollamaSetting is null) return Setting.ChannelProxyMode.FollowDefault;

            var node = _ollamaSetting.OllamaNodes.Count == 1
                ? _ollamaSetting.OllamaNodes[0]
                : _ollamaSetting.GetCurrentOllamaSetting();
            return node?.ProxyMode ?? Setting.ChannelProxyMode.FollowDefault;
        }

        /// <summary>
        /// 当前节点的思考强度。单节点构造时 OllamaNodes 里就是那一个节点（几乎总是这条路）；
        /// 整份设置构造时取当前选中节点，取不到就 Default（不发送该参数）。
        /// </summary>
        private Setting.ThinkingEffort GetThinkingEffort()
        {
            if (_ollamaSetting is null) return Setting.ThinkingEffort.Default;
            var node = _ollamaSetting.OllamaNodes.Count >= 1
                ? _ollamaSetting.OllamaNodes[0]
                : _ollamaSetting.GetCurrentOllamaSetting();
            if (node is null || NoThinkingModels.ContainsKey(ThinkingKey(node))) return Setting.ThinkingEffort.Default;
            return node.ThinkingEffort;
        }

        // 节点设了思考强度、模型却换成了不支持思考的（如 qwen2.5），Ollama 会整个请求 400。
        // 按 地址+模型 记住，本次运行内不再给它发 think；换模型就重新按设置发
        private static readonly global::System.Collections.Concurrent.ConcurrentDictionary<string, byte> NoThinkingModels =
            new(StringComparer.OrdinalIgnoreCase);

        private bool _thinkingRejected;

        private static string ThinkingKey(Setting.OllamaNodeSetting node) => $"{node.Url?.TrimEnd('/')}|{node.Model?.Trim()}";

        protected override void OnHttpError(int status, string? rawBody)
        {
            if (status != 400 || rawBody?.Contains("does not support thinking", StringComparison.OrdinalIgnoreCase) != true) return;
            if (GetThinkingEffort() == Setting.ThinkingEffort.Default) return;

            var node = _ollamaSetting.OllamaNodes.Count >= 1 ? _ollamaSetting.OllamaNodes[0] : _ollamaSetting.GetCurrentOllamaSetting();
            if (node is null || !NoThinkingModels.TryAdd(ThinkingKey(node), 0)) return;

            _thinkingRejected = true;
            Logger.Log($"Ollama: 模型 {node.Model} 不支持思考，节点上的思考强度对它无效，去掉思考参数后重发");
        }

        /// <summary>这台 Ollama 的上下文窗口（在一键化本地部署里设），0 = 不发送。</summary>
        private int ContextLength => _setting?.Ollama?.GetContextLength(Node.Url) ?? 0;

        /// <summary>
        /// 请求的 options 段：温度/最大输出跟"自定义生成参数"开关走，上下文窗口单独看 <see cref="ContextLength"/>。
        /// 都没有时返回 null（不发 options）。
        /// </summary>
        private Dictionary<string, object>? BuildOptions(bool includeGeneration = true)
        {
            var options = new Dictionary<string, object>();
            if (includeGeneration && Node.EnableAdvanced)
            {
                options["temperature"] = Node.Temperature;
                options["num_predict"] = Node.MaxTokens;
            }
            if (ContextLength is var ctx and > 0)
                options["num_ctx"] = ctx;
            return options.Count > 0 ? options : null;
        }

        /// <summary>
        /// 探明的上下文上限按这个键记。窗口大小也进键：用户把 4096 改成 16384 后，
        /// 旧窗口下学到的小预算不能继续按着历史裁。
        /// </summary>
        private string MakeContextLimitKey() => Utils.Common.ContextLimitGuard.MakeKey(
            "Ollama", Node.Url, ContextLength is var ctx and > 0 ? $"{Node.Model}#ctx{ctx}" : Node.Model);

        protected override string ContextWindowAdvice =>
            "请打开「一键化本地部署」，在「部署」页把上下文窗口调大（比如 8192），或关掉部分插件、缩短角色设定。";

        /// <summary>刚学到"该去掉思考参数"或"该裁上下文"时返回 true，调用方把整个请求重发一遍。</summary>
        private bool ShouldRetryRequest(string prompt)
        {
            if (_thinkingRejected)
            {
                _thinkingRejected = false;
                return true;
            }
            return ShouldRetryAfterContextLimit(prompt);
        }

        public override Task<string> Chat(string prompt)
        {
            return Chat(prompt, false);
        }

        /// <summary>
        /// 发送带图像的多模态消息
        /// </summary>
        /// <param name="prompt">文本提示</param>
        /// <param name="imageData">图像数据</param>
        /// <returns>响应内容</returns>
        public override async Task<string> ChatWithImages(string prompt, IReadOnlyList<byte[]> images)
        {
            LastCallFailed = false;
            // 逐张钳制尺寸，避免过大的图片被目标服务端拒收；空图直接剔除
            images = images.Select(i => Utils.Common.ImageDownscaler.ClampToMaxDimension(i)!)
                           .Where(i => i is not null && i.Length > 0).ToList();
            if (images.Count == 0) return "";
            // 历史只有一个图像槽位，先留第一张（见 README 已知限制）
            var imageData = images[0];

            try
            {
                // Handle conversation turn for record weight decrement
                OnConversationTurn();

                // 检查视觉能力是否启用
                if (!Node.EnableVision)
                {
                    var visionError = "Ollama 未启用视觉能力，请在设置中启用 EnableVision";
                    Logger.Log($"Ollama ChatWithImage 错误: {visionError}");
                    ReportFailure(visionError);
                    return "";
                }

                // 验证图像数据
                if (images.Count == 0)
                {
                    var invalidImageError = "图像数据无效";
                    Logger.Log($"Ollama ChatWithImage 错误: {invalidImageError}");
                    ReportFailure(invalidImageError);
                    return "";
                }

                Logger.Log($"Ollama ChatWithImage: 发送多模态消息，图像大小: {DescribeImages(images)}");

                // Ollama 的 images 字段本来就是数组，多图天然支持
                var base64Images = images.Select(Convert.ToBase64String).ToArray();

                // 创建用户消息
                var tempUserMessage = CreateUserMessage($"[图像] {prompt}");
                if (tempUserMessage is not null)
                {
                    // 保存图像数据到消息对象（用于历史记录）
                    tempUserMessage.ImageData = imageData;
                }

                // 构建历史记录
                // 提示词要说"本节点是否开启工具"，判断必须跟着这一轮的节点走
                ContextLimitKey = MakeContextLimitKey();
                CurrentNodeToolsEnabled = global::VPetLLM.Core.Tools.NativeToolSession.WillAttachTools(Settings, Node.EnableToolCall);
                List<Message> history = await GetCoreHistoryAsync(userQuery: prompt);
                // 如果有临时用户消息，添加到历史末尾用于API请求
                if (tempUserMessage is not null)
                {
                    history.Add(tempUserMessage);
                }
                // 在添加用户消息后注入重要记录
                history = InjectRecordsIntoHistory(history);

                // 构建请求负载 - Ollama 格式需要在消息级别添加 images 数组
                var messages = new List<object>();
                foreach (var msg in history)
                {
                    var messageObj = new Dictionary<string, object>
                    {
                        ["role"] = msg.Role,
                        ["content"] = msg.DisplayContent
                    };

                    // 本轮这条消息带的是本次截的全部图；Message 只有一个图像槽位，
                    // 所以多图不能靠 msg.ImageData 取，得直接用手上的 base64Images。
                    // 历史图不再回放：和其它通道一致，只发当轮图，避免每轮把旧截图读盘+Base64。
                    if (ReferenceEquals(msg, tempUserMessage))
                    {
                        messageObj["images"] = base64Images;
                    }

                    messages.Add(messageObj);
                }

                var useStreaming = UseStreaming(Node.EnableStreaming);

                var data = new
                {
                    model = Node.Model,
                    messages = messages,
                    stream = useStreaming,
                    options = BuildOptions()
                };
                // 多模态同样挂工具。Ollama 认 OpenAI 那套 tools 声明，但响应是自己的格式
                // （message.tool_calls，无 id），所以解析走 RunOllamaAsync。
                var toolSession = global::VPetLLM.Core.Tools.NativeToolSession.TryCreate(
                    Settings, Node.EnableToolCall);

                var toolPayload = JObject.FromObject(data);
                Utils.Common.ReasoningEffortHelper.Apply(toolPayload, GetThinkingEffort(), Utils.Common.ReasoningApiStyle.Ollama);
                if (toolSession is not null)
                {
                    toolSession.AttachOpenAiTools(toolPayload);
                    // 工具循环强制非流式，见 NativeToolLoop 的说明
                    toolPayload["stream"] = false;
                }

                var content = new StringContent(toolPayload.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json");
            global::VPetLLM.Core.Tools.NativeToolLoopResult? toolLoop = null;

                string message;
                using (var client = GetClient())
                {
                    client.BaseAddress = new System.Uri(Node.Url);

                    if (toolSession is not null)
                    {
                        var loop = await global::VPetLLM.Core.Tools.NativeToolLoop.RunOllamaAsync(
                            toolPayload, toolSession,
                            async body =>
                            {
                                var roundContent = new StringContent(
                                    body.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json");
                                var roundResponse = await client.PostAsync("/api/chat", roundContent, InterruptManager.Token);
                                if (!roundResponse.IsSuccessStatusCode)
                                {
                                    var errorMessage = await HandleHttpErrorAsync(roundResponse, "Ollama");
                                    // 去掉思考参数就能重发的失败不报给用户
                                    if (!_thinkingRejected) ReportFailure(errorMessage);
                                    return null;
                                }
                                return JObject.Parse(await roundResponse.Content.ReadAsStringAsync());
                            });

                        if (!loop.Success)
                        {
                            if (ShouldRetryRequest(prompt)) return await ChatWithImages(prompt, images);
                            return "";
                        }
                        toolLoop = loop;

                        message = loop.Message;
                        ResponseHandler?.Invoke(message);
                    }
                    else if (useStreaming)
                    {
                        // 流式传输模式
                        Logger.Log("Ollama ChatWithImage: 使用流式传输模式");
                        var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
                        {
                            Content = content
                        };
                        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, InterruptManager.Token);
                        if (!response.IsSuccessStatusCode)
                        {
                            // EnsureSuccessStatusCode 会把响应体连同错误一起丢掉，
                            // 而"上下文超长"的窗口大小恰恰只写在响应体里
                            var errorMessage = await HandleHttpErrorAsync(response, "Ollama");
                            // 上下文超长：已经从错误里学到真实窗口，裁剪后重发一次
                            if (ShouldRetryRequest(prompt)) return await ChatWithImages(prompt, images);
                            ReportFailure(errorMessage);
                            return "";
                        }

                        var fullMessage = new StringBuilder();
                        await using var streamProcessor = new StreamingCommandProcessor((cmd) =>
                        {
                            // 当检测到完整命令时，立即处理（流式模式下逐个命令处理）
                            Logger.Log($"Ollama流式: 检测到完整命令: {cmd}");
                            ResponseHandler?.Invoke(cmd);
                            return Task.CompletedTask;
                        });

                        using (var stream = await response.Content.ReadAsStreamAsync())
                        using (var reader = new System.IO.StreamReader(stream))
                        {
                            string line;
                            while ((line = await ReadStreamLineAsync(reader)) is not null && !InterruptManager.IsInterrupted)
                            {
                                if (string.IsNullOrWhiteSpace(line))
                                    continue;

                                try
                                {
                                    var chunk = JObject.Parse(line);
                                    var delta = chunk["message"]?["content"]?.ToString();
                                    if (!string.IsNullOrEmpty(delta))
                                    {
                                        fullMessage.Append(delta);
                                        // 将新片段传递给流式处理器，检测完整命令
                                        streamProcessor.AddChunk(delta);
                                        // 通知流式文本更新（用于显示）
                                        StreamingChunkHandler?.Invoke(delta);
                                    }

                                    // 检查是否完成
                                    if (chunk["done"]?.Value<bool>() == true)
                                        break;
                                }
                                catch
                                {
                                    // 忽略解析错误，继续处理下一行
                                }
                            }
                        }
                        message = fullMessage.ToString();
                        Logger.Log($"Ollama流式: 流式传输完成，总消息长度: {message.Length}");
                        // 注意：流式模式下不再调用 ResponseHandler，因为已经通过 streamProcessor 逐个处理了
                    }
                    else
                    {
                        // 非流式传输模式
                        Logger.Log("Ollama ChatWithImage: 使用非流式传输模式");
                        var response = await client.PostAsync("/api/chat", content, InterruptManager.Token);
                        if (!response.IsSuccessStatusCode)
                        {
                            var errorMessage = await HandleHttpErrorAsync(response, "Ollama");
                            // 上下文超长：已经从错误里学到真实窗口，裁剪后重发一次
                            if (ShouldRetryRequest(prompt)) return await ChatWithImages(prompt, images);
                            ReportFailure(errorMessage);
                            return "";
                        }
                        var responseString = await response.Content.ReadAsStringAsync();
                        var responseObject = JObject.Parse(responseString);
                        message = responseObject["message"]["content"].ToString();
                        Logger.Log($"Ollama非流式: 收到完整消息，长度: {message.Length}");
                        // 非流式模式下，一次性处理完整消息
                        ResponseHandler?.Invoke(message);
                    }
                }

                // API调用成功后，才将用户消息和助手回复保存到历史记录
                if (KeepContextEnabled)
                {
                    // 先保存用户消息（包含图像数据）
                    if (tempUserMessage is not null)
                    {
                        await HistoryManager.AddMessage(tempUserMessage);
                    }
                    // 再保存助手回复
                    await PersistToolCallTraceAsync(toolLoop);
                    await HistoryManager.AddMessage(new Message { Role = "assistant", Content = PrepareAssistantHistoryContent(message) });
                    // 保存历史记录
                    SaveHistory();
                    TriggerOverflowCheckAfterSuccess();
                }
                return "";
            }
            catch (TaskCanceledException tcEx)
            {
                // 用户中断时 HttpClient 抛的就是 TaskCanceledException，不是超时
                if (InterruptManager.IsInterrupted)
                {
                    Logger.Log("Ollama 请求已被用户中断");
                    return "";
                }

                Logger.Log($"Ollama ChatWithImage 请求超时: {tcEx.Message}");
                var errorMessage = ErrorMessageHelper.GetOllamaTimeoutError(Settings)
                    ?? $"Ollama 请求超时: {tcEx.Message}";
                ReportFailure(errorMessage);
                return "";
            }
            catch (HttpRequestException httpEx)
            {
                Logger.Log($"Ollama ChatWithImage 网络异常: {httpEx.Message}");
                var errorMessage = ErrorMessageHelper.GetOllamaConnectionError(Settings)
                    ?? $"Ollama 网络异常: {httpEx.Message}";
                ReportFailure(errorMessage);
                return "";
            }
            catch (Exception ex)
            {
                // 用户中断：取消引发的异常不是故障，既不重试也不弹错误提示
                if (InterruptManager.IsInterrupted)
                {
                    Logger.Log("Chat 请求已被用户中断");
                    return "";
                }

                Logger.Log($"Ollama ChatWithImage 异常: {ex.Message}");
                var errorMessage = ErrorMessageHelper.GetFriendlyExceptionError(ex, Settings, "Ollama");
                ReportFailure(errorMessage);
                return "";
            }
        }

        public override async Task<string> Chat(string prompt, bool isRetry = false)
        {
            try
            {
                // Handle conversation turn for record weight decrement
                OnConversationTurn();

                // 临时构建包含当前用户消息的历史记录（用于API请求），但不立即保存到数据库
                // 使用 CreateUserMessage 自动设置时间戳和状态信息
                var tempUserMessage = CreateUserMessage(prompt);

                // 提示词要说"本节点是否开启工具"，判断必须跟着这一轮的节点走
                ContextLimitKey = MakeContextLimitKey();
                CurrentNodeToolsEnabled = global::VPetLLM.Core.Tools.NativeToolSession.WillAttachTools(Settings, Node.EnableToolCall);
                List<Message> history = await GetCoreHistoryAsync(userQuery: isRetry ? null : prompt);
                // 如果有临时用户消息，添加到历史末尾用于API请求
                if (tempUserMessage is not null)
                {
                    history.Add(tempUserMessage);
                }
                // 在添加用户消息后注入重要记录
                history = InjectRecordsIntoHistory(history);

                var data = new
                {
                    model = Node.Model,
                    messages = history.Select(m => new { role = m.Role, content = m.DisplayContent }),
                    stream = Node.EnableStreaming,
                    options = BuildOptions()
                };
                var toolSession = global::VPetLLM.Core.Tools.NativeToolSession.TryCreate(
                    Settings, Node.EnableToolCall);

                var payload = JObject.FromObject(data);
                Utils.Common.ReasoningEffortHelper.Apply(payload, GetThinkingEffort(), Utils.Common.ReasoningApiStyle.Ollama);
                if (toolSession is not null)
                {
                    toolSession.AttachOpenAiTools(payload);
                    // Ollama 也认 OpenAI 那套 tools 声明，但结果格式是自己的一套（见 ParseOllamaToolCalls）
                    payload["stream"] = false;
                }

                var content = new StringContent(payload.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json");
            global::VPetLLM.Core.Tools.NativeToolLoopResult? toolLoop = null;

                string message;
                using (var client = GetClient())
                {
                    client.BaseAddress = new System.Uri(Node.Url);

                    if (toolSession is not null)
                    {
                        var loop = await global::VPetLLM.Core.Tools.NativeToolLoop.RunOllamaAsync(
                            payload, toolSession,
                            async body =>
                            {
                                var roundContent = new StringContent(
                                    body.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json");
                                var roundResponse = await client.PostAsync("/api/chat", roundContent, InterruptManager.Token);
                                if (!roundResponse.IsSuccessStatusCode)
                                {
                                    var errorMessage = await HandleHttpErrorAsync(roundResponse, "Ollama");
                                    Logger.Log($"Ollama: 工具调用请求失败 {(int)roundResponse.StatusCode}");
                                    // 去掉思考参数就能重发的失败不报给用户
                                    if (!_thinkingRejected) ReportFailure(errorMessage);
                                    return null;
                                }
                                return JObject.Parse(await roundResponse.Content.ReadAsStringAsync());
                            });

                        if (!loop.Success)
                        {
                            if (ShouldRetryRequest(prompt)) return await Chat(prompt, isRetry);
                            return "";
                        }
                        toolLoop = loop;

                        message = loop.Message;
                        ResponseHandler?.Invoke(message);
                    }
                    else if (Node.EnableStreaming)
                    {
                        // 流式传输模式
                        Logger.Log("Ollama: 使用流式传输模式");
                        var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
                        {
                            Content = content
                        };
                        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, InterruptManager.Token);
                        if (!response.IsSuccessStatusCode)
                        {
                            // EnsureSuccessStatusCode 会把响应体连同错误一起丢掉，
                            // 而"上下文超长"的窗口大小恰恰只写在响应体里
                            var errorMessage = await HandleHttpErrorAsync(response, "Ollama");
                            if (ShouldRetryRequest(prompt)) return await Chat(prompt, isRetry);
                            ReportFailure(errorMessage);
                            return "";
                        }

                        var fullMessage = new StringBuilder();
                        await using var streamProcessor = new StreamingCommandProcessor((cmd) =>
                        {
                            // 当检测到完整命令时，立即处理（流式模式下逐个命令处理）
                            Logger.Log($"Ollama流式: 检测到完整命令: {cmd}");
                            ResponseHandler?.Invoke(cmd);
                            return Task.CompletedTask;
                        });

                        using (var stream = await response.Content.ReadAsStreamAsync())
                        using (var reader = new System.IO.StreamReader(stream))
                        {
                            string line;
                            while ((line = await ReadStreamLineAsync(reader)) is not null && !InterruptManager.IsInterrupted)
                            {
                                if (string.IsNullOrWhiteSpace(line))
                                    continue;

                                try
                                {
                                    var chunk = JObject.Parse(line);
                                    var delta = chunk["message"]?["content"]?.ToString();
                                    if (!string.IsNullOrEmpty(delta))
                                    {
                                        fullMessage.Append(delta);
                                        // 将新片段传递给流式处理器，检测完整命令
                                        streamProcessor.AddChunk(delta);
                                        // 通知流式文本更新（用于显示）
                                        StreamingChunkHandler?.Invoke(delta);
                                    }

                                    // 检查是否完成
                                    if (chunk["done"]?.Value<bool>() == true)
                                        break;
                                }
                                catch
                                {
                                    // 忽略解析错误，继续处理下一行
                                }
                            }
                        }
                        message = fullMessage.ToString();
                        Logger.Log($"Ollama流式: 流式传输完成，总消息长度: {message.Length}");
                        // 注意：流式模式下不再调用 ResponseHandler，因为已经通过 streamProcessor 逐个处理了
                    }
                    else
                    {
                        // 非流式传输模式
                        Logger.Log("Ollama: 使用非流式传输模式");
                        var response = await client.PostAsync("/api/chat", content, InterruptManager.Token);
                        if (!response.IsSuccessStatusCode)
                        {
                            var errorMessage = await HandleHttpErrorAsync(response, "Ollama");
                            if (ShouldRetryRequest(prompt)) return await Chat(prompt, isRetry);
                            ReportFailure(errorMessage);
                            return "";
                        }
                        var responseString = await response.Content.ReadAsStringAsync();
                        var responseObject = JObject.Parse(responseString);
                        message = responseObject["message"]["content"].ToString();
                        Logger.Log($"Ollama非流式: 收到完整消息，长度: {message.Length}");
                        // 非流式模式下，一次性处理完整消息
                        ResponseHandler?.Invoke(message);
                    }
                }

                // API调用成功后，才将用户消息和助手回复保存到历史记录
                if (KeepContextEnabled)
                {
                    // 先保存用户消息
                    if (tempUserMessage is not null)
                    {
                        await HistoryManager.AddMessage(tempUserMessage);
                    }
                    // 再保存助手回复
                    await PersistToolCallTraceAsync(toolLoop);
                    await HistoryManager.AddMessage(new Message { Role = "assistant", Content = PrepareAssistantHistoryContent(message) });
                    // 保存历史记录
                    SaveHistory();
                    TriggerOverflowCheckAfterSuccess();
                }
                return "";
            }
            catch (TaskCanceledException tcEx)
            {
                // 用户中断时 HttpClient 抛的就是 TaskCanceledException，不是超时
                if (InterruptManager.IsInterrupted)
                {
                    Logger.Log("Ollama 请求已被用户中断");
                    return "";
                }

                Logger.Log($"Ollama Chat 请求超时: {tcEx.Message}");
                var errorMessage = ErrorMessageHelper.GetOllamaTimeoutError(Settings)
                    ?? $"Ollama 请求超时: {tcEx.Message}\n{tcEx.StackTrace}";
                ReportFailure(errorMessage);
                return "";
            }
            catch (HttpRequestException httpEx)
            {
                Logger.Log($"Ollama Chat 网络异常: {httpEx.Message}");
                var errorMessage = ErrorMessageHelper.GetOllamaConnectionError(Settings)
                    ?? $"Ollama 网络异常: {httpEx.Message}\n{httpEx.StackTrace}";
                ReportFailure(errorMessage);
                return "";
            }
            catch (Exception ex)
            {
                // 用户中断：取消引发的异常不是故障，既不重试也不弹错误提示
                if (InterruptManager.IsInterrupted)
                {
                    Logger.Log("Chat 请求已被用户中断");
                    return "";
                }

                Logger.Log($"Ollama Chat 异常: {ex.Message}");
                var errorMessage = ErrorMessageHelper.GetFriendlyExceptionError(ex, Settings, "Ollama");
                ReportFailure(errorMessage);
                return "";
            }
        }

        // purpose：路由用途。Ollama 的 core 固定一个节点，不参与按用途过滤。
        public override async Task<string> Summarize(string systemPrompt, string userContent, string purpose)
        {
            try
            {
                var combinedPrompt = $"{systemPrompt}\n\n{userContent}";
                var data = new
                {
                    model = Node.Model,
                    prompt = combinedPrompt,
                    stream = false,
                    // 只带窗口不带温度：总结一直是服务端默认参数，但窗口和聊天不一致的话 Ollama 每次切换都要重载模型
                    options = BuildOptions(includeGeneration: false)
                };
                var content = new StringContent(JsonConvert.SerializeObject(data), Encoding.UTF8, "application/json");
                using (var client = GetClient())
                {
                    client.BaseAddress = new System.Uri(Node.Url);
                    var response = await client.PostAsync("/api/generate", content);

                    if (!response.IsSuccessStatusCode)
                    {
                        var errorMessage = await HandleHttpErrorAsync(response, "Ollama");
                        Logger.Log($"Ollama Summarize 错误: {errorMessage}");
                        throw new SummarizeFailedException(ShowDetailedErrors
                            ? errorMessage
                            : (ErrorMessageHelper.GetSummarizeError(Settings) ?? "总结失败"))
                        { StatusCode = response.StatusCode };
                    }

                    var responseString = await response.Content.ReadAsStringAsync();
                    var responseObject = JObject.Parse(responseString);
                    return responseObject["response"].ToString();
                }
            }
            catch (TaskCanceledException tcEx)
            {
                Logger.Log($"Ollama Summarize 请求超时: {tcEx.Message}");
                throw new SummarizeFailedException(ErrorMessageHelper.GetOllamaTimeoutError(Settings)
                    ?? $"Ollama Summarize 请求超时: {tcEx.Message}", tcEx);
            }
            catch (HttpRequestException httpEx)
            {
                Logger.Log($"Ollama Summarize 网络异常: {httpEx.Message}");
                throw new SummarizeFailedException(ErrorMessageHelper.GetOllamaConnectionError(Settings)
                    ?? $"Ollama Summarize 网络异常: {httpEx.Message}", httpEx);
            }
            // 必须在 catch(Exception) 之前重抛，否则上面抛出的失败会被兜底分支
            // 重新变回「返回错误字符串」，这正是本次要修掉的行为。
            catch (SummarizeFailedException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Log($"Ollama Summarize 异常: {ex.Message}");
                throw new SummarizeFailedException(
                    ErrorMessageHelper.GetFriendlyExceptionError(ex, Settings, "Ollama"), ex);
            }
        }

        private async Task<List<Message>> GetCoreHistoryAsync(bool injectRecords = false, string? userQuery = null)
        {
            var result = await GetCoreHistoryCommonAsync(injectRecords, userQuery);
            return CaptureOverflowCheckData(result);
        }
        /// <summary>
        /// 手动刷新可用模型列表
        /// </summary>
        public List<string> RefreshModels()
        {
            try
            {
                using (var client = GetClient())
                {
                    client.BaseAddress = new System.Uri(Node.Url);
                    var response = client.GetAsync("/api/tags").Result;

                    if (!response.IsSuccessStatusCode)
                    {
                        var errorMessage = ErrorMessageHelper.HandleHttpResponseError(response, Settings, "Ollama").Result;
                        throw new System.Exception(errorMessage);
                    }

                    var responseString = response.Content.ReadAsStringAsync().Result;
                    JObject responseObject;
                    try
                    {
                        responseObject = JObject.Parse(responseString);
                    }
                    catch (JsonReaderException)
                    {
                        var parseError = ErrorMessageHelper.IsDebugMode(Settings)
                            ? $"Failed to parse JSON response: {responseString.Substring(0, System.Math.Min(responseString.Length, 100))}"
                            : "获取模型列表失败，服务器返回了无效的响应格式。";
                        throw new System.Exception(parseError);
                    }
                    var models = new List<string>();
                    foreach (var model in responseObject["models"])
                    {
                        models.Add(model["name"].ToString());
                    }
                    return models;
                }
            }
            catch (System.Exception ex) when (!(ex.Message.Contains("API") || ex.Message.Contains("获取模型")))
            {
                var errorMessage = ErrorMessageHelper.GetFriendlyExceptionError(ex, Settings, "Ollama");
                throw new System.Exception(errorMessage);
            }
        }

        public new List<string> GetModels()
        {
            // 返回空列表，避免启动时自动扫描
            return new List<string>();
        }
    }
}