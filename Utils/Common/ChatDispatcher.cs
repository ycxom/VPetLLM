using System.Diagnostics;
using System.Threading;

namespace VPetLLM.Utils.Common
{
    /// <summary>
    /// 灌入优先级。合并成一条 prompt 时先按优先级、再按到达顺序拼接 ——
    /// 用户说的话排在触摸事件和插件回执前面，模型先看到"人说了什么"。
    /// </summary>
    public enum ChatPriority
    {
        /// <summary>用户主动说的话：输入框、语音识别、远程聊天</summary>
        User = 0,

        /// <summary>桌宠交互事件：触摸反馈、购买回执</summary>
        Interaction = 1,

        /// <summary>插件回执与插件主动发起的调用</summary>
        Plugin = 2,

        /// <summary>定时器、状态变化等系统事件</summary>
        System = 3
    }

    /// <summary>
    /// 对话灌入调度器 —— 所有"让 AI 开口"的入口统一从这里过闸。
    ///
    /// 它解决两件事：
    ///
    /// 并发：触摸反馈、插件回执、用户输入、语音识别过去各自直接调 ChatCore.Chat。
    ///       几路同时到达时就是几个并发的 LLM 请求：都读同一份历史、各自往里追加，
    ///       历史错乱，气泡和语音也互相抢。这里用一条单线工作队列串起来，
    ///       任何时刻只有一次请求在飞。
    ///
    /// 抖动：一次触摸往往连带状态变化、插件回执一起到，彼此只差几十毫秒。
    ///       逐条发就是逐条唤起 LLM。这里等一个静默窗口（默认 200ms），
    ///       窗口内到达的全部并成一条 prompt 一次发出 —— 即 AstrBot 的"等灌完再一起处理"。
    ///
    /// 与 <see cref="ResultAggregator"/> 的分工：那个聚合的是"一轮之内插件产生的回执"，
    /// 按会话收口；这个聚合的是"跨来源、跨轮次的所有灌入"，是最后一道闸门。
    ///
    /// 每批请求在模型返回并完成本地回复输出后才让出队列。
    /// </summary>
    public static class ChatDispatcher
    {
        private sealed class PendingChat
        {
            public string Text = "";
            public ChatPriority Priority;
            public IReadOnlyList<byte[]>? Images;
            public string Source = "";
            public long Seq;
            public long EnqueuedAt;

            /// <summary>独占：不与别人合并，单独成批。需要拿回"自己这条"的回复时用。</summary>
            public bool Exclusive;

            public bool IsRetry;

            /// <summary>这条灌入开启新一轮对话（用户提问），派发前要换发中断令牌、重置流式状态。</summary>
            public bool NewRound;
            public bool ShowThinking;
            public Func<Task>? BeforeDispatch;
            public Func<Task>? AfterResponse;
            public CancellationToken OriginToken;

            public readonly TaskCompletionSource<string> Completion =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private static readonly object _lock = new();
        private static readonly List<PendingChat> _pending = new();
        // 唤醒单消费者重新检查队列，队列本身决定批次，不需要为每条消息保留一个许可。
        private static readonly SemaphoreSlim _arrival = new(0, 1);
        private static Task? _worker;
        private static long _seq;
        private static readonly AsyncLocal<(Task? Completion, bool Automatic)> _currentDispatch = new();
        internal static bool IsAutomatic => _currentDispatch.Value.Automatic;

        // Only the active request and callbacks inheriting its execution context can depend on themselves.
        internal static void EnsureCanAwaitNewRequest()
        {
            if (_currentDispatch.Value.Completion is { IsCompleted: false })
                throw new InvalidOperationException("无法在本轮处理回调中等待下一次 LLM 请求。请在本轮结束后调用。");
        }

        private const int DefaultWindowMs = 200;
        private const int DefaultMaxWaitMs = 1000;

        /// <summary>
        /// 替代真正 ChatCore 调用的测试替身，见 <see cref="SendAsync"/>。生产运行时恒为 null。
        /// </summary>
        // CS0649：本程序集内确实没有任何地方给它赋值 —— 唯一的写入方是
        // Tests/VPetLLM.ChatDispatcherChecks，它按字段名反射注入。编译器看不到那次赋值，
        // 警告本身没说错，所以就地关掉并说明，而不是为了消警告给它加个生产代码用不到的 setter。
#pragma warning disable CS0649
        private static Func<string, IReadOnlyList<byte[]>?, bool, Task<string>>? _sendStub;
#pragma warning restore CS0649

        /// <summary>
        /// 宿主就绪闸门。宿主先构造插件、再读存档、建主界面，最后才调 LoadPlugin；
        /// 构造函数里启动的子插件（前台窗口监视等）可能马上就回灌，那时 Core.Save 还是 null，
        /// 拼系统提示词必然空引用，每个渠道都记一次失败，回执也随之丢掉。
        /// 所以真正发出前先等 LoadPlugin 放行，排队的内容不丢。
        /// </summary>
        private static TaskCompletionSource _hostReady = NewHostGate();

        private static TaskCompletionSource NewHostGate() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>插件构造时调用：之后的灌入先排队，等 <see cref="MarkHostReady"/>。</summary>
        public static void MarkHostLoading()
        {
            lock (_lock)
            {
                // 宿主多开时会在同一进程里再构造一个插件实例，要重新关上闸门
                if (_hostReady.Task.IsCompleted)
                    _hostReady = NewHostGate();
            }
        }

        /// <summary>LoadPlugin 结束时调用（成功失败都调），放行排队的灌入。</summary>
        public static void MarkHostReady()
        {
            TaskCompletionSource gate;
            lock (_lock) gate = _hostReady;
            gate.TrySetResult();
        }

        private static Setting? Settings => VPetLLM.Instance?.Settings;

        /// <summary>是否将相邻灌入合并成一个请求。关闭时仍然按顺序逐条派发。</summary>
        public static bool IsEnabled => Settings?.EnableChatCoalescing ?? true;

        /// <summary>静默窗口：这么久没有新灌入就收批发出。0 表示不等待，只做串行化。</summary>
        private static int WindowMs => Math.Max(0, Settings?.ChatCoalesceWindowMs ?? DefaultWindowMs);

        /// <summary>持续灌入时的收批上限，防止窗口被无限续期导致永远发不出去。</summary>
        private static int MaxWaitMs => Math.Max(WindowMs, Settings?.ChatCoalesceMaxWaitMs ?? DefaultMaxWaitMs);

        /// <summary>队列中尚未派发的灌入条数（含正在等窗口的）。</summary>
        public static int PendingCount
        {
            get { lock (_lock) return _pending.Count; }
        }

        /// <summary>
        /// 提交一条灌入，返回本批次的模型回复。
        ///
        /// 同一批合并发出时，批内所有调用方拿到的是同一份回复文本 —— 因为它们本来就
        /// 被并成了一次请求。需要"只属于自己那条"的回复时传 <paramref name="exclusive"/>。
        /// </summary>
        /// <param name="text">要送给模型的内容</param>
        /// <param name="priority">合并时的排序优先级</param>
        /// <param name="images">随本条一起送出的图片（原生多模态），可为空</param>
        /// <param name="source">来源标识，仅用于日志</param>
        /// <param name="exclusive">true 表示单独成批，不与其他灌入合并</param>
        /// <param name="isRetry">透传给 ChatCore.Chat 的重试守卫，见 IChatCore 注释</param>
        /// <param name="newRound">
        /// 这条灌入是否开启新一轮对话。true 时会在真正派发前调用 <see cref="BeginRound"/>。
        /// 插件回执、工具回灌传 false —— 它们是上一轮的延续，共用同一个中断令牌。
        /// </param>
        public static Task<string> SubmitAsync(
            string text,
            ChatPriority priority,
            IReadOnlyList<byte[]>? images = null,
            string? source = null,
            bool exclusive = false,
            bool isRetry = false,
            bool newRound = false) =>
            SubmitAsync(false, text, priority, images, source, exclusive, isRetry, newRound);

        internal static Task<string> SubmitFeedbackAsync(string text, IReadOnlyList<byte[]>? images, CancellationToken originToken) =>
            SubmitAsync(images is { Count: > 0 }, text, ChatPriority.Plugin, images, source: "ResultAggregator",
                isRetry: true, originToken: originToken);

        internal static Task<string> SubmitAsync(
            bool showThinking, string text, ChatPriority priority,
            IReadOnlyList<byte[]>? images = null, string? source = null,
            bool exclusive = false, bool isRetry = false, bool newRound = false,
            Func<Task>? beforeDispatch = null, Func<Task>? afterResponse = null,
            CancellationToken originToken = default)
        {
            if (string.IsNullOrWhiteSpace(text) && (images is null || images.Count == 0))
                return Task.FromResult("");

            source ??= priority.ToString();

            var item = new PendingChat
            {
                Text = text ?? "",
                Priority = priority,
                Images = images,
                Source = source,
                Exclusive = exclusive || !IsEnabled,
                IsRetry = isRetry,
                NewRound = newRound,
                ShowThinking = showThinking,
                BeforeDispatch = beforeDispatch,
                AfterResponse = afterResponse,
                OriginToken = originToken
            };

            lock (_lock)
            {
                item.Seq = ++_seq;
                item.EnqueuedAt = Stopwatch.GetTimestamp();
                _pending.Add(item);
                EnsureWorkerLocked();
                // 普通追加只会延后静默时间。独占项封住了前一批，应立即唤醒正在等窗口的消费者。
                if ((_pending.Count == 1 || item.Exclusive) && _arrival.CurrentCount == 0)
                    _arrival.Release();
            }

            if (Logger.VerboseEnabled)
                Logger.Log($"ChatDispatcher: {source} 入队（优先级 {priority}，队列 {PendingCount} 条）");

            return item.Completion.Task;
        }

        /// <summary>调用方必须持有 <see cref="_lock"/>。</summary>
        private static void EnsureWorkerLocked()
        {
            if (_worker is not null)
                return;

            _worker = Task.Run(RunAsync);
        }

        private static async Task RunAsync()
        {
            while (true)
            {
                try
                {
                    int waitMs;
                    List<PendingChat>? batch;
                    lock (_lock)
                    {
                        waitMs = WaitTimeLocked();
                        batch = waitMs == 0 ? TakeBatchLocked() : null;
                    }
                    if (batch is not null) await DispatchBatchAsync(batch).ConfigureAwait(false);
                    else await _arrival.WaitAsync(waitMs).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // 工作循环一旦退出，后面所有灌入都会挂在队列上。
                    // 任何异常都必须就地咽下，循环不能停
                    Logger.Log($"ChatDispatcher: 派发循环异常: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// 静默窗口从最后一次入队起算，最大等待从首条入队起算。上一轮等待气泡、语音的时间也算在内。
        /// 只要已有独占项，排在它前面的消息就不可能再合并新的输入。
        /// </summary>
        private static int WaitTimeLocked()
        {
            if (_pending.Count == 0) return Timeout.Infinite;
            var window = WindowMs;
            if (!IsEnabled || window == 0 || _pending.Exists(static item => item.Exclusive)) return 0;
            long now = Stopwatch.GetTimestamp();
            double quiet = window - Stopwatch.GetElapsedTime(_pending[^1].EnqueuedAt, now).TotalMilliseconds;
            double deadline = MaxWaitMs - Stopwatch.GetElapsedTime(_pending[0].EnqueuedAt, now).TotalMilliseconds;
            return (int)Math.Ceiling(Math.Max(0, Math.Min(quiet, deadline)));
        }

        /// <summary>
        /// 按到达顺序取走一批。遇到独占项则以它为界：它要么自己单独成批，
        /// 要么留到下一批，绝不与别人合并。调用方必须持有 <see cref="_lock"/>。
        /// </summary>
        private static List<PendingChat> TakeBatchLocked()
        {
            // Seq 和 Add 持有同一把锁，列表本身就是提交顺序。
            int boundary = _pending.FindIndex(static item => item.Exclusive);
            int count = boundary < 0 ? _pending.Count : Math.Max(1, boundary);
            var batch = _pending.GetRange(0, count);
            _pending.RemoveRange(0, count);
            return batch;
        }

        /// <summary>
        /// 把一批灌入并成一次请求发出，再把同一份回复交给批内所有等待方。
        /// </summary>
        private static async Task DispatchBatchAsync(List<PendingChat> batch)
        {
            if (_sendStub is null)
            {
                Task gate;
                lock (_lock) gate = _hostReady.Task;
                await gate.ConfigureAwait(false);
            }

            // 中断只取消来源于该轮的回执，同批的新用户输入仍须派发。
            batch.RemoveAll(static item =>
            {
                if (!item.OriginToken.IsCancellationRequested) return false;
                item.Completion.TrySetResult("");
                return true;
            });
            if (batch.Count == 0) return;

            // 只有合并请求需要排序，派发前后的回调仍按提交顺序执行。
            var ordered = batch.Count == 1 ? batch : batch.OrderBy(p => p.Priority).ThenBy(p => p.Seq).ToList();
            var text = ordered.Count == 1 ? ordered[0].Text.Trim() :
                string.Join("\n", ordered.Select(p => p.Text.Trim()).Where(t => t.Length > 0));
            List<byte[]>? images = null;
            bool isRetry = true, newRound = false, showThinking = false;
            foreach (var item in ordered)
            {
                isRetry &= item.IsRetry;
                newRound |= item.NewRound;
                showThinking |= item.ShowThinking;
                if (item.Images is null) continue;
                foreach (var image in item.Images)
                    if (image is { Length: > 0 }) (images ??= new()).Add(image);
            }

            if (ordered.Count > 1)
            {
                Logger.Log($"ChatDispatcher: 合并 {ordered.Count} 条灌入为一次请求 " +
                           $"[{string.Join(" + ", ordered.Select(p => p.Source))}]");
            }

            // 开新一轮必须卡在这个位置，不能放在各入口提交的时候：那时上一轮多半还在飞，
            // 提前换令牌会把在途请求的中断链路掐断、把流式状态机重置到 Idle，
            // 于是上一轮剩下的分片被当成新回复的开头处理 —— 这正是消息串轮的来源
            string result = "";
            Exception? error = null;
            var sidebar = VPetLLM.Instance?.FloatingSidebarManager;

            try
            {
                _currentDispatch.Value = (batch[0].Completion.Task, ordered[0].Priority != ChatPriority.User);
                // 在动画、触摸回调和插件回执之前拦截。只选路一次，不能重抽权重而转投付费渠道。
                List<Setting.ChannelNodeBase>? plan = null;
                if (_sendStub is null && VPetLLM.Instance?.ChatCore is ChatCoreBase core && FreeChatQuota.Exhausted)
                {
                    if (core is RoutedChatCore routed) plan = routed.PlanChat(images is not null);
                    if (core is FreeChatCore || plan?.FirstOrDefault() is Setting.FreeNodeSetting)
                    {
                        if (!IsAutomatic && newRound) BeginRound();
                        core.ReportFreeQuotaExhausted();
                        foreach (var item in batch) item.Completion.TrySetResult("");
                        return;
                    }
                }
                if (newRound) BeginRound();
                var token = InterruptManager.Token;

                var talkBox = VPetLLM.Instance?.TalkBox;
                try
                {
                    foreach (var item in batch)
                        if (item.BeforeDispatch is not null)
                            await item.BeforeDispatch().ConfigureAwait(false);
                    if (showThinking) talkBox?.StartDispatchThinking();
                    result = await SendAsync(text, images, isRetry, plan).ConfigureAwait(false);
                }
                finally
                {
                    try
                    {
                        if (showThinking) talkBox?.StopThinkingAnimationWithoutHide();
                    }
                    finally
                    {
                        if (talkBox is not null)
                            await talkBox.WaitForPendingResponsesAsync().ConfigureAwait(false);
                    }
                }
                if (VPetLLM.Instance?.ChatCore is not ChatCoreBase { QuotaBlocked: true })
                {
                    foreach (var item in batch)
                        if (item.AfterResponse is not null && !token.IsCancellationRequested)
                            await item.AfterResponse().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                error = ex;
                Logger.Log($"ChatDispatcher: 派发失败: {ex.Message}");
            }
            finally
            {
                _currentDispatch.Value = default;
                // 空回复可能没有进入消息处理器。输出队列已收尾时清除残留忙碌状态，保留独立会话和错误状态。
                if (sidebar is { ActiveSessionCount: 0, IsBusy: true })
                    sidebar.UpdateStatus(global::VPetLLMPlugin.UI.Controls.VPetLLMStatus.Idle);
            }

            foreach (var item in ordered)
            {
                if (error is null)
                    item.Completion.TrySetResult(result);
                else
                    item.Completion.TrySetException(error);
            }
        }

        /// <summary>
        /// 开启新一轮对话：换发中断令牌、清掉上一轮残留的流式状态。
        ///
        /// 由调度器在真正派发前调用，各入口不要自己调 —— 唯一的例外是不经过调度器的
        /// 旁路（TalkBox 的 Debug 模式直接把用户输入当成模型输出处理）。
        /// </summary>
        public static void BeginRound()
        {
            InterruptManager.BeginSession();

            try
            {
                VPetLLM.Instance?.TalkBox?.ResetStreamingState();
            }
            catch (Exception ex)
            {
                Logger.Log($"ChatDispatcher: 重置流式状态失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 真正发出去的那一步。带图走多模态入口，否则走普通文本入口。
        /// </summary>
        private static async Task<string> SendAsync(string text, IReadOnlyList<byte[]>? images, bool isRetry,
            List<Setting.ChannelNodeBase>? plan)
        {
            // 测试替身：只有 Tests/VPetLLM.ChatDispatcherChecks 通过反射设置它，
            // 让批次合并/串行化这些纯调度行为能脱离宿主与网络单独验证。生产路径永远为 null
            var stub = _sendStub;
            if (stub is not null)
                return await stub(text, images, isRetry).ConfigureAwait(false);

            var core = VPetLLM.Instance?.ChatCore;
            if (core is null)
            {
                Logger.Log("ChatDispatcher: ChatCore 未初始化，本次灌入丢弃");
                return "";
            }

            if (plan is not null && core is RoutedChatCore routed)
                return await routed.DispatchAsync(text, images, isRetry, plan).ConfigureAwait(false);

            if (images is { Count: > 0 })
                return await core.ChatWithImages(text, images).ConfigureAwait(false) ?? "";

            return await core.Chat(text, isRetry).ConfigureAwait(false) ?? "";
        }
    }
}
