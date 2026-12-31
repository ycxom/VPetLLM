using VPet_Simulator.Windows.Interface;
using System.Net;
using System.Net.Http;
using VPetLLM.Core.Data.Managers;
using VPetLLM.Core.Services.Embedding;

namespace VPetLLM.Core.Abstractions.Base
{
    public abstract class ChatCoreBase : IChatCore
    {
        public abstract string Name { get; }
        public HistoryManager HistoryManager { get; }
        public RecordManager RecordManager { get; }
        public SkillManager SkillManager { get; }
        public OverflowManager? OverflowManager { get; private set; }
        /// <summary>向量化服务，未启用/构造失败时为 null。供插件通过 EmbedTextAsync 复用。</summary>
        public EmbeddingService? EmbeddingService { get; private set; }
        protected Setting? Settings { get; }
        protected IMainWindow? MainWindow { get; }
        protected ActionProcessor? ActionProcessor { get; }
        protected SystemMessageProvider SystemMessageProvider { get; }
        protected ContextFilter ContextFilter { get; }

        // 溢出检查缓存数据 — 在各 Provider API 成功时触发，而非 GetCoreHistoryCommonAsync 中火抛
        protected List<Message>? _pendingOverflowHistory;
        protected int _pendingOverflowSnapshotCount;
        protected Action<string> ResponseHandler;
        protected Action<string> StreamingChunkHandler;

        /// <summary>
        /// 错误通道：ReportFailure 的错误文本优先走这里，与模型回复管线分离。
        /// </summary>
        protected Action<string> FailureHandler;

        protected ChatCoreBase()
        {
            ResponseHandler = response => global::VPetLLM.Core.RemoteChat.RemoteChatSessionContext.CaptureAssistant(response);
            StreamingChunkHandler = chunk => global::VPetLLM.Core.RemoteChat.RemoteChatSessionContext.CaptureAssistant(chunk);
        }
        public abstract Task<string> Chat(string prompt);
        public abstract Task<string> Chat(string prompt, bool isRetry);
        /// <summary>
        /// 无用途的总结入口，等价于 purpose="Compression"。
        /// 保留两参签名：已发布的插件按这个签名编译，改签名会 MissingMethodException。
        /// </summary>
        public Task<string> Summarize(string systemPrompt, string userContent) => Summarize(systemPrompt, userContent, "Compression");
        /// <summary>
        /// 生成总结（带路由用途）。失败时抛 <see cref="VPetLLM.Infrastructure.Exceptions.SummarizeFailedException"/>，
        /// 异常消息是可直接展示的文案；绝不能把错误文案当返回值。成功时允许返回空串。
        /// purpose 决定优先走哪类渠道："Compression"（上下文压缩/溢出/技能专家）、
        /// "Memory"（记忆检索专家总结）、"Diary"（日记生成）。
        /// </summary>
        public abstract Task<string> Summarize(string systemPrompt, string userContent, string purpose);

        /// <summary>
        /// 对单条文本取 L2 归一化向量，供插件做向量索引/检索。
        /// 向量化未启用或后端不可用时返回 null（调用方据此退回关键词检索）。
        /// </summary>
        public async Task<float[]?> EmbedTextAsync(string text)
        {
            if (EmbeddingService is null || string.IsNullOrWhiteSpace(text))
                return null;
            return await EmbeddingService.EmbedQueryAsync(text);
        }

        /// <summary>
        /// 最近一次调用是否失败。
        ///
        /// 为什么需要它：错误文本经 ReportFailure 送出（优先走错误通道）、正常回复经
        /// ResponseHandler 送出，但两者之后一律 return ""，返回值无法区分成败。
        /// 前置多模态因此差点把「API调用失败: Forbidden ...」当成图片描述返回成功，
        /// 导致视觉节点容灾形同虚设。这个标志位就是用来区分的。
        /// </summary>
        public bool LastCallFailed { get; protected set; }

        /// <summary>最近一次成功调用消耗的 token（服务端没回 usage 时为 0）。供渠道统计用。</summary>
        public long LastTokenUsage { get; protected set; }

        // ───────────────────────── 路由模式 ─────────────────────────
        //
        // RoutedChatCore 是唯一对外的 core，按请求把活儿派给某个类型的"工作 core"。
        // 工作 core 只负责协议，历史 / 记录 / 技能 / 溢出 / 向量这些服务一律借宿主的：
        // 它们各自持有数据库连接，并且会注册进 ActionProcessor，同时存在两份会互相覆盖。

        /// <summary>路由模式下的宿主；独立使用时为 null。</summary>
        protected ChatCoreBase? Host { get; }

        /// <summary>本工作 core 服务的那个渠道（路由模式下由宿主设置）。</summary>
        internal Setting.ChannelNodeBase? PinnedChannel { get; set; }

        /// <summary>
        /// 失败转移的第二次及之后的尝试：同一轮对话已经记过一次"轮次"了，
        /// 重试不能再把记录权重多扣一遍。
        /// </summary>
        internal bool SuppressTurnBookkeeping { get; set; }

        /// <summary>
        /// 渠道测试时打开：失败信息给出真实原因（状态码、服务端报错），
        /// 而不是面向桌宠对话的那句"总结失败，请稍后再试"。
        /// </summary>
        internal bool DetailedErrors { get; set; }

        protected bool ShowDetailedErrors => DetailedErrors || Utils.System.ErrorMessageHelper.IsDebugMode(Settings);

        /// <summary>
        /// 一次性调用（识图）打开：这个 core 不读也不写主上下文。
        /// 必须是每个 core 自己的开关，不能临时改 Settings.KeepContext：那是全局设置，主聊天同时在跑
        /// 会跟着丢上下文、不写历史；赶上保存会落盘；并发时 A 存 true、B 存 false，最后还原成 false，
        /// 用户的设置就被永久改掉了。
        /// </summary>
        internal bool IgnoreContext { get; set; }

        protected bool KeepContextEnabled => !IgnoreContext && (Settings?.KeepContext ?? true);

        /// <summary>工作 core 专用：共享宿主的全部服务，不新建、不注册。</summary>
        protected ChatCoreBase(ChatCoreBase host) : this()
        {
            Host = host;
            Settings = host.Settings;
            MainWindow = host.MainWindow;
            ActionProcessor = host.ActionProcessor;
            HistoryManager = host.HistoryManager;
            RecordManager = host.RecordManager;
            SkillManager = host.SkillManager;
            OverflowManager = host.OverflowManager;
            EmbeddingService = host.EmbeddingService;
            SystemMessageProvider = host.SystemMessageProvider;
            ContextFilter = host.ContextFilter;
        }

        /// <summary>
        /// 宿主在每次派活前调用：换上这一次的回调，清掉上一次的结果。
        /// 回复 / 流式片段原样转给宿主（宿主那边已经挂好了中断拦截和远端会话捕获），
        /// 错误先交给宿主暂存 —— 还有下一个渠道可试时不该让用户看到这次的报错。
        /// </summary>
        internal void BeginRoutedCall(ChatCoreBase host, Action<string> onResponse, Action<string> onChunk, Action<string> onFailure)
        {
            ResponseHandler = onResponse;
            StreamingChunkHandler = onChunk;
            FailureHandler = onFailure;
            ForceStreaming = host.ForceStreaming;
            LastCallFailed = false;
            QuotaBlocked = false;
            LastTokenUsage = 0;
            OnBeforeRoutedCall();
        }

        /// <summary>派活前的钩子：需要从渠道节点同步参数的工作 core 在这里做。</summary>
        internal virtual void OnBeforeRoutedCall() { }

        /// <summary>宿主转发回复用（宿主访问不到别的实例上的 protected 成员）。</summary>
        internal void ForwardResponse(string text) => ResponseHandler?.Invoke(text);
        internal void ForwardChunk(string text) => StreamingChunkHandler?.Invoke(text);
        internal void ForwardFailure(string text) => ReportFailure(text);

        // 简单问答一次提交。旧式压缩需要在每条消息前判定阈值，工具轨迹、图片仍按原顺序保存。
        private protected async Task PersistTurnAsync(Message? user, string reply, Core.Tools.NativeToolLoopResult? loop = null,
            bool allowSummarization = true)
        {
            if (!KeepContextEnabled) return;
            Message Assistant() => new() { Role = "assistant", Content = PrepareAssistantHistoryContent(reply) };
            if (user is not null && !user.HasImage && (!allowSummarization || !HistoryManager.CompressionEnabled) && loop?.Transcript.Count is null or 0)
            {
                HistoryManager.AddTextTurn(user, Assistant());
            }
            else
            {
                if (user is not null) await HistoryManager.AddMessage(user);
                await PersistToolCallTraceAsync(loop);
                await HistoryManager.AddMessage(Assistant());
            }
            SaveHistory();
            if (allowSummarization) TriggerOverflowCheckAfterSuccess();
        }

        /// <summary>
        /// 把原生工具循环里发生的调用与结果补进历史 —— 已还原成标记协议，
        /// 和标记模式产出的历史完全同形。
        ///
        /// 不含模型最终的自然语言回复：那条由各 provider 原有的落库代码负责，
        /// 所以本方法要在"写入用户消息之后、写入最终 assistant 之前"调用。
        /// 没发生工具调用时是空操作。
        /// </summary>
        protected async Task PersistToolCallTraceAsync(Core.Tools.NativeToolLoopResult? loop)
        {
            if (loop is null || loop.Transcript.Count == 0) return;
            if (!KeepContextEnabled) return;

            var stripThinking = !(Settings?.RecordThinkingInContext ?? true);
            foreach (var entry in loop.Transcript)
            {
                var content = entry.Content;
                if (stripThinking && entry.Role != "user")
                    content = Utils.Common.ReasoningFilter.Strip(content);

                await HistoryManager.AddMessage(new Message
                {
                    Role = entry.Role,
                    Content = content,
                    // 结果消息标成 Plugin，和 ResultAggregator 回灌的那条同类
                    MessageType = entry.Role == "user" ? "Plugin" : null
                });
            }
        }

        /// <summary>
        /// 上报一次失败：置位标志，错误文本送错误通道（SetErrorHandler）。
        /// 各 provider 的失败分支一律走这里，禁止直接 ResponseHandler?.Invoke(错误文本)。
        /// </summary>
        protected void ReportFailure(string message)
        {
            LastCallFailed = true;

            // 错误文本绝不能混进 ResponseHandler：那条管线的终点是 say→TTS，
            // 曾经把 2302 字符的网络异常堆栈整段朗读了出来。没人挂错误通道时
            // （识图的临时 core 等场景）退回 ResponseHandler，维持原有行为。
            if (FailureHandler is not null)
                FailureHandler.Invoke(message);
            else
                ResponseHandler?.Invoke(message);
        }

        internal bool QuotaBlocked { get; set; }

        // 路由宿主只提示一次。自动灌入和没有错误通道的临时识图 core 不向回复、语音或历史注入提示。
        internal string ReportFreeQuotaExhausted()
        {
            QuotaBlocked = LastCallFailed = true;
            LastTokenUsage = 0;
            if (Host is null && !ChatDispatcher.IsAutomatic)
                FailureHandler?.Invoke(FreeChatQuota.Message(Settings?.Language));
            return "";
        }

        /// <summary>
        /// 发送带图像的多模态消息。单图是多图的特例，统一走 ChatWithImages，
        /// 各 provider 只需实现后者。
        /// </summary>
        public Task<string> ChatWithImage(string prompt, byte[] imageData)
            => ChatWithImages(prompt, new[] { imageData });

        /// <summary>
        /// 发送带多张图像的多模态消息（默认实现：不支持）
        /// </summary>
        public virtual Task<string> ChatWithImages(string prompt, IReadOnlyList<byte[]> images)
        {
            Logger.Log($"{Name} 不支持多模态消息");
            ReportFailure("当前模型不支持图像输入");
            return Task.FromResult("");
        }

        /// <summary>
        /// 构造 OpenAI 兼容格式的多模态 content 数组：一段文本 + N 张图。
        /// 五个 provider 里有四个用的是同一套结构，抽出来避免各写各的。
        /// </summary>
        /// <summary>
        /// OpenAI Responses API 的多模态 content：部件类型叫 input_text / input_image，
        /// 且 image_url 是字符串而不是 {url} 对象。拿 Chat Completions 的格式发过去会被 400。
        /// </summary>
        protected internal static object[] BuildResponsesMultimodalContent(string prompt, IReadOnlyList<byte[]> images)
        {
            var parts = new List<object> { new { type = "input_text", text = prompt } };
            foreach (var image in images)
            {
                if (image is null || image.Length == 0) continue;
                parts.Add(new
                {
                    type = "input_image",
                    image_url = $"data:image/png;base64,{Convert.ToBase64String(image)}"
                });
            }
            return parts.ToArray();
        }

        protected internal static object[] BuildMultimodalContent(string prompt, IReadOnlyList<byte[]> images)
        {
            var parts = new List<object> { new { type = "text", text = prompt } };

            foreach (var image in images)
            {
                if (image is null || image.Length == 0) continue;

                parts.Add(new
                {
                    type = "image_url",
                    image_url = new { url = $"data:image/png;base64,{Convert.ToBase64String(image)}" }
                });
            }

            return parts.ToArray();
        }

        /// <summary>
        /// 多图日志用的尺寸摘要
        /// </summary>
        protected static string DescribeImages(IReadOnlyList<byte[]> images)
            => $"{images.Count} 张，共 {images.Sum(i => i?.Length ?? 0)} bytes";

        /// <summary>
        /// 本轮请求要发往的节点是否开启了原生工具调用。各 Provider 在选定节点之后、
        /// 构建历史之前设置；null 表示还没定（回退到按 provider 的粗略判断）。
        ///
        /// 节点混搭是有意的兼容配置，所以"要不要写那句优先用工具"必须跟着**这一轮**
        /// 的节点走，不能按 provider 一刀切 —— 详见 SystemMessageProvider.GetSystemMessage。
        /// </summary>
        protected bool? CurrentNodeToolsEnabled { get; set; }

        // 本轮提示词和请求体共用一份工具声明，重试/切换节点时重新读取。
        private protected Core.Tools.NativeToolSession? PrepareToolSession(bool enabled)
        {
            var session = Core.Tools.NativeToolSession.TryCreate(Settings, enabled);
            CurrentNodeToolsEnabled = session is not null;
            return session;
        }

        protected string GetSystemMessage()
        {
            return SystemMessageProvider.GetSystemMessage(CurrentNodeToolsEnabled);
        }

        /// <summary>
        /// 强制本 ChatCore 用流式发请求，忽略节点上的 EnableStreaming。
        ///
        /// EnableStreaming 的语义是"气泡要不要逐字显示"，那是给用户看的偏好；但它同时
        /// 决定了网络协议形态，于是像前置识图这种"只要整段结果、根本不回显"的内部调用
        /// 也被拖着走非流式。非流式请求在整段生成完之前不返回任何字节，任何按"等响应头"
        /// 设超时的中间层都会把它误杀（我们自己的网关就踩过：见 standalone/proxy 的注释），
        /// 表现为"开流式正常、关流式必挂"。
        ///
        /// 这些内部调用把它设为 true，即可与用户的显示偏好解耦、不再受中间层超时摆布。
        /// </summary>
        public bool ForceStreaming { get; set; }

        /// <summary>
        /// 本次请求最终是否走流式：节点开了、或调用方强制要求。
        /// </summary>
        protected bool UseStreaming(bool nodeEnableStreaming)
            => ForceStreaming || nodeEnableStreaming;

        /// <summary>
        /// 用户中断时追加到助手消息末尾的标记。
        ///
        /// 被中断的那半句仍然入库，且带上这个标记 —— 模型下一轮能看到自己"说到哪被打断了"，
        /// 从而接着说、换个说法或者干脆别再提。双语是因为角色语言由用户配置，不能假定中文。
        /// </summary>
        protected const string InterruptedMarker =
            "\n[System: Interrupted by user — the rest of this reply was never delivered. 用户中断了本次回复，后续内容未送出。]";

        /// <summary>去掉首尾修饰后的标记特征串，用于判重</summary>
        internal const string InterruptedMarkerTag = "Interrupted by user";

        /// <summary>
        /// 本轮回复是否已经写进历史。中断发生在写库之后（气泡/语音还在播）时，
        /// 补标记要走 <see cref="MarkLastResponseInterrupted"/> 改写已落库的那条。
        /// </summary>
        private bool _responseSavedThisTurn;

        /// <summary>
        /// 本轮被中断时给回复补上中断标记，否则原样返回。
        /// 各 Provider 在存助手消息时调用，因此这里同时充当"本轮回复已入库"的标记点。
        /// </summary>
        protected string AppendInterruptMarker(string message)
        {
            // 中断是对宿主调的 MarkLastResponseInterrupted，标记位必须记在宿主身上
            (Host ?? this)._responseSavedThisTurn = true;

            if (!Utils.Common.InterruptManager.IsInterrupted)
                return message;

            Logger.Log($"{Name}: 本轮被中断，回复入库时已带上中断标记");
            return string.IsNullOrWhiteSpace(message)
                ? InterruptedMarker.TrimStart('\n')
                : message + InterruptedMarker;
        }

        /// <summary>
        /// 助手回复**入库前**的统一加工：按 <see cref="Setting.RecordThinkingInContext"/> 决定是否
        /// 剥掉思考块（&lt;think&gt;…&lt;/think&gt; 等），再补上（可能的）中断标记。
        ///
        /// 所有 Provider 存 assistant 消息都必须走这里，不要直接调 <see cref="AppendInterruptMarker"/>。
        /// 气泡/语音那一层的思考剥离在 SmartMessageProcessor 里，与本方法互不影响。
        /// </summary>
        protected string PrepareAssistantHistoryContent(string message)
        {
            if (!(Settings?.RecordThinkingInContext ?? true))
                message = Utils.Common.ReasoningFilter.Strip(message);
            return AppendInterruptMarker(message);
        }

        /// <summary>
        /// 给历史中本轮那条助手回复补上中断标记 —— 用户是在气泡/语音播到一半时按的中断，
        /// 那时回复早就完整入库了，模型下一轮必须知道这段话其实没说完。
        ///
        /// 本轮回复还没入库时什么都不做：保存时 <see cref="AppendInterruptMarker"/> 会带上标记。
        /// </summary>
        public void MarkLastResponseInterrupted()
        {
            try
            {
                if (!_responseSavedThisTurn)
                {
                    Logger.Log($"{Name}: 本轮回复尚未入库，中断标记留给保存流程追加");
                    return;
                }

                var history = HistoryManager.GetHistory();
                if (history.Count == 0)
                    return;

                var last = history[history.Count - 1];
                if (!string.Equals(last.NormalizedRole, "assistant", StringComparison.OrdinalIgnoreCase))
                    return;

                // 保存流程可能已经加过（流式中途被中断的情况），别加第二遍
                if (last.Content?.Contains(InterruptedMarkerTag) == true)
                    return;

                if (HistoryManager.AppendToLastMessage(InterruptedMarker))
                {
                    _responseSavedThisTurn = false;
                    Logger.Log($"{Name}: 已给上一条回复补上中断标记");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"{Name}: 追加中断标记失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 读取流式响应的一行。
        ///
        /// 中断会取消令牌，底层连接随之断开，直接 ReadLineAsync 会抛异常把调用方冲进 catch，
        /// 已经收到（并且已经念出去）的半截回复就丢了。这里把中断引起的异常吃掉并返回 null，
        /// 让读取循环正常收尾，调用方照常走保存流程，半截回复带着中断标记入库。
        /// </summary>
        protected static Task<string?> ReadStreamLineAsync(System.IO.StreamReader reader) =>
            ChatStream.ReadLineAsync(reader, InterruptManager.Token).AsTask();

        /// <summary>
        /// 组装好的 prompt 达到预算的这个占比时开始裁剪，留出输出 token 的余量。
        /// </summary>
        private const double ContextBudgetTriggerRatio = 0.82;

        /// <summary>
        /// 裁剪循环的次数上限，防御性保护，正常情况下 1-2 轮就能收敛。
        /// </summary>
        private const int MaxBudgetTrimPasses = 8;

        /// <summary>
        /// 当前模型上下文窗口的 token 预算，&lt;= 0 表示不限制。
        /// 各 Provider 可覆盖以按模型给出不同预算。
        /// </summary>
        protected virtual int MaxContextTokens => Settings?.MaxContextTokens ?? 0;

        /// <summary>
        /// 本轮请求发往的端点标识（渠道|主机|模型），用于按节点分别记住探明的上下文上限。
        /// 各 Provider 在选定节点之后、构建历史之前设置；见 <see cref="Utils.Common.ContextLimitGuard"/>。
        /// </summary>
        protected string? ContextLimitKey
        {
            get => _contextLimitKey;
            set
            {
                _contextLimitKey = value;
                // 溢出总结拿的是宿主的 EffectiveContextTokenBudget，宿主得知道这一轮打去了哪
                if (Host is not null) Host._contextLimitKey = value;
            }
        }
        private string? _contextLimitKey;

        /// <summary>
        /// 本轮实际生效的 token 预算：用户配置与"撞出来的"服务端上限取小。
        ///
        /// 用户没填 MaxContextTokens（默认 0 = 不限制）时，探明值就是唯一的约束 ——
        /// 本地推理服务端的 n_ctx 往往只有 4096~8192，不裁必然 400。
        /// </summary>
        /// <summary>
        /// 本轮实际生效的 token 预算，&lt;= 0 表示不限制。对外只读，供
        /// <see cref="Core.Data.Managers.OverflowManager"/> 拿去卡滚动总结的大小 ——
        /// 总结是拼进 system 消息的，而 system 永远不参与裁剪，它涨过头了谁也救不回来。
        /// </summary>
        public int EffectiveContextTokenBudget => ResolveContextBudget();

        private int ResolveContextBudget()
        {
            var configured = MaxContextTokens;
            var learned = Utils.Common.ContextLimitGuard.GetLimit(ContextLimitKey);

            if (learned <= 0) return configured;
            if (configured <= 0) return learned;
            return Math.Min(configured, learned);
        }

        /// <summary>一轮对话里最多因上下文超长重试几次。</summary>
        private const int MaxContextLimitRetries = 3;

        private int _contextRetryCount;
        private string? _contextRetryPrompt;
        private bool _contextLimitLearned;

        /// <summary>
        /// 本轮的 system 前缀（不参与裁剪的那几条）按我们的估算器算出来是多少 token。
        /// </summary>
        private int _lastSystemPrefixEstimate;

        /// <summary>
        /// 上一次的超长是"system 自己就装不下"那种 —— 裁历史救不了，重试也救不了。
        /// 供各 Provider 把给用户看的文案换成可行动的说明，而不是甩一段 JSON。
        /// </summary>
        private bool _contextLimitUnfixable;

        /// <summary>
        /// 检查一次 HTTP 失败是不是"上下文超长"，是就把服务端报回来的窗口大小记下来。
        /// 各 Provider 的错误处理入口统一调用它，所以聊天、识图、总结、工具循环都能学到。
        /// </summary>
        protected void LearnContextLimitFromError(int status, string? rawBody)
        {
            if (!Utils.Common.ContextLimitGuard.IsContextLimitError(status, rawBody))
                return;

            var contextTokens = Utils.Common.ContextLimitGuard.ParseContextTokens(rawBody);
            if (contextTokens <= 0)
            {
                // 只说"太长了"却不给数字的网关：没有可信的裁剪目标，硬猜一个反而可能
                // 把好端端的大窗口节点裁成残废，这里只留一条日志。
                Logger.Log($"{Name}: 服务端报告上下文超长但未给出窗口大小，无法自动裁剪");
                return;
            }

            // 服务端对"我们刚发过去那一坨"的真实计数。有它才能算出我们的估算差了多少倍 ——
            // 只知道 n_ctx=8192 是不够的：我们按自己的尺子量出 5000 就以为没超，照发不误。
            var serverPromptTokens = Utils.Common.ContextLimitGuard.ParsePromptTokens(rawBody);

            // 光 system 前缀就塞不下时，重发多少次都不可能成功 —— 裁剪只能动 system
            // 之后的窗口，而那部分已经空了。这时候继续"收紧预算再来一次"是纯粹的浪费：
            //   * 每次都是一个注定 400 的 HTTP 往返；
            //   * 收紧后的预算会**留到以后**，等用户真的调大了窗口或关掉了插件，
            //     历史反而被一个毫无意义的小预算按着裁。
            // 所以这里直接不学不重试，只把账摆清楚。
            if (_lastSystemPrefixEstimate > 0 && _lastSystemPrefixEstimate >= _lastPromptEstimate * 0.9)
            {
                var ratioNow = Utils.Common.ContextLimitGuard.CalibrationRatio(_lastPromptEstimate, serverPromptTokens);
                Logger.Log($"{Name}: 系统提示词本身约 {(int)(_lastSystemPrefixEstimate * ratioNow)} tokens，" +
                           $"已超过模型上下文窗口 {contextTokens}，裁历史无法解决 —— 不再重试。" +
                           $"请关掉部分插件、缩短角色设定，或把服务端的上下文窗口调大");
                _contextLimitUnfixable = true;
                return;
            }

            if (Utils.Common.ContextLimitGuard.Remember(
                    ContextLimitKey, contextTokens, _lastPromptEstimate, serverPromptTokens))
            {
                _contextLimitLearned = true;
                var effective = Utils.Common.ContextLimitGuard.GetLimit(ContextLimitKey);
                var ratio = Utils.Common.ContextLimitGuard.CalibrationRatio(_lastPromptEstimate, serverPromptTokens);

                Logger.Log($"{Name}: 服务端上下文窗口 {contextTokens} tokens" +
                           (serverPromptTokens > 0
                               ? $"，本次实发 {serverPromptTokens}（我们估的是 {_lastPromptEstimate}，估算系数 ×{ratio:F2}）"
                               : "") +
                           $"，预算按 {effective} 记录并将自动裁剪历史（节点 {ContextLimitKey}）");
            }
            else
            {
                Logger.Log($"{Name}: 上下文已收紧到下限仍然超长，放弃自动重试（节点 {ContextLimitKey}）");
            }
        }

        /// <summary>
        /// 刚学到新的上下文上限、且本轮重试次数还没用完时返回 true —— 调用方据此把
        /// 整个请求重发一遍（重发时历史会按新上限裁剪，见 <see cref="ResolveContextBudget"/>）。
        ///
        /// 计数按 prompt 区分：换了一句话就是新的一轮，重新给满重试次数。
        /// 不用"请求成功时清零"是因为成功路径散在各 Provider 的十几处分支里，漏一处就漏掉清零。
        /// </summary>
        protected bool ShouldRetryAfterContextLimit(string prompt)
        {
            if (!_contextLimitLearned) return false;
            _contextLimitLearned = false;

            if (!string.Equals(prompt, _contextRetryPrompt, StringComparison.Ordinal))
            {
                _contextRetryPrompt = prompt;
                _contextRetryCount = 0;
            }

            if (_contextRetryCount >= MaxContextLimitRetries)
            {
                Logger.Log($"{Name}: 上下文超长重试已达 {MaxContextLimitRetries} 次上限，不再重试");
                return false;
            }

            _contextRetryCount++;
            Logger.Log($"{Name}: 上下文超长，按新上限重新裁剪历史后重发（第 {_contextRetryCount} 次）");
            return true;
        }

        /// <summary>
        /// 统一的 HTTP 错误出口：读一次响应体，顺手学习上下文上限，再翻译成给用户看的文案。
        /// 替代各 Provider 直接调用 ErrorMessageHelper.HandleHttpResponseError —— 那条路
        /// 看不到 ChatCore 实例，学不到东西。
        /// </summary>
        protected async Task<string> HandleHttpErrorAsync(
            global::System.Net.Http.HttpResponseMessage response, string providerName)
        {
            var statusCode = response.StatusCode;
            var rawError = await response.Content.ReadAsStringAsync();

            Logger.Log($"{providerName} API 错误: {(int)statusCode} {statusCode} - {rawError}");
            LearnContextLimitFromError((int)statusCode, rawError);
            OnHttpError((int)statusCode, rawError);

            return DescribeHttpFailure(statusCode, rawError, providerName);
        }

        /// <summary>各 Provider 从错误响应里学自家特有的东西（比如某模型不认某个参数），默认什么都不做。</summary>
        protected virtual void OnHttpError(int status, string? rawBody)
        {
        }

        /// <summary>系统提示词就塞不满窗口时，告诉用户该去动哪里。能在本渠道设置里调窗口的 Provider 覆盖它。</summary>
        protected virtual string ContextWindowAdvice =>
            "请关掉部分插件、缩短角色设定，或把服务端的上下文窗口调大。";

        /// <summary>
        /// 把一次 HTTP 失败翻译成给用户看的文案。
        ///
        /// "上下文装不下"单独成一句：原样甩那段 JSON 出去的话，桌宠会把
        /// <c>{"error":{"code":400,"message":"request (13416 tokens) exceeds...</c>
        /// 整段念出来 —— 用户既听不懂也不知道该动哪里。调试模式仍然附上原文。
        /// </summary>
        protected string DescribeHttpFailure(
            global::System.Net.HttpStatusCode statusCode, string rawError, string providerName)
        {
            var debug = Utils.System.ErrorMessageHelper.IsDebugMode(Settings);

            if (_contextLimitUnfixable)
            {
                _contextLimitUnfixable = false;

                var window = Utils.Common.ContextLimitGuard.ParseContextTokens(rawError);
                var sent = Utils.Common.ContextLimitGuard.ParsePromptTokens(rawError);

                var message = "上下文装不下了：系统提示词本身就超过了模型的上下文窗口" +
                              (window > 0 ? $"（{sent} / {window} tokens）" : "") +
                              "。删聊天记录没用，" + ContextWindowAdvice;

                return debug ? $"{message}\n[{(int)statusCode} {statusCode}] {rawError}" : message;
            }

            return debug
                ? $"{providerName} API 错误 [{(int)statusCode} {statusCode}]: {rawError}"
                : Utils.System.ErrorMessageHelper.GetFriendlyHttpError(statusCode, rawError, Settings);
        }

        /// <summary>
        /// 单次请求 messages 数组的条数上限，&lt;= 0 表示不限制。
        /// 部分 API（如 Free 通道）限制的是条数而非 token
        /// （"Too many messages (1255), max 1000 allowed"）。
        /// 各 Provider 可覆盖。
        /// </summary>
        protected virtual int MaxContextMessages => Settings?.MaxContextMessages ?? 0;

        /// <summary>
        /// 返回 <paramref name="start"/> 及其之后第一条 user 消息的下标。
        /// 找不到时返回 messages.Count。
        /// </summary>
        private static int FindRoundStart(IReadOnlyList<Message> messages, int start)
        {
            for (int i = Math.Max(0, start); i < messages.Count; i++)
            {
                if (string.Equals(messages[i].NormalizedRole, "user", StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return messages.Count;
        }

        /// <summary>
        /// 前导 system 消息的数量。这段前缀在裁剪时永不丢弃。
        /// </summary>
        private static int CountLeadingSystemMessages(IReadOnlyList<Message> messages)
        {
            int i = 0;
            while (i < messages.Count && string.Equals(messages[i].NormalizedRole, "system", StringComparison.OrdinalIgnoreCase))
                i++;
            return i;
        }

        /// <summary>
        /// 组装好的 prompt 的最后一道防线：先保证 messages 条数不超过
        /// <see cref="MaxContextMessages"/>，再保证 token 数不超过 <see cref="MaxContextTokens"/>。
        ///
        /// 独立于溢出总结机制 —— 即便 OverflowManager 初始化失败或总结一直失败导致
        /// 检查点不推进（窗口退化为全量历史），也能保证发出去的 prompt 收敛。
        /// 存储的历史不受影响。
        /// </summary>
        protected List<Message> EnforceContextBudget(List<Message> history)
        {
            if (history is null || history.Count == 0)
                return history;

            // 裁剪和服务端窗口校准使用同一次计数。未知预算时仍需记录估算值。
            return EnforceTokenBudget(EnforceMessageCountLimit(history));
        }

        /// <summary>本轮组装好的 prompt 按我们自己的估算器算出来是多少 token。</summary>
        private int _lastPromptEstimate;

        /// <summary>
        /// 把 messages 条数压到 <see cref="MaxContextMessages"/> 以内：保留 system 前缀和
        /// 最新的若干条，再把窗口对齐到轮边界。
        /// </summary>
        private List<Message> EnforceMessageCountLimit(List<Message> history)
        {
            var max = MaxContextMessages;
            if (max <= 0 || history.Count <= max)
                return history;

            var systemCount = CountLeadingSystemMessages(history);

            // system 前缀本身就撑满配额时无解，至少给窗口留一条消息（当前这轮提问）
            var keep = Math.Max(1, max - systemCount);
            var start = FindRoundStart(history, history.Count - keep);
            var result = CopyWindow(history, systemCount, start);
            Logger.Log($"EnforceContextBudget: messages 条数 {history.Count} 超出上限 {max}，" +
                       $"已裁剪至 {result.Count} 条（system 前缀 {systemCount} 条）");
            return result;
        }

        private static List<Message> CopyWindow(List<Message> history, int systemCount, int start)
        {
            if (start == systemCount) return history;
            var result = new List<Message>(systemCount + history.Count - start + 1);
            for (int i = 0; i < systemCount; i++) result.Add(history[i]);
            for (int i = start; i < history.Count; i++) result.Add(history[i]);
            return result;
        }

        // 每次丢弃最旧的一半，再对齐到 user。只保存最多 8 个候选切点及其后缀计数，
        // 无需为每轮重建列表、重新格式化历史，或租用与全量历史等长的数组。
        private List<Message> EnforceTokenBudget(List<Message> history)
        {
            var budget = ResolveContextBudget();
            var systemCount = CountLeadingSystemMessages(history);
            int systemTokens = 0;
            for (int i = 0; i < systemCount; i++)
                systemTokens += TokenCounter.EstimateMessageTokenCount(history[i]);

            int start = systemCount, cuts = 0;
            Span<int> starts = stackalloc int[MaxBudgetTrimPasses];
            if (budget > 0)
            {
                while (cuts < starts.Length && start < history.Count)
                {
                    int size = history.Count - start;
                    if (size == 1 && FindRoundStart(history, start) == start) break;
                    start = FindRoundStart(history, start + Math.Max(1, size / 2));
                    starts[cuts++] = start;
                }
            }

            int tokens = systemTokens, end = history.Count;
            Span<int> suffix = stackalloc int[MaxBudgetTrimPasses];
            for (int cut = cuts - 1; cut >= -1; cut--)
            {
                start = cut < 0 ? systemCount : starts[cut];
                for (int i = start; i < end; i++)
                    tokens += TokenCounter.EstimateMessageTokenCount(history[i]);
                if (cut >= 0) suffix[cut] = tokens;
                end = start;
            }

            int limit = (int)(budget * ContextBudgetTriggerRatio), tokensBefore = tokens;
            for (int i = 0; i < cuts && tokens > limit; i++)
            {
                start = starts[i];
                tokens = suffix[i];
            }
            _lastPromptEstimate = tokens;
            _lastSystemPrefixEstimate = systemTokens;
            if (budget <= 0 || tokensBefore <= limit) return history;

            var result = CopyWindow(history, systemCount, start);
            if (ReferenceEquals(result, history))
                Logger.Log($"EnforceContextBudget: prompt {tokensBefore} tokens 超出触发线 {limit}，但窗口已无可裁剪的消息。" +
                           DescribeBudgetPressure(result.Count, systemCount, systemTokens, tokens - systemTokens));
            else if (tokens > limit)
                Logger.Log($"EnforceContextBudget: 裁剪 {history.Count}→{result.Count} 条消息后仍超标 " +
                           $"（{tokensBefore}→{tokens} tokens，触发线 {limit}）。" +
                           DescribeBudgetPressure(result.Count, systemCount, systemTokens, tokens - systemTokens));
            else
                Logger.Log($"EnforceContextBudget: prompt 超出预算，已裁剪 {history.Count}→{result.Count} 条消息，" +
                           $"{tokensBefore}→{tokens} tokens（预算 {budget}，触发线 {limit}）");
            return result;
        }

        /// <summary>
        /// 滚动总结在 prompt 里允许占的比例。剩下的留给 system 本体和近期消息。
        /// </summary>
        private const double SummaryPromptShare = 0.15;

        /// <summary>
        /// 把要拼进 system 的滚动总结卡进预算。
        ///
        /// 为什么非卡不可：总结是**拼进 system 消息**的，而 <see cref="EnforceTokenBudget"/>
        /// 永远不动 system 前缀 —— 一份在"还不知道上限"时生成的陈年总结可以把整个
        /// 8192 窗口占满，之后不管裁掉多少条历史，请求都还是超长。
        ///
        /// 预算未知（既没配也没撞出来）时原样返回：没有可信的裁剪目标，砍了纯属白丢信息。
        /// </summary>
        private string ClampSummaryForPrompt(string summary)
        {
            var budget = ResolveContextBudget();
            if (budget <= 0) return summary;

            var allowed = Math.Max(256, (int)(budget * SummaryPromptShare));
            var tokens = TokenCounter.EstimateTokenCount(summary);
            if (tokens <= allowed) return summary;

            // 保留末尾：滚动总结越靠后越新，新的对当前对话更有用
            var keepRatio = (double)allowed / tokens;
            var keepChars = Math.Max(1, (int)(summary.Length * keepRatio * 0.95));
            var clamped = "[...早期总结已省略...]\n" + summary.Substring(summary.Length - keepChars);

            Logger.Log($"{Name}: 滚动总结 {tokens} tokens 超出 prompt 内配额 {allowed}，已截断");
            return clamped;
        }

        /// <summary>
        /// 裁不动了的时候把账算清楚：到底是 system 太大还是历史太长。
        ///
        /// 这条日志是给人看的。裁剪只能动 system 之后的窗口，所以当 system 本身
        /// （角色设定 + 样貌 + 插件/工具说明 + 技能 + 滚动总结）就把预算吃满时，
        /// 再怎么删历史都没用 —— 用户需要知道该去关插件、缩短角色设定，还是调大服务端的窗口。
        /// </summary>
        private static string DescribeBudgetPressure(int count, int systemCount, int systemTokens, int windowTokens)
        {
            var hint = systemTokens > windowTokens
                ? "系统提示词本身就占了大头（角色设定/插件说明/工具定义/滚动总结），删历史救不了；" +
                  "可以关掉部分插件、缩短角色设定，或把服务端的上下文窗口调大"
                : "历史仍然偏长，若持续出现可调大服务端的上下文窗口";

            return $"构成：system {systemTokens} tokens（{systemCount} 条，不参与裁剪）+ " +
                   $"窗口 {windowTokens} tokens（{count - systemCount} 条）。{hint}";
        }

        /// <summary>
        /// 创建用户消息，自动设置时间戳和状态信息
        /// </summary>
        /// <param name="content">消息内容</param>
        /// <param name="messageType">消息类型：User（默认）、System、Plugin</param>
        protected Message CreateUserMessage(string content, string messageType = "User")
        {
            if (string.IsNullOrEmpty(content))
                return null;

            // 新一次请求开始（多模态路径是在存档前才建用户消息，此时紧跟着就会置回 true）。
            // 与 AppendInterruptMarker 一样记在宿主身上：中断时被问的是宿主。
            (Host ?? this)._responseSavedThisTurn = false;

            if (messageType == "User" && SystemMessageProvider is not null)
            {
                var emphasis = SystemMessageProvider.GetEmphasis();
                if (!string.IsNullOrEmpty(emphasis))
                    content = content + $"[System: {emphasis}]";
            }

            var message = new Message { Role = "user", Content = content, MessageType = messageType };

            // 格式纠正贴在本轮输入的末尾 —— 离输出位置最近，长对话里也压得住。
            // 只随这次请求发出、不入库：历史里的错误回复发送时会被改写成规范写法
            // （见 ReplyFormatInspector），要是纠正也存进记录，模型就会读到
            // "你上次没用标记"而上次那条明明是规范的，自己又造出一处矛盾。
            message.RequestNote = Core.Services.FormatComplianceTracker.CurrentReminder(Settings?.PromptLanguage);

            // 如果允许获取当前时间，设置Unix时间戳
            if (Settings?.EnableTime == true)
            {
                message.UnixTime = DateTimeOffset.Now.ToUnixTimeSeconds();
            }

            // 如果启用了减少输入token消耗，设置状态信息字段
            if (Settings?.ReduceInputTokenUsage == true && SystemMessageProvider is not null)
            {
                var statusString = SystemMessageProvider.GetStatusString();
                if (!string.IsNullOrEmpty(statusString))
                {
                    message.StatusInfo = statusString;
                }
            }

            return message;
        }

        /// <summary>
        /// Called at the start of each conversation turn to handle record weight decrement
        /// </summary>
        protected void OnConversationTurn()
        {
            if (SuppressTurnBookkeeping)
                return;

            try
            {
                if (RecordManager is not null && Settings?.Records?.AutoDecrementWeights == true)
                {
                    RecordManager.OnConversationTurn();
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Error in OnConversationTurn: {ex.Message}");
            }
        }

        /// <summary>
        /// Inject important records and skills into message history before sending to LLM
        /// </summary>
        protected List<Message> InjectRecordsIntoHistory(List<Message> history)
        {
            try
            {
                // Inject records if enabled
                if (RecordManager is not null && Settings?.Records?.EnableRecords == true)
                {
                    history = RecordManager.InjectRecordsIntoHistory(history);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Error injecting records into history: {ex.Message}");
            }

            try
            {
                // Inject skills context if SkillManager is available
                if (SkillManager is not null)
                {
                    history = SkillManager.InjectSkillsIntoHistory(history);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Error injecting skills into history: {ex.Message}");
            }

            // 各 Provider 在追加当前用户消息后才调用本方法，因此这里是唯一能看到
            // 完整 prompt 的位置。裁剪是单调的，与 GetCoreHistoryCommonAsync 中的
            // 那次调用重复执行也无副作用。
            return EnforceContextBudget(history);
        }

        protected ChatCoreBase(Setting? settings, IMainWindow? mainWindow, ActionProcessor? actionProcessor)
            : this()
        {
            Settings = settings;
            MainWindow = mainWindow;
            ActionProcessor = actionProcessor;
            HistoryManager = new HistoryManager(settings, Name, this);
            SystemMessageProvider = new SystemMessageProvider(settings, mainWindow, actionProcessor);
            ContextFilter = new ContextFilter();
            HistoryManager.SetSystemMessageProvider(SystemMessageProvider);

            // Initialize RecordManager
            try
            {
                RecordManager = new RecordManager(settings, Name);
                Logger.Log($"RecordManager initialized for {Name}");

                // Register RecordManager with ActionProcessor
                if (actionProcessor is not null)
                {
                    actionProcessor.SetRecordManager(RecordManager);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Failed to initialize RecordManager: {ex.Message}");
                RecordManager = null;
            }

            // Initialize SkillManager
            try
            {
                SkillManager = new SkillManager(Name);
                Logger.Log($"SkillManager initialized for {Name}");

                // Register SkillManager with ActionProcessor
                if (actionProcessor is not null)
                {
                    actionProcessor.SetSkillManager(SkillManager);
                }

                // Register SkillManager with SystemMessageProvider
                if (SystemMessageProvider is not null)
                {
                    SystemMessageProvider.SkillManager = SkillManager;
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Failed to initialize SkillManager: {ex.Message}");
                SkillManager = null;
            }

            // Initialize OverflowManager (always created; activates only in Overflow mode)
            try
            {
                OverflowManager = new OverflowManager(settings, Name, this, RecordManager);
                HistoryManager.SetOverflowManager(OverflowManager);
                Logger.Log($"OverflowManager initialized for {Name} (active={settings?.OverflowMode == Setting.ContextOverflowMode.Overflow})");
            }
            catch (Exception ex)
            {
                Logger.Log($"Failed to initialize OverflowManager: {ex.Message}");
                OverflowManager = null;
            }

            // Initialize MemoryRetrievalService (always created; activates only when enabled)
            try
            {
                EmbeddingService = CreateEmbeddingService(settings);

                // 溢出总结落库前的语义去重也用它；没启用向量检索时为 null，只做字面去重
                if (OverflowManager is not null)
                    OverflowManager.EmbeddingService = EmbeddingService;

                var retrievalService = new MemoryRetrievalService(
                    settings, this, HistoryManager, OverflowManager, RecordManager,
                    EmbeddingService);

                // Register MemoryRetrievalService with ActionProcessor for the retrieval tool handler
                if (actionProcessor is not null)
                {
                    actionProcessor.SetMemoryRetrievalService(retrievalService);
                }

                Logger.Log($"MemoryRetrievalService initialized for {Name} (active={settings?.EnableExpertMemoryRetrieval == true})");
            }
            catch (Exception ex)
            {
                Logger.Log($"Failed to initialize MemoryRetrievalService: {ex.Message}");
            }
        }

        /// <summary>
        /// 构造向量检索后端。未启用、来源不可用、或构造失败时返回 null ——
        /// 检索会退化成 BM25 + 覆盖率两路，功能不受影响。
        ///
        /// 两种来源：
        ///   Free   —— 读云端下发的 embedding 配置（服务端未提供时优雅返回 null）
        ///   Custom —— 用户自配端点，协议由 config.Protocol 决定
        /// </summary>
        private EmbeddingService? CreateEmbeddingService(Setting? settings)
        {
            var config = settings?.Embedding;
            if (config is null || !config.Enable)
                return null;

            try
            {
                var provider = config.Source == Setting.EmbeddingSourceMode.Free
                    ? CreateFreeEmbeddingProvider(config)
                    : CreateCustomEmbeddingProvider(config);

                if (provider is null)
                    return null;

                var store = new EmbeddingStore(HistoryManager.GetDatabasePath());

                Logger.Log($"EmbeddingService initialized for {Name} (source={config.Source}, model={provider.ModelKey})");
                return new EmbeddingService(
                    provider, store,
                    maxBatchSize: config.MaxBatchSize,
                    maxBackfillPerRound: config.MaxBackfillPerRound,
                    timeoutSeconds: config.TimeoutSeconds);
            }
            catch (Exception ex)
            {
                // 这里失败会静默关掉整条向量检索路径，只记 Message 的话
                // NullReferenceException 就只剩一句"未将对象引用设置到对象的实例"，根本没法定位。
                // 带上类型和堆栈，代价只是日志长一点。
                Logger.Log($"Failed to initialize EmbeddingService: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
                return null;
            }
        }

        private HttpClient NewEmbeddingHttpClient(int timeoutSeconds)
            => Utils.Network.HttpHandlerPool.CreateForProxy(
                GetProxy(),
                TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));

        private IEmbeddingProvider? CreateCustomEmbeddingProvider(Setting.EmbeddingSetting config)
        {
            if (string.IsNullOrWhiteSpace(config.Url))
            {
                Logger.Log("EmbeddingService: 自定义来源缺少端点地址，向量检索未启用");
                return null;
            }

            return EmbeddingProviderFactory.Create(
                config.Protocol,
                NewEmbeddingHttpClient(config.TimeoutSeconds),
                config.Url, config.ApiKey, config.Model);
        }

        /// <summary>
        /// 构造 Free embedding provider。地址/密钥/模型全部来自云端下发的
        /// <c>Free_Embedding_Config.json</c>（由 VPetLLM_Web 管理，可随时更新而无需重编客户端）——
        /// 绝不在客户端硬编码端点。服务端尚未下发该配置时返回 null，向量路优雅缺席。
        ///
        /// 鉴权靠私有通讯载荷（<see cref="Utils.Common.SecureCommunicationBridge"/>，与 Free ASR/TTS 一致）：
        /// embedding 请求体无 prompt 指纹，走不通 Chat 的关键词鉴权，只能签名。
        /// 协议默认 OpenAI 兼容，可由配置里可选的 Protocol 字段覆盖。
        /// </summary>
        private IEmbeddingProvider? CreateFreeEmbeddingProvider(Setting.EmbeddingSetting config)
        {
            var cloud = Utils.Data.FreeConfigManager.GetEmbeddingConfig();
            if (cloud is null)
            {
                Logger.Log("EmbeddingService: Free embedding 配置暂未下发，向量检索未启用（可切换到自定义端点）");
                return null;
            }

            var url = Utils.Data.FreeConfigManager.DecodeConfigValue(cloud["API_URL"]?.ToString());
            var key = Utils.Data.FreeConfigManager.DecodeConfigValue(cloud["API_KEY"]?.ToString());
            var model = cloud["Model"]?.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(model))
            {
                Logger.Log("EmbeddingService: Free embedding 配置字段不完整，向量检索未启用");
                return null;
            }

            var protocol = Setting.EmbeddingProtocol.OpenAI;
            if (cloud["Protocol"]?.ToString() is string p &&
                Enum.TryParse<Setting.EmbeddingProtocol>(p, ignoreCase: true, out var parsed))
                protocol = parsed;

            // 每请求由私有 DLL 自行获取本机身份并挂载签名头（Free ASR/TTS 共用）。
            // 目前仅 OpenAI 兼容协议接签名钩子；Free 端点即 OpenAI 兼容。
            if (protocol == Setting.EmbeddingProtocol.OpenAI)
            {
                return new OpenAiCompatibleEmbeddingProvider(
					NewEmbeddingHttpClient(config.TimeoutSeconds),
					url, string.IsNullOrEmpty(key) ? null : key, model, useSecureTransport: true);
            }

            return EmbeddingProviderFactory.Create(
                protocol,
				NewEmbeddingHttpClient(config.TimeoutSeconds),
                url, string.IsNullOrEmpty(key) ? null : key, model);
        }

        /// <summary>
        /// Result of GetCoreHistoryCommonAsync.
        /// </summary>
        protected class CoreHistoryResult
        {
            public List<Message> History { get; set; } = new();
            /// <summary>
            /// Snapshot of full history for later overflow check. Set only in Overflow mode.
            /// Consumer (Provider) should call OverflowManager after successful API round.
            /// </summary>
            public List<Message>? OverflowCheckHistory { get; set; }
            public int OverflowCheckSnapshotCount { get; set; }
        }

        /// <summary>
        /// 从 CoreHistoryResult 中捕获溢出检查数据，供 API 成功后触发。
        /// 各 Provider 在 GetCoreHistoryAsync 中调用此方法代替直接返回 result.History。
        /// </summary>
        protected List<Message> CaptureOverflowCheckData(CoreHistoryResult result)
        {
            _pendingOverflowHistory = result.OverflowCheckHistory;
            _pendingOverflowSnapshotCount = result.OverflowCheckSnapshotCount;
            return result.History;
        }

        /// <summary>
        /// 在 API 调用成功且历史已保存后触发溢出检查。
        /// 替代旧的火抛方式（在 GetCoreHistoryCommonAsync 中 fire-and-forget），
        /// 确保只在 Chat 请求真正成功时才触发，避免失败重试时重复浪费。
        /// </summary>
        protected void TriggerOverflowCheckAfterSuccess()
        {
            if (OverflowManager is not null && _pendingOverflowHistory is not null)
            {
                OverflowManager.TriggerCheck(_pendingOverflowHistory, _pendingOverflowSnapshotCount);
                _pendingOverflowHistory = null;
            }
        }

        /// <summary>
        /// Builds the core history list for prompt construction.
        /// In overflow mode, uses summary + sliding window: the rolling summary
        /// covers messages before the overflow checkpoint, and only messages
        /// after the checkpoint are included verbatim.
        /// In compression mode, uses the legacy truncation approach.
        /// </summary>
        /// <param name="injectRecords">Whether to inject important records into the history.</param>
        /// <param name="userQuery">Optional user query for triggering memory retrieval.</param>
        protected async Task<CoreHistoryResult> GetCoreHistoryCommonAsync(bool injectRecords, string? userQuery = null)
        {
            var result = new CoreHistoryResult();

            var systemContent = GetSystemMessage();
            var keepContext = KeepContextEnabled;
            var overflowMode = Settings?.OverflowMode == Setting.ContextOverflowMode.Overflow;

            // 长上下文模式的总结**拼进这条 system**，而不是另起一条。
            //
            // 原来是 history.Add 一条 role=system 放在 index 1。宽松的服务端不在乎，
            // 但严格的 OpenAI 兼容实现（自建 vLLM 就是）要求 system 只能有一条且必须在最前，
            // 多一条直接 400 "System message must be at the beginning." ——
            // 于是只要历史长到产生了总结，那个节点上的对话就再也发不出去。
            // 拼在一起对模型没有区别：两条都是系统级上下文。
            if (keepContext && overflowMode
                && OverflowManager?.LatestSummary is string summary && summary.Length > 0)
            {
            // 落库的总结可能是在"还不知道上限"的时候生成的，早就长过头了。
            // 这里再卡一刀：它拼进 system，而 system 不参与后面的窗口裁剪 ——
            // 让一份陈年总结一直把 8192 的窗口占满，后面裁多少条历史都没用。
            // 说明放在块里：没有它，模型会把这块当成"上一轮自己写到一半的东西"去续写
                systemContent += "\n\n[Previous Conversation Summary]\n"
                    + "(Past records of earlier conversation, oldest first; for the same matter the later entry wins. "
                    + "They are not part of the current turn — do not continue, repeat or append to them.)\n"
                    + $"{ClampSummaryForPrompt(summary)}\n[/Previous Conversation Summary]";
            }

            if (keepContext && OverflowManager is { } overflow && !string.IsNullOrWhiteSpace(userQuery)
                && MemoryMirror.IsConversationQuery(userQuery) && !InterruptManager.IsInterrupted
                && MemoryMirror.GetEnabledPlugin() is { } mirror)
            {
                overflow.BackfillMirror(mirror);
                var recall = await MemoryMirror.RecallAsync(
                    mirror, overflow.MirrorScope, userQuery, systemContent, InterruptManager.Token);
                var budget = ResolveContextBudget();
                if (recall is not null && (budget <= 0 || TokenCounter.EstimateTokenCount(systemContent + recall + userQuery)
                    < budget * ContextBudgetTriggerRatio))
                    systemContent += recall;
            }

            var history = new List<Message>
            {
                new Message { Role = "system", Content = systemContent }
            };

            // 当 KeepContext = true 时才包含历史消息，false 时只使用系统消息
            if (keepContext)
            {
                if (overflowMode)
                {
                    // Overflow mode（总结+滑动窗口）：已总结的消息不再进入 prompt，
                    // 由上面拼进 system 的 [Previous Conversation Summary] 承载其信息
                    var fullHistory = HistoryManager.GetHistory();

                    // 只发送检查点之后的消息（检查点可能因外部编辑超出当前历史，需钳制）
                    var windowStart = Math.Min(OverflowManager?.LastSummarizedIndex ?? 0, fullHistory.Count);

                    // 检查点落在一轮中间时，窗口会以 assistant 消息开头，部分 API（智谱、Gemini）
                    // 会拒绝 system 后紧跟 assistant。前推到下一条 user 消息。
                    var alignedStart = FindRoundStart(fullHistory, windowStart);
                    if (alignedStart < fullHistory.Count)
                        windowStart = alignedStart;

                    history.EnsureCapacity(fullHistory.Count - windowStart + 2);
                    for (int i = Math.Max(0, windowStart); i < fullHistory.Count; i++) history.Add(fullHistory[i]);

                    // GetHistory 已在锁内复制列表。请求在另一份 history 上规范化和裁剪。
                    result.OverflowCheckHistory = fullHistory;
                    result.OverflowCheckSnapshotCount = fullHistory.Count;
                }
                else
                {
                    // Compression/legacy mode: use naive truncation
                    var threshold = Settings?.HistoryCompressionThreshold ?? 20;
                    var window = HistoryManager.GetRecentHistory(threshold);
                    var start = FindRoundStart(window, 0);
                    if (start == window.Count) start = 0;
                    history.EnsureCapacity(window.Count - start + 2);
                    for (int i = start; i < window.Count; i++) history.Add(window[i]);
                }
            }

            // 历史里格式写错的回复换成规范写法再发：模型会照着上下文里自己的先例写，
            // 这是长对话后期格式越跑越偏的主因。只改这份请求副本，聊天记录不动。
            var normalized = Core.Services.ReplyFormatInspector.NormalizeAssistantHistory(history);
            if (normalized > 0)
                Logger.Log($"{Name}: 发送前规范化了 {normalized} 条格式错误的历史回复");

            // Inject important records into history (only when explicitly requested)
            if (injectRecords)
            {
                history = InjectRecordsIntoHistory(history);
            }
            else
            {
                // InjectRecordsIntoHistory 内部已含预算裁剪；未注入时在此补上，
                // 覆盖那些不调用注入方法的 Provider 路径。
                history = EnforceContextBudget(history);
            }

            result.History = history;
            return result;
        }

        /// <summary>
        /// 检查当前模型是否支持视觉
        /// </summary>
        protected bool CheckVisionSupport()
        {
            // 路由模式下看的是这一次实际发往的渠道，而不是某个"当前提供商"
            if (PinnedChannel is not null)
                return PinnedChannel.EnableVision;
            return ContextFilter?.CheckVisionSupport(Settings) ?? false;
        }

        /// <summary>
        /// 根据当前模型的视觉能力过滤消息历史
        /// </summary>
        protected List<Message> FilterMessagesForModel(List<Message> messages)
        {
            if (ContextFilter is null || Settings is null)
            {
                return messages;
            }

            var supportsVision = CheckVisionSupport();
            return ContextFilter.FilterForModel(messages, supportsVision);
        }

        public virtual List<string> GetModels()
        {
            return new List<string>();
        }

        /// <summary>
        /// 清除聊天历史上下文
        /// </summary>
        public virtual void ClearContext()
        {
            HistoryManager.ClearHistory();

            // 顺便丢掉"撞出来的"上下文上限：键里虽然带了 url+model（换模型会自动失效），
            // 但"同一个端点重启后换了更大的 n_ctx"这种情况只能靠这里给用户一个复位入口。
            Utils.Common.ContextLimitGuard.Reset();
        }

        /// <summary>
        /// 获取聊天历史用于编辑
        /// </summary>
        public virtual List<Message> GetHistoryForEditing()
        {
            return HistoryManager.GetHistory();
        }

        public List<Message> GetChatHistory()
        {
            return HistoryManager.GetHistory();
        }

        /// <summary>
        /// 获取当前聊天历史的Token数量估算
        /// </summary>
        public virtual int GetCurrentTokenCount()
        {
            return HistoryManager.GetCurrentTokenCount();
        }

        /// <summary>
        /// 更新聊天历史（用户编辑后）
        /// </summary>
        public virtual void UpdateHistory(List<Message> editedHistory)
        {
            HistoryManager.ReplaceHistory(editedHistory);
            OverflowManager?.NotifyHistoryReplaced(editedHistory.Count);

            // 更新到数据库
            try
            {
                var dbPath = GetDatabasePath();
                using var database = new ChatHistoryDatabase(dbPath);
                database.UpdateHistory(Name, editedHistory);
            }
            catch (Exception ex)
            {
                Logger.Log($"更新历史记录到数据库失败: {ex.Message}");
            }
        }

        private string GetDatabasePath()
        {
            var docPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify);
            var dataPath = Path.Combine(docPath, "VPetLLM", "Chat");
            if (!Directory.Exists(dataPath))
            {
                Directory.CreateDirectory(dataPath);
            }
            return Path.Combine(dataPath, "chat_history.db");
        }


        /// <summary>
        /// 设置聊天历史记录（用于切换提供商时恢复）
        /// </summary>
        public virtual void SetChatHistory(List<Message> history)
        {
            HistoryManager.ReplaceHistory(history);
            OverflowManager?.NotifyHistoryReplaced(history.Count);

            // 更新到数据库
            try
            {
                var dbPath = GetDatabasePath();
                using var database = new ChatHistoryDatabase(dbPath);
                database.UpdateHistory(Name, history);
            }
            catch (Exception ex)
            {
                Logger.Log($"更新历史记录到数据库失败: {ex.Message}");
            }
        }


        public void SaveHistory()
        {
            HistoryManager.SaveHistory();
        }

        public void LoadHistory()
        {
            HistoryManager.LoadHistory();
        }
        public void SetResponseHandler(Action<string> handler)
        {
            ResponseHandler = response =>
            {
                // 用户已中断本轮：所有 Provider 的回调在此统一拦下，
                // 免得每个 Provider 各自判一遍还漏掉分支
                if (Utils.Common.InterruptManager.IsInterrupted)
                    return;

                global::VPetLLM.Core.RemoteChat.RemoteChatSessionContext.CaptureAssistant(response);
                handler?.Invoke(response);
            };
        }

        /// <summary>
        /// 挂错误通道：ReportFailure 的错误文本走这里，不进 ResponseHandler 的回复管线
        /// ——错误不是模型说的话，不该被拆成 say 命令送去 TTS 朗读。
        /// 不捕获错误文本进 RemoteChatSessionContext：它不是助手回复，不该回灌远端会话。
        /// </summary>
        public void SetErrorHandler(Action<string> handler)
        {
            FailureHandler = message =>
            {
                // 与 SetResponseHandler 同款拦截：中断后迟到的错误没有展示价值
                if (Utils.Common.InterruptManager.IsInterrupted)
                    return;

                handler?.Invoke(message);
            };
        }

        public void SetStreamingChunkHandler(Action<string> handler)
        {
            StreamingChunkHandler = chunk =>
            {
                if (Utils.Common.InterruptManager.IsInterrupted)
                    return;

                global::VPetLLM.Core.RemoteChat.RemoteChatSessionContext.CaptureAssistant(chunk);
                handler?.Invoke(chunk);
            };
        }

        public virtual void AddPlugin(IVPetLLMPlugin plugin)
        {
            SystemMessageProvider.AddPlugin(plugin);
        }

        public virtual void RemovePlugin(IVPetLLMPlugin plugin)
        {
            SystemMessageProvider.RemovePlugin(plugin);
        }

        protected virtual Setting.ChannelProxyMode GetChannelProxyMode()
        {
            return PinnedChannel?.ProxyMode ?? Setting.ChannelProxyMode.FollowDefault;
        }

        public IWebProxy GetProxy(string? requestType = null)
            => ResolveChannelProxy(Settings, GetChannelProxyMode(), requestType ?? Name);

        internal static IWebProxy? ResolveChannelProxy(Setting? Settings, Setting.ChannelProxyMode channelProxyMode, string type)
        {

            // 如果强制代理但全局代理未启用，则返回null（无法强制）
            if (channelProxyMode == Setting.ChannelProxyMode.ForceProxy && (Settings?.Proxy is null || !Settings.Proxy.IsEnabled))
            {
                System.Diagnostics.Debug.WriteLine($"[ProxyDebug] ForceProxy but global proxy not enabled, returning null proxy");
                return null;
            }

            // 如果直连，完全不使用代理
            if (channelProxyMode == Setting.ChannelProxyMode.Direct)
            {
                System.Diagnostics.Debug.WriteLine($"[ProxyDebug] Direct mode, returning null proxy");
                return null;
            }

            // 如果强制代理，跳过全局检查，直接使用代理
            if (channelProxyMode == Setting.ChannelProxyMode.ForceProxy)
            {
                System.Diagnostics.Debug.WriteLine($"[ProxyDebug] ForceProxy mode, using proxy");
                if (Settings?.Proxy != null && Settings.Proxy.FollowSystemProxy)
                {
                    return WebRequest.GetSystemWebProxy();
                }
                else if (Settings?.Proxy != null)
                {
                    var protocol = Settings.Proxy.Protocol?.ToLower() == "socks" ? "socks5" : "http";
                    var proxyUri = $"{protocol}://{Settings.Proxy.Address}";
                    return new WebProxy(new Uri(proxyUri));
                }
            }

            // FollowDefault 或默认行为：使用全局代理设置
            // 如果Settings或Proxy为null，直接返回null
            if (Settings?.Proxy is null)
            {
                System.Diagnostics.Debug.WriteLine($"[ProxyDebug] Settings.Proxy is null, returning null proxy");
                return null;
            }

            // 如果代理未启用，直接返回null
            if (!Settings.Proxy.IsEnabled)
            {
                System.Diagnostics.Debug.WriteLine($"[ProxyDebug] Proxy not enabled, returning null proxy");
                return null;
            }

            bool useProxy = false;

            System.Diagnostics.Debug.WriteLine($"[ProxyDebug] Checking proxy for {type}");
            System.Diagnostics.Debug.WriteLine($"[ProxyDebug] ForAllAPI: {Settings.Proxy.ForAllAPI}");

            // 如果ForAllAPI为true，则对所有API使用代理
            if (Settings.Proxy.ForAllAPI)
            {
                useProxy = true;
                System.Diagnostics.Debug.WriteLine($"[ProxyDebug] Using proxy because ForAllAPI is true");
            }
            else
            {
                // 如果ForAllAPI为false，则根据具体的API设置决定
                switch (type)
                {
                    case "Ollama":
                        useProxy = Settings.Proxy.ForOllama;
                        System.Diagnostics.Debug.WriteLine($"[ProxyDebug] ForOllama: {Settings.Proxy.ForOllama}");
                        break;
                    case "OpenAI":
                        useProxy = Settings.Proxy.ForOpenAI;
                        System.Diagnostics.Debug.WriteLine($"[ProxyDebug] ForOpenAI: {Settings.Proxy.ForOpenAI}");
                        break;
                    case "Gemini":
                        useProxy = Settings.Proxy.ForGemini;
                        System.Diagnostics.Debug.WriteLine($"[ProxyDebug] ForGemini: {Settings.Proxy.ForGemini}");
                        break;
                    case "Free":
                        useProxy = Settings.Proxy.ForFree;
                        System.Diagnostics.Debug.WriteLine($"[ProxyDebug] ForFree: {Settings.Proxy.ForFree}");
                        break;
                    case "Plugin":
                        useProxy = Settings.Proxy.ForPlugin;
                        System.Diagnostics.Debug.WriteLine($"[ProxyDebug] ForPlugin: {Settings.Proxy.ForPlugin}");
                        break;
                    case "MCP":
                        useProxy = Settings.Proxy.ForMcp;
                        System.Diagnostics.Debug.WriteLine($"[ProxyDebug] ForMcp: {Settings.Proxy.ForMcp}");
                        break;
                }
            }

            System.Diagnostics.Debug.WriteLine($"[ProxyDebug] Final useProxy decision: {useProxy}");

            // 只有当useProxy为true时才返回代理
            if (useProxy)
            {
                if (Settings.Proxy.FollowSystemProxy)
                {
                    System.Diagnostics.Debug.WriteLine($"[ProxyDebug] Using system proxy");
                    return WebRequest.GetSystemWebProxy();
                }
                else
                {
                    var protocol = Settings.Proxy.Protocol?.ToLower() == "socks" ? "socks5" : "http";
                    var proxyUri = $"{protocol}://{Settings.Proxy.Address}";
                    System.Diagnostics.Debug.WriteLine($"[ProxyDebug] Using custom proxy: {proxyUri}");
                    return new WebProxy(new Uri(proxyUri));
                }
            }

            // 如果不应该使用代理，返回null
            System.Diagnostics.Debug.WriteLine($"[ProxyDebug] Not using proxy, returning null");
            return null;
        }

        public HttpClientHandler CreateHttpClientHandler()
        {
            var handler = new HttpClientHandler();
            var proxy = GetProxy();

            if (proxy is not null)
            {
                handler.Proxy = proxy;
                handler.UseProxy = true;
            }
            else
            {
                // 明确禁用代理，防止使用系统默认代理
                handler.UseProxy = false;
                handler.Proxy = null;
            }

            return handler;
        }

        protected HttpClient GetClient()
        {
            var timeoutSeconds = Settings?.LLMRequestTimeoutSeconds ?? 120;
            if (timeoutSeconds <= 0) timeoutSeconds = 120;
            // handler（连接池）按代理配置共享，返回的 HttpClient 仍是独立实例，
            // 调用方 Dispose 掉的只是这层壳子。
            return Utils.Network.HttpHandlerPool.CreateForProxy(GetProxy(), TimeSpan.FromSeconds(timeoutSeconds));
        }

        // 统一将内部 Message 映射为 OpenAI 风格的 { role, content }，避免额外字段
        protected IEnumerable<object> ShapeMessages(IEnumerable<Message> messages, bool useDisplayContent = true)
        {
            return messages.Select(m => new { role = m.Role, content = useDisplayContent ? m.DisplayContent : m.Content });
        }
    }

    public class Message
    {
        [JsonProperty(Order = 1)]
        public string? Role { get; set; }
        [JsonProperty(Order = 2)]
        public string? Content { get; set; }

        /// <summary>
        /// 标准化角色名称，确保不同提供商API的角色名称一致
        /// </summary>
        [JsonProperty(Order = 3)]
        public string NormalizedRole
        {
            get
            {
                return Role?.ToLower() switch
                {
                    "model" => "assistant",  // Gemini使用"model"，标准化为"assistant"
                    _ => Role ?? "user"
                };
            }
        }

        [JsonProperty(Order = 4)]
        public long? UnixTime { get; set; }

        /// <summary>
        /// 状态信息字符串（仅在启用ReduceInputTokenUsage时使用）
        /// </summary>
        [JsonProperty(Order = 5)]
        public string? StatusInfo { get; set; }

        /// <summary>
        /// 消息类型：User（用户输入）、System（系统消息）、Plugin（插件消息）
        /// </summary>
        [JsonProperty(Order = 6)]
        public string? MessageType { get; set; }

        /// <summary>
        /// 只随本次请求发出的系统附注（格式纠正等），追加在 <see cref="DisplayContent"/> 末尾。
        /// 不入库，入库时由 HistoryManager 清掉，免得留在内存历史里被之后的请求再带一遍。
        /// </summary>
        [JsonIgnore]
        public string? RequestNote { get; set; }

        /// <summary>内容换成 <paramref name="content"/> 的浅拷贝（图片等其余字段共用）。</summary>
        public Message WithContent(string content)
        {
            var copy = (Message)MemberwiseClone();
            copy.Content = content;
            return copy;
        }

        // 一条历史会被裁剪、记录注入和溢出检查反复计数。只保留计数及输入引用，
        // 不为每条历史常驻一份展开后的 JSON。编辑、打断、浅拷贝及本地时间格式变化都会失效。
        private sealed record TokenEstimate(string? Text, string? Role, long? Time, string? Status, string? Type,
            string? Note, System.Globalization.DateTimeFormatInfo? Format, TimeZoneInfo? Zone, int Tokens);
        private TokenEstimate? _estimate;

        internal int EstimateDisplayTokens()
        {
            var text = Content;
            var role = Role;
            var time = UnixTime;
            var status = StatusInfo;
            var type = MessageType;
            var note = RequestNote;
            if (role == "assistant" || (!time.HasValue && string.IsNullOrEmpty(status)))
                return TokenCounter.EstimateTokenCount(WithNote(text ?? "", note));

            var format = time.HasValue ? System.Globalization.DateTimeFormatInfo.CurrentInfo : null;
            var zone = time.HasValue ? TimeZoneInfo.Local : null;
            var cached = _estimate;
            if (cached is not null && cached.Text == text && cached.Role == role && cached.Time == time &&
                cached.Status == status && cached.Type == type && cached.Note == note &&
                cached.Format == format && cached.Zone == zone && format?.IsReadOnly != false)
                return cached.Tokens;

            var tokens = TokenCounter.EstimateTokenCount(WithNote(BuildDisplayContent(role, text, time, status, type), note));
            if (format?.IsReadOnly != false)
                _estimate = new(text, role, time, status, type, note, format, zone, tokens);
            return tokens;
        }

        [JsonIgnore]
        public string DisplayContent => WithNote(BuildDisplayContent(Role, Content, UnixTime, StatusInfo, MessageType), RequestNote);

        private static string WithNote(string display, string? note) =>
            string.IsNullOrEmpty(note) ? display : $"{display}\n[System: {note}]";

        private static string BuildDisplayContent(string? role, string? content, long? unixTime, string? statusInfo, string? messageType)
        {
            var baseText = content ?? "";
            if (role == "assistant" || (!unixTime.HasValue && string.IsNullOrEmpty(statusInfo))) return baseText;

            // 构建时间字符串（ISO 8601 格式，使用本地时区）
            string nowTime = "";
            if (unixTime.HasValue)
            {
                try
                {
                    // 从Unix时间戳转换为DateTimeOffset，然后转换为本地时间
                    var utcTime = DateTimeOffset.FromUnixTimeSeconds(unixTime.Value);
                    var localTime = utcTime.ToLocalTime();
                    // 使用带时区偏移的格式，如 "2025-12-07T15:30:00+08:00"
                    nowTime = localTime.ToString("yyyy-MM-ddTHH:mm:sszzz");
                }
                catch
                {
                    // 忽略解析异常
                }
            }

            // 提取状态信息（兼容旧版本，去掉可能存在的前缀）
            string vpetStatus = "";
            if (!string.IsNullOrEmpty(statusInfo))
            {
                vpetStatus = statusInfo
                    .Replace("[桌宠状态] ", "")
                    .Replace("[Pet Status] ", "")
                    .TrimStart();
            }

            // 如果没有时间和状态信息，直接返回原始内容
            if (string.IsNullOrEmpty(nowTime) && string.IsNullOrEmpty(vpetStatus))
            {
                return baseText;
            }

            var key = messageType is "System" or "Plugin" ? messageType : "UserSay";
            string value;
            if (baseText.StartsWith("[Plugin Result:", StringComparison.Ordinal) &&
                System.Text.RegularExpressions.Regex.Match(baseText, @"^\[Plugin Result:\s*([^\]]+)\]\s*(.*)$", System.Text.RegularExpressions.RegexOptions.Singleline) is { Success: true } pluginMatch)
            {
                var pluginName = pluginMatch.Groups[1].Value.Trim();
                var pluginContent = pluginMatch.Groups[2].Value.Trim();
                key = "Plugin";
                value = $"[{EscapeJsonString(pluginName)}] {EscapeJsonString(pluginContent)}";
            }
            else value = EscapeJsonString(baseText);

            // YourStatus 始终指桌宠自身，保持历史的字段顺序及空格不变。
            if (vpetStatus.Length == 0) return $"{{\"NowTime\": \"{nowTime}\", \"{key}\": \"{value}\"}}";
            if (nowTime.Length == 0) return $"{{\"YourStatus\": \"{vpetStatus}\", \"{key}\": \"{value}\"}}";
            return $"{{\"NowTime\": \"{nowTime}\", \"YourStatus\": \"{vpetStatus}\", \"{key}\": \"{value}\"}}";
        }

        /// <summary>
        /// 转义 JSON 字符串中的特殊字符
        /// </summary>
        private static string EscapeJsonString(string str)
        {
            if (str.AsSpan().IndexOfAny("\\\"\n\r\t") < 0) return str;
            return str
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\n", "\\n")
                .Replace("\r", "\\r")
                .Replace("\t", "\\t");
        }

        private byte[]? _imageData;
        private Func<byte[]?>? _imageLoader;

        /// <summary>
        /// 图像数据（用于多模态消息）。
        ///
        /// 从数据库读出的历史消息只带一个加载器，真正读盘要等到第一次访问这个属性
        /// （也就是这条消息确实要发给模型的时候）。否则整段历史里的每张截图都会在
        /// 启动时进内存并一直待到进程结束。
        /// </summary>
        [JsonIgnore]
        public byte[]? ImageData
        {
            get
            {
                if (_imageData is null && _imageLoader is not null)
                {
                    _imageData = _imageLoader();
                    _imageLoader = null;
                }
                return _imageData;
            }
            set
            {
                _imageData = value;
                _imageLoader = null;
                // 新数据尚未落盘，旧文件 ID 不再对应当前内容
                ImageId = null;
            }
        }

        /// <summary>
        /// 已落盘的图像文件 ID；null 表示图像还没有对应的文件。
        /// 有值时重写历史可以直接复用该文件，不必把图片再存一份。
        /// </summary>
        [JsonIgnore]
        public string? ImageId { get; internal set; }

        /// <summary>
        /// 图像 MIME 类型
        /// </summary>
        [JsonIgnore]
        public string ImageMimeType { get; set; } = "image/png";

        /// <summary>
        /// 是否包含图像。注意这里不会触发惰性加载——仅仅问"有没有图"不该把图读进内存。
        /// </summary>
        [JsonIgnore]
        public bool HasImage => _imageData is { Length: > 0 } || _imageLoader is not null;

        /// <summary>
        /// 挂上一个已落盘的图像，实际内容按需加载。
        /// </summary>
        internal void AttachStoredImage(string imageId, Func<string, byte[]?> loader)
        {
            ImageId = imageId;
            _imageData = null;
            _imageLoader = () => loader(imageId);
        }
    }
}

// 聊天历史兼容化处理器（移到ChatCoreBase类外部）
namespace VPetLLM.Core.Abstractions.Base
{
    /// <summary>
    /// 聊天历史兼容化处理器
    /// </summary>
    public static class ChatHistoryCompatibility
    {
        /// <summary>
        /// 标准化消息角色，确保不同提供商API的角色名称一致
        /// </summary>
        public static List<Message> NormalizeRoles(List<Message> messages)
        {
            if (messages is null) return new List<Message>();

            return messages.Select(m => new Message
            {
                Role = m.Role?.ToLower() switch
                {
                    "model" => "assistant",  // Gemini使用"model"，标准化为"assistant"
                    _ => m.Role
                },
                Content = m.Content
            }).ToList();
        }

        /// <summary>
        /// 修复历史文件中的角色名称不一致问题
        /// </summary>
        public static void FixRoleInconsistencies(string historyFile)
        {
            if (!File.Exists(historyFile)) return;

            try
            {
                var json = File.ReadAllText(historyFile);
                var messages = JsonConvert.DeserializeObject<List<Message>>(json);

                if (messages is not null && messages.Count > 0)
                {
                    var normalizedMessages = NormalizeRoles(messages);

                    // 只有在确实需要修复时才重写文件
                    if (HasRoleInconsistencies(messages))
                    {
                        var normalizedJson = JsonConvert.SerializeObject(normalizedMessages, Formatting.Indented);

                        // 使用临时文件确保写入完整性
                        var tempFile = historyFile + ".fix.tmp";
                        File.WriteAllText(tempFile, normalizedJson);

                        // 原子替换
                        File.Replace(tempFile, historyFile, null);

                        Console.WriteLine($"已修复聊天历史文件中的角色不一致问题: {Path.GetFileName(historyFile)}");
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"修复角色不一致失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 检查是否存在角色名称不一致
        /// </summary>
        public static bool HasRoleInconsistencies(List<Message> messages)
        {
            return messages.Any(m => m.Role?.ToLower() == "model");
        }
    }
}
