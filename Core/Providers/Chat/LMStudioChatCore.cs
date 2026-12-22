using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.Net.Http;
using System.Linq;
using VPet_Simulator.Windows.Interface;
using VPetLLM.Infrastructure.Exceptions;
using ErrorHelper = global::VPetLLM.Utils.System.ErrorMessageHelper;
using SystemLogger = global::VPetLLM.Utils.System.Logger;

namespace VPetLLM.Core.Providers.Chat
{
    public class LMStudioChatCore : ChatCoreBase
    {
        public override string Name => "LM Studio";
        private readonly Setting.LMStudioSetting _lmStudioSetting;
        private readonly Setting _setting;

        public LMStudioChatCore(Setting.LMStudioSetting lmStudioSetting, Setting setting, IMainWindow mainWindow, ActionProcessor actionProcessor)
            : base(setting, mainWindow, actionProcessor)
        {
            _lmStudioSetting = lmStudioSetting;
            _setting = setting;
        }

        /// <summary>路由模式的工作 core：只服务 <paramref name="node"/> 这一个渠道，服务全部借宿主的。</summary>
        internal LMStudioChatCore(Setting.LMStudioNodeSetting node, ChatCoreBase host)
            : base(host)
        {
            _lmStudioSetting = new Setting.LMStudioSetting
            {
                LMStudioNodes = new List<Setting.LMStudioNodeSetting> { node }
            };
            _setting = Settings!;
            PinnedChannel = node;
        }

        /// <summary>
        /// 本次请求用的节点，读的是它的实时值。理由同 OllamaChatCore.Node：
        /// 单节点构造从没把 EnableToolCall / EnableVision 拷进容器，读容器等于这两个开关永远是关的。
        /// </summary>
        private Setting.LMStudioNodeSetting Node => _lmStudioSetting.LMStudioNodes.Count >= 1
            ? _lmStudioSetting.LMStudioNodes[0]
            : _legacyNode ??= new Setting.LMStudioNodeSetting
            {
                Url = _lmStudioSetting.Url,
                Model = _lmStudioSetting.Model ?? "",
                Temperature = _lmStudioSetting.Temperature,
                MaxTokens = _lmStudioSetting.MaxTokens,
                EnableAdvanced = _lmStudioSetting.EnableAdvanced,
                EnableStreaming = _lmStudioSetting.EnableStreaming,
                EnableVision = _lmStudioSetting.EnableVision,
                EnableToolCall = _lmStudioSetting.EnableToolCall
            };
        private Setting.LMStudioNodeSetting? _legacyNode;

        public LMStudioChatCore(Setting.LMStudioNodeSetting lmStudioNodeSetting, Setting setting, IMainWindow mainWindow, ActionProcessor actionProcessor)
            : base(setting, mainWindow, actionProcessor)
        {
            _lmStudioSetting = new Setting.LMStudioSetting
            {
                Url = lmStudioNodeSetting.Url,
                Model = lmStudioNodeSetting.Model,
                Temperature = lmStudioNodeSetting.Temperature,
                MaxTokens = lmStudioNodeSetting.MaxTokens,
                EnableAdvanced = lmStudioNodeSetting.EnableAdvanced,
                EnableStreaming = lmStudioNodeSetting.EnableStreaming,
                LMStudioNodes = new List<Setting.LMStudioNodeSetting> { lmStudioNodeSetting }
            };
            _setting = setting;
        }

        /// <summary>
        /// 渠道级代理模式。单节点构造时 LMStudioNodes 里就是那一个节点；
        /// 整份设置构造时按当前选中节点取。取不到就跟随默认（与本类过去的行为一致）。
        /// </summary>
        protected override Setting.ChannelProxyMode GetChannelProxyMode()
        {
            // 注意：本方法可能在**基类构造函数**执行期间被调到
            // （ChatCoreBase ctor → CreateEmbeddingService → NewEmbeddingHttpClient →
            //  CreateHttpClientHandler → GetProxy → 本虚方法），
            // 那时派生类的 _xxxSetting 还没赋值（派生 ctor 体在 base(...) 之后才跑）。
            // 所以这里必须容忍字段为 null，否则整个 EmbeddingService 会被一个 NRE 静默干掉。
            if (_lmStudioSetting is null) return Setting.ChannelProxyMode.FollowDefault;

            var node = _lmStudioSetting.LMStudioNodes.Count == 1
                ? _lmStudioSetting.LMStudioNodes[0]
                : _lmStudioSetting.GetCurrentLMStudioSetting();
            return node?.ProxyMode ?? Setting.ChannelProxyMode.FollowDefault;
        }

        /// <summary>
        /// 当前节点的思考强度。单节点构造时 LMStudioNodes 里就是那一个节点（几乎总是这条路）；
        /// 取不到就 Default（不发送该参数）。
        /// </summary>
        private Setting.ThinkingEffort GetThinkingEffort()
        {
            if (_lmStudioSetting is null) return Setting.ThinkingEffort.Default;
            var node = _lmStudioSetting.LMStudioNodes.Count >= 1
                ? _lmStudioSetting.LMStudioNodes[0]
                : _lmStudioSetting.GetCurrentLMStudioSetting();
            return node?.ThinkingEffort ?? Setting.ThinkingEffort.Default;
        }

        private string GetCurrentApiUrl()
        {
            string apiUrl = Node.Url;
            if (!apiUrl.Contains("/chat/completions"))
            {
                var baseUrl = apiUrl.TrimEnd('/');
                if (!baseUrl.EndsWith("/v1") && !baseUrl.EndsWith("/v1/"))
                {
                    baseUrl += "/v1";
                }
                apiUrl = baseUrl.TrimEnd('/') + "/chat/completions";
            }
            return apiUrl;
        }

        public override Task<string> Chat(string prompt)
        {
            return Chat(prompt, false);
        }

        private async Task<List<Message>> GetCoreHistoryAsync(bool injectRecords = false, string? userQuery = null)
        {
            var result = await GetCoreHistoryCommonAsync(injectRecords, userQuery);
            return CaptureOverflowCheckData(result);
        }

        public override async Task<string> Chat(string prompt, bool isRetry = false)
        {
            try
            {
                OnConversationTurn();

                var tempUserMessage = CreateUserMessage(prompt);
                // 提示词要说"本节点是否开启工具"，判断必须跟着这一轮的节点走
                ContextLimitKey = Utils.Common.ContextLimitGuard.MakeKey(
                    "LMStudio", Node.Url, Node.Model);
                CurrentNodeToolsEnabled = global::VPetLLM.Core.Tools.NativeToolSession.WillAttachTools(Settings, Node.EnableToolCall);
                List<Message> history = await GetCoreHistoryAsync(userQuery: isRetry ? null : prompt);
                if (tempUserMessage is not null)
                {
                    history.Add(tempUserMessage);
                }
                history = InjectRecordsIntoHistory(history);

                var messages = history.Select(m => new { role = m.Role, content = m.DisplayContent }).ToList();

                var useStreaming = UseStreaming(Node.EnableStreaming);

                object data;
                if (Node.EnableAdvanced)
                {
                    data = new
                    {
                        model = Node.Model ?? "local-model",
                        messages = messages,
                        temperature = Node.Temperature,
                        max_tokens = Node.MaxTokens,
                        stream = useStreaming
                    };
                }
                else
                {
                    data = new
                    {
                        model = Node.Model ?? "local-model",
                        messages = messages,
                        stream = useStreaming
                    };
                }

                var toolSession = global::VPetLLM.Core.Tools.NativeToolSession.TryCreate(
                    Settings, Node.EnableToolCall);

                var payload = JObject.FromObject(data);
                Utils.Common.ReasoningEffortHelper.Apply(payload, GetThinkingEffort(), Utils.Common.ReasoningApiStyle.OpenAIChat);
                if (toolSession is not null)
                {
                    toolSession.AttachOpenAiTools(payload);
                    payload["stream"] = false;
                }

                var content = new StringContent(payload.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json");
            global::VPetLLM.Core.Tools.NativeToolLoopResult? toolLoop = null;
                string message;

                using (var client = GetClient())
                {
                    var apiUrl = GetCurrentApiUrl();
                    SystemLogger.Log($"LM Studio: 请求 URL = {apiUrl}");

                    if (toolSession is not null)
                    {
                        var loop = await global::VPetLLM.Core.Tools.NativeToolLoop.RunOpenAiAsync(
                            payload, toolSession,
                            async body =>
                            {
                                var roundContent = new StringContent(
                                    body.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json");
                                var roundResponse = await client.PostAsync(apiUrl, roundContent, InterruptManager.Token);
                                if (!roundResponse.IsSuccessStatusCode)
                                {
                                    var errorMessage = await HandleHttpError(roundResponse, Settings, "LM Studio");
                                    ReportFailure(errorMessage);
                                    return null;
                                }
                                return JObject.Parse(await roundResponse.Content.ReadAsStringAsync());
                            });

                        if (!loop.Success)
                        {
                            if (ShouldRetryAfterContextLimit(prompt)) return await Chat(prompt, isRetry);
                            return "";
                        }
                        toolLoop = loop;

                        message = loop.Message;
                        ResponseHandler?.Invoke(message);
                    }
                    else if (useStreaming)
                    {
                        SystemLogger.Log("LM Studio: 使用流式传输模式");
                        var request = new HttpRequestMessage(HttpMethod.Post, apiUrl)
                        {
                            Content = content
                        };
                        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, InterruptManager.Token);

                        if (!response.IsSuccessStatusCode)
                        {
                            var errorMessage = await HandleHttpError(response, Settings, "LM Studio");
                            // 上下文超长：已经从错误里学到真实窗口，裁剪后重发一次
                            if (ShouldRetryAfterContextLimit(prompt)) return await Chat(prompt, isRetry);
                            ReportFailure(errorMessage);
                            return "";
                        }

                        var fullMessage = new StringBuilder();
                        await using var streamProcessor = new StreamingCommandProcessor((cmd) =>
                        {
                            SystemLogger.Log($"LM Studio流式: 检测到完整命令: {cmd}");
                            ResponseHandler?.Invoke(cmd);
                            return Task.CompletedTask;
                        }, VPetLLM.Instance);

                        using (var stream = await response.Content.ReadAsStreamAsync())
                        using (var reader = new System.IO.StreamReader(stream))
                        {
                            string line;
                            while ((line = await ReadStreamLineAsync(reader)) is not null && !InterruptManager.IsInterrupted)
                            {
                                if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data: "))
                                    continue;

                                var jsonData = line.Substring(6).Trim();
                                if (jsonData == "[DONE]")
                                    break;

                                try
                                {
                                    var chunk = JObject.Parse(jsonData);
                                    var delta = chunk["choices"]?[0]?["delta"]?["content"]?.ToString();
                                    if (!string.IsNullOrEmpty(delta))
                                    {
                                        fullMessage.Append(delta);
                                        streamProcessor.AddChunk(delta);
                                        StreamingChunkHandler?.Invoke(delta);
                                    }
                                }
                                catch { }
                            }
                        }
                        message = fullMessage.ToString();
                        SystemLogger.Log($"LM Studio流式: 流式传输完成，总消息长度: {message.Length}");
                    }
                    else
                    {
                        SystemLogger.Log("LM Studio: 使用非流式传输模式");
                        var response = await client.PostAsync(apiUrl, content, InterruptManager.Token);

                        if (!response.IsSuccessStatusCode)
                        {
                            var errorMessage = await HandleHttpError(response, Settings, "LM Studio");
                            // 上下文超长：已经从错误里学到真实窗口，裁剪后重发一次
                            if (ShouldRetryAfterContextLimit(prompt)) return await Chat(prompt, isRetry);
                            ReportFailure(errorMessage);
                            return "";
                        }

                        var responseString = await response.Content.ReadAsStringAsync();
                        var responseObject = JObject.Parse(responseString);
                        message = responseObject["choices"]?[0]?["message"]?["content"]?.ToString() ?? "";
                        SystemLogger.Log($"LM Studio非流式: 收到完整消息，长度: {message.Length}");
                        ResponseHandler?.Invoke(message);
                    }
                }

                if (KeepContextEnabled)
                {
                    if (tempUserMessage is not null)
                    {
                        await HistoryManager.AddMessage(tempUserMessage);
                    }
                    await PersistToolCallTraceAsync(toolLoop);
                    await HistoryManager.AddMessage(new Message { Role = "assistant", Content = PrepareAssistantHistoryContent(message) });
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
                    SystemLogger.Log("LM Studio 请求已被用户中断");
                    return "";
                }

                SystemLogger.Log($"LM Studio Chat 请求超时: {tcEx.Message}");
                var errorMessage = ErrorHelper.GetOllamaTimeoutError(Settings)
                    ?? $"LM Studio 请求超时: {tcEx.Message}";
                ReportFailure(errorMessage);
                return "";
            }
            catch (HttpRequestException httpEx)
            {
                SystemLogger.Log($"LM Studio Chat 网络异常: {httpEx.Message}");
                var errorMessage = ErrorHelper.GetOllamaConnectionError(Settings)
                    ?? $"LM Studio 网络异常: {httpEx.Message}";
                ReportFailure(errorMessage);
                return "";
            }
            catch (Exception ex)
            {
                // 用户中断：取消引发的异常不是故障，既不重试也不弹错误提示
                if (InterruptManager.IsInterrupted)
                {
                    SystemLogger.Log("LM Studio 请求已被用户中断");
                    return "";
                }

                SystemLogger.Log($"LM Studio Chat 异常: {ex.Message}");
                var errorMessage = ErrorHelper.GetFriendlyExceptionError(ex, Settings, "LM Studio");
                ReportFailure(errorMessage);
                return "";
            }
        }

        public override async Task<string> ChatWithImages(string prompt, IReadOnlyList<byte[]> images)
        {
            LastCallFailed = false;
            // 钳制尺寸，避免过大的图片被目标服务端拒收
            // 逐张钳制尺寸，避免过大的图片被目标服务端拒收；空图直接剔除
            images = images.Select(i => Utils.Common.ImageDownscaler.ClampToMaxDimension(i)!)
                           .Where(i => i is not null && i.Length > 0).ToList();
            if (images.Count == 0) return "";
            // 历史只有一个图像槽位，先留第一张（见 README 已知限制）
            var imageData = images[0];

            if (!Node.EnableVision)
            {
                var visionError = "LM Studio 未启用视觉能力，请在设置中启用 EnableVision";
                SystemLogger.Log($"LM Studio ChatWithImage 错误: {visionError}");
                ReportFailure(visionError);
                return "";
            }

            try
            {
                OnConversationTurn();

                var userContent = BuildMultimodalContent(prompt, images);

                // 提示词要说"本节点是否开启工具"，判断必须跟着这一轮的节点走
                ContextLimitKey = Utils.Common.ContextLimitGuard.MakeKey(
                    "LMStudio", Node.Url, Node.Model);
                CurrentNodeToolsEnabled = global::VPetLLM.Core.Tools.NativeToolSession.WillAttachTools(Settings, Node.EnableToolCall);
                List<Message> history = await GetCoreHistoryAsync(userQuery: prompt);
                var requestMessages = new List<object>();
                foreach (var msg in history)
                {
                    requestMessages.Add(new { role = msg.Role, content = msg.DisplayContent });
                }
                requestMessages.Add(new { role = "user", content = userContent });

                var tempUserMessage = CreateUserMessage($"[图像] {prompt}");
                if (tempUserMessage is not null)
                {
                    tempUserMessage.ImageData = imageData;
                }

                object data;
                if (Node.EnableAdvanced)
                {
                    data = new
                    {
                        model = Node.Model ?? "local-model",
                        messages = requestMessages,
                        temperature = Node.Temperature,
                        max_tokens = Node.MaxTokens,
                        stream = Node.EnableStreaming
                    };
                }
                else
                {
                    data = new
                    {
                        model = Node.Model ?? "local-model",
                        messages = requestMessages,
                        stream = Node.EnableStreaming
                    };
                }

                // 多模态同样挂工具
                var toolSession = global::VPetLLM.Core.Tools.NativeToolSession.TryCreate(
                    Settings, Node.EnableToolCall);

                var toolPayload = JObject.FromObject(data);
                Utils.Common.ReasoningEffortHelper.Apply(toolPayload, GetThinkingEffort(), Utils.Common.ReasoningApiStyle.OpenAIChat);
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
                    var apiUrl = GetCurrentApiUrl();
                    SystemLogger.Log($"LM Studio ChatWithImage: 请求 URL = {apiUrl}");

                    if (toolSession is not null)
                    {
                        var loop = await global::VPetLLM.Core.Tools.NativeToolLoop.RunOpenAiAsync(
                            toolPayload, toolSession,
                            async body =>
                            {
                                var roundContent = new StringContent(
                                    body.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json");
                                var roundResponse = await client.PostAsync(apiUrl, roundContent, InterruptManager.Token);
                                if (!roundResponse.IsSuccessStatusCode)
                                {
                                    var errorMessage = await HandleHttpError(roundResponse, Settings, "LM Studio");
                                    ReportFailure(errorMessage);
                                    return null;
                                }
                                return JObject.Parse(await roundResponse.Content.ReadAsStringAsync());
                            });

                        if (!loop.Success) return "";
                        toolLoop = loop;

                        message = loop.Message;
                        ResponseHandler?.Invoke(message);
                    }
                    else if (Node.EnableStreaming)
                    {
                        SystemLogger.Log("LM Studio ChatWithImage: 使用流式传输模式");
                        var request = new HttpRequestMessage(HttpMethod.Post, apiUrl)
                        {
                            Content = content
                        };
                        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, InterruptManager.Token);

                        if (!response.IsSuccessStatusCode)
                        {
                            var errorMessage = await HandleHttpError(response, Settings, "LM Studio");
                            ReportFailure(errorMessage);
                            return "";
                        }

                        var fullMessage = new StringBuilder();
                        await using var streamProcessor = new StreamingCommandProcessor((cmd) =>
                        {
                            SystemLogger.Log($"LM Studio流式: 检测到完整命令: {cmd}");
                            ResponseHandler?.Invoke(cmd);
                            return Task.CompletedTask;
                        }, VPetLLM.Instance);

                        using (var stream = await response.Content.ReadAsStreamAsync())
                        using (var reader = new System.IO.StreamReader(stream))
                        {
                            string line;
                            while ((line = await ReadStreamLineAsync(reader)) is not null && !InterruptManager.IsInterrupted)
                            {
                                if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data: "))
                                    continue;

                                var jsonData = line.Substring(6).Trim();
                                if (jsonData == "[DONE]")
                                    break;

                                try
                                {
                                    var chunk = JObject.Parse(jsonData);
                                    var delta = chunk["choices"]?[0]?["delta"]?["content"]?.ToString();
                                    if (!string.IsNullOrEmpty(delta))
                                    {
                                        fullMessage.Append(delta);
                                        streamProcessor.AddChunk(delta);
                                        StreamingChunkHandler?.Invoke(delta);
                                    }
                                }
                                catch { }
                            }
                        }
                        message = fullMessage.ToString();
                        SystemLogger.Log($"LM Studio ChatWithImage 流式: 传输完成，长度: {message.Length}");
                    }
                    else
                    {
                        SystemLogger.Log("LM Studio ChatWithImage: 使用非流式传输模式");
                        var response = await client.PostAsync(apiUrl, content, InterruptManager.Token);

                        if (!response.IsSuccessStatusCode)
                        {
                            var errorMessage = await HandleHttpError(response, Settings, "LM Studio");
                            ReportFailure(errorMessage);
                            return "";
                        }

                        var responseString = await response.Content.ReadAsStringAsync();
                        var responseObject = JObject.Parse(responseString);
                        message = responseObject["choices"]?[0]?["message"]?["content"]?.ToString() ?? "";
                        SystemLogger.Log($"LM Studio ChatWithImage 非流式: 收到完整消息，长度: {message.Length}");
                        ResponseHandler?.Invoke(message);
                    }
                }

                if (KeepContextEnabled)
                {
                    if (tempUserMessage is not null)
                    {
                        await HistoryManager.AddMessage(tempUserMessage);
                    }
                    await PersistToolCallTraceAsync(toolLoop);
                    await HistoryManager.AddMessage(new Message { Role = "assistant", Content = PrepareAssistantHistoryContent(message) });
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
                    SystemLogger.Log("LM Studio 请求已被用户中断");
                    return "";
                }

                SystemLogger.Log($"LM Studio ChatWithImage 请求超时: {tcEx.Message}");
                var errorMessage = ErrorHelper.GetOllamaTimeoutError(Settings)
                    ?? $"LM Studio 请求超时: {tcEx.Message}";
                ReportFailure(errorMessage);
                return "";
            }
            catch (HttpRequestException httpEx)
            {
                SystemLogger.Log($"LM Studio ChatWithImage 网络异常: {httpEx.Message}");
                var errorMessage = ErrorHelper.GetOllamaConnectionError(Settings)
                    ?? $"LM Studio 网络异常: {httpEx.Message}";
                ReportFailure(errorMessage);
                return "";
            }
            catch (Exception ex)
            {
                // 用户中断：取消引发的异常不是故障，既不重试也不弹错误提示
                if (InterruptManager.IsInterrupted)
                {
                    SystemLogger.Log("LM Studio 请求已被用户中断");
                    return "";
                }

                SystemLogger.Log($"LM Studio ChatWithImage 异常: {ex.Message}");
                var errorMessage = ErrorHelper.GetFriendlyExceptionError(ex, Settings, "LM Studio");
                ReportFailure(errorMessage);
                return "";
            }
        }

        // purpose：路由用途。LM Studio 的 core 固定一个节点，不参与按用途过滤。
        public override async Task<string> Summarize(string systemPrompt, string userContent, string purpose)
        {
            try
            {
                var messages = new object[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userContent }
                };

                var data = new
                {
                    model = Node.Model ?? "local-model",
                    messages = messages,
                    stream = false
                };

                var content = new StringContent(JsonConvert.SerializeObject(data), Encoding.UTF8, "application/json");
                using (var client = GetClient())
                {
                    var apiUrl = GetCurrentApiUrl();
                    var response = await client.PostAsync(apiUrl, content);

                    if (!response.IsSuccessStatusCode)
                    {
                        var errorMessage = await HandleHttpError(response, Settings, "LM Studio");
                        SystemLogger.Log($"LM Studio Summarize 错误: {errorMessage}");
                        throw new SummarizeFailedException(ShowDetailedErrors
                            ? errorMessage
                            : (ErrorHelper.GetSummarizeError(Settings) ?? "总结失败"))
                        { StatusCode = response.StatusCode };
                    }

                    var responseString = await response.Content.ReadAsStringAsync();
                    var responseObject = JObject.Parse(responseString);
                    return responseObject["choices"]?[0]?["message"]?["content"]?.ToString() ?? "";
                }
            }
            catch (TaskCanceledException tcEx)
            {
                SystemLogger.Log($"LM Studio Summarize 请求超时: {tcEx.Message}");
                throw new SummarizeFailedException(ErrorHelper.GetOllamaTimeoutError(Settings)
                    ?? $"LM Studio Summarize 请求超时: {tcEx.Message}", tcEx);
            }
            catch (HttpRequestException httpEx)
            {
                SystemLogger.Log($"LM Studio Summarize 网络异常: {httpEx.Message}");
                throw new SummarizeFailedException(ErrorHelper.GetOllamaConnectionError(Settings)
                    ?? $"LM Studio Summarize 网络异常: {httpEx.Message}", httpEx);
            }
            // 必须在 catch(Exception) 之前重抛，否则上面抛出的失败会被兜底分支
            // 重新变回「返回错误字符串」，这正是本次要修掉的行为。
            catch (SummarizeFailedException)
            {
                throw;
            }
            catch (Exception ex)
            {
                SystemLogger.Log($"LM Studio Summarize 异常: {ex.Message}");
                throw new SummarizeFailedException(
                    ErrorHelper.GetFriendlyExceptionError(ex, Settings, "LM Studio"), ex);
            }
        }

        public List<string> RefreshModels()
        {
            try
            {
                using (var client = GetClient())
                {
                    var baseUrl = Node.Url.TrimEnd('/');
                    if (baseUrl.EndsWith("/v1"))
                    {
                        baseUrl = baseUrl.Substring(0, baseUrl.Length - 3);
                    }
                    client.BaseAddress = new System.Uri(baseUrl);
                    var response = client.GetAsync("/v1/models").Result;

                    if (!response.IsSuccessStatusCode)
                    {
                        var errorMessage = HandleHttpError(response, Settings, "LM Studio").Result;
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
                        var parseError = ErrorHelper.IsDebugMode(Settings)
                            ? $"Failed to parse JSON response: {responseString.Substring(0, System.Math.Min(responseString.Length, 100))}"
                            : "获取模型列表失败，服务器返回了无效的响应格式。";
                        throw new System.Exception(parseError);
                    }
                    var models = new List<string>();
                    if (responseObject["data"] != null)
                    {
                        foreach (var model in responseObject["data"])
                        {
                            if (model["id"] != null)
                            {
                                models.Add(model["id"].ToString());
                            }
                        }
                    }
                    return models;
                }
            }
            catch (System.Exception ex) when (!(ex.Message.Contains("API") || ex.Message.Contains("获取模型")))
            {
                SystemLogger.Log($"LM Studio RefreshModels 异常: {ex.Message}");
                throw;
            }
        }

        private async Task<string> HandleHttpError(HttpResponseMessage response, Setting settings, string providerName)
        {
            var statusCode = response.StatusCode;
            var rawError = await response.Content.ReadAsStringAsync();

            SystemLogger.Log($"{providerName} API 错误: {(int)statusCode} {statusCode} - {rawError}");

            // 上下文超长时服务端会把真实窗口写在错误里，记下来供下一次裁剪历史
            LearnContextLimitFromError((int)statusCode, rawError);

            // 走基类那条出口：上下文装不下时给的是可行动的说明，而不是一段 JSON
            return DescribeHttpFailure(statusCode, rawError, providerName);
        }
    }
}