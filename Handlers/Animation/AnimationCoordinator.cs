using VPet_Simulator.Core;
using VPet_Simulator.Windows.Interface;
#if VPET_AVALONIA
using IGraph = VPet_Simulator.Core.MutiPlatform.Graph.IAvaloniaGraph;
#endif

namespace VPetLLM.Handlers.Animation
{
    /// <summary>
    /// 动画协调器
    /// 协调所有动画请求的中央控制器，消除闪烁问题
    /// </summary>
    public class AnimationCoordinator : IDisposable
    {
        private static readonly Lazy<AnimationCoordinator> _instance =
            new Lazy<AnimationCoordinator>(() => new AnimationCoordinator());

        /// <summary>单例实例</summary>
        public static AnimationCoordinator Instance => _instance.Value;

        private readonly object _lifecycleLock = new object();
        private volatile Session? _session;

        // 关停不能在 UI 线程同步等待后台循环（后者可能正在 Dispatcher.Invoke）。
        // 每次加载单独持有窗口、队列和状态，旧循环的 finally 不会清掉新循环的状态。
        private sealed class Session
        {
            internal readonly IMainWindow MainWindow;
            internal readonly AnimationQueue Queue = new();
            internal readonly AnimationSynchronizer Synchronizer = new();
            internal readonly FlickerDetector FlickerDetector = new();
            internal readonly TransitionController Transitions;
            internal readonly CancellationTokenSource Stop = new();
            internal readonly CancellationToken Token;
            internal volatile bool IsProcessing;

            internal Session(IMainWindow mainWindow)
            {
                MainWindow = mainWindow;
                Token = Stop.Token;
                Transitions = new TransitionController(Synchronizer, Token);
            }
        }

        private AnimationCoordinator() { }

        internal int FlickerRiskLevel => _session?.FlickerDetector.GetFlickerRiskLevel() ?? 0;

        /// <summary>
        /// 初始化协调器
        /// </summary>
        public void Initialize(IMainWindow mainWindow)
        {
            if (mainWindow is null) throw new ArgumentNullException(nameof(mainWindow));

            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_session?.MainWindow, mainWindow)) return;
                ShutdownCore();
                var session = new Session(mainWindow);
                _session = session;
                _ = Task.Run(() => ProcessQueueAsync(session));
            }

            Logger.Log("AnimationCoordinator: Initialized successfully");
        }

        /// <summary>
        /// 提交动画请求
        /// </summary>
        public async Task<bool> RequestAnimationAsync(AnimationRequest request)
        {
            var session = _session;
            if (session is null)
            {
                Logger.Log("AnimationCoordinator: Not initialized, rejecting request");
                return false;
            }

            if (request is null)
            {
                Logger.Log("AnimationCoordinator: Null request received");
                return false;
            }

            Logger.Log($"AnimationCoordinator: Received request {request}");

            // 检查闪烁风险
            if (!request.Force && session.FlickerDetector.IsFlickerRisk())
            {
                var delay = session.FlickerDetector.GetRecommendedDelay();
                Logger.Log($"AnimationCoordinator: Flicker risk detected, delaying {delay}ms");
                try { await Task.Delay(delay, session.Token); }
                catch (OperationCanceledException) { return false; }
            }

            var reason = request.Force ? null : session.Synchronizer.GetBlockingReason(session.MainWindow);
            if (reason is not null)
            {
                Logger.Log($"AnimationCoordinator: Request blocked - {reason}");
                if (request.Priority < AnimationPriority.High) return false;
            }

            lock (_lifecycleLock)
            {
                if (!ReferenceEquals(session, _session)) return false;
                var enqueued = session.Queue.Enqueue(request);
                // 阻塞中的高优先级请求即使合并也视为已接受。
                return enqueued || reason is not null;
            }
        }

        /// <summary>
        /// 取消指定来源的待处理请求
        /// </summary>
        public void CancelPendingRequests(string source)
        {
            var cancelled = _session?.Queue.CancelBySource(source) ?? 0;
            Logger.Log($"AnimationCoordinator: Cancelled {cancelled} requests from {source}");
        }

        /// <summary>
        /// 获取当前状态
        /// </summary>
        public AnimationCoordinatorState GetState()
        {
            var session = _session;
            if (session is null) return new AnimationCoordinatorState { CurrentAnimation = new AnimationState() };
            return new AnimationCoordinatorState
            {
                QueueDepth = session.Queue.Count,
                IsProcessing = session.IsProcessing,
                CurrentAnimation = session.Synchronizer.CurrentState,
                FlickerRiskLevel = session.FlickerDetector.GetFlickerRiskLevel(),
                PendingRequestSources = session.Queue.GetPendingSources(),
                RecentRequestCount = session.FlickerDetector.GetRecentSwitchCount(),
                IsInitialized = true
            };
        }

        /// <summary>
        /// 设置用户交互状态
        /// </summary>
        public void SetUserInteracting(bool isInteracting)
        {
            _session?.Synchronizer.SetUserInteracting(isInteracting);

            if (isInteracting)
            {
                Logger.Log("AnimationCoordinator: User interaction started, yielding control");
            }
        }

        /// <summary>
        /// 队列处理循环
        /// </summary>
        private static async Task ProcessQueueAsync(Session session)
        {
            var cancellationToken = session.Token;
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        var nextRequest = await session.Queue.PeekWhenReadyAsync(cancellationToken);
                        // 只在确实有动作等待宿主放行时复查，避免空闲时反复访问 VPet。
                        if (!session.Synchronizer.CanDispatch(session.MainWindow, nextRequest))
                        {
                            await Task.Delay(100, cancellationToken);
                            continue;
                        }

                        var request = session.Queue.Dequeue(nextRequest);
                        if (request is null) continue;
                        cancellationToken.ThrowIfCancellationRequested();
                        session.IsProcessing = true;
                        try { await ProcessRequestAsync(session, request); }
                        finally { session.IsProcessing = false; }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"AnimationCoordinator: Error in processing loop: {ex.Message}");
                        try { await Task.Delay(100, cancellationToken); }
                        catch (OperationCanceledException) { break; }
                    }
                }
            }
            finally
            {
                session.Synchronizer.Dispose();
                session.Stop.Dispose();
                Logger.Log("AnimationCoordinator: 处理循环已退出");
            }
        }

        /// <summary>
        /// 处理单个请求
        /// </summary>
        private static async Task ProcessRequestAsync(Session session, AnimationRequest request)
        {
            Logger.Log($"AnimationCoordinator: Processing request {request}");

            // 旅行的起止归宿主/旅行 DLC 管，插件改 State 会和 DLC 失去同步。
            // 放在入队之后、执行之前判：请求可能是在进入旅行之前排进来的。
            // 直接返回而不是走失败分支，免得兜底回收再白白重绘一次。
            if (request.Type == AnimationRequestType.StateChange
                && global::VPetLLM.Utils.UI.AnimationStateChecker.IsTraveling(session.MainWindow))
            {
                Logger.Log($"AnimationCoordinator: VPet正在旅行，放弃状态切换到 {request.TargetState} (source: {request.Source})");
                return;
            }

            try
            {
                // 记录动画切换
                session.FlickerDetector.RecordSwitch();

                // 检查动画是否就绪
                if (!await WaitForAnimationReadyAsync(session, request))
                {
                    Logger.Log($"AnimationCoordinator: Animation not ready, falling back to default");
                    ExecuteFallback(session, request);
                    return;
                }

                session.Token.ThrowIfCancellationRequested();
                bool success;
                switch (request.Type)
                {
                    case AnimationRequestType.StateChange:
                        success = await session.Transitions.ExecuteStateChangeAsync(session.MainWindow, request);
                        break;

                    case AnimationRequestType.Stop:
                        success = ExecuteStop(session, request);
                        break;

                    case AnimationRequestType.Display:
                    case AnimationRequestType.Transition:
                    default:
                        success = await session.Transitions.ExecuteTransitionAsync(session.MainWindow, request);
                        break;
                }

                if (success)
                {
                    Logger.Log($"AnimationCoordinator: Request {request.Id.Substring(0, 8)} completed successfully");
                    return;
                }

                Logger.Log($"AnimationCoordinator: Request {request.Id.Substring(0, 8)} failed");

                // 失败/超时兜底。原来这里只打一行日志就走人，宠物可能就那么僵在半路。
                //
                // 只对 Single 动画兜底：B_Loop 本来就是要一直循环的，5 秒默认超时对它是常态，
                // 这时候去 DisplayToNomal 等于把用户要的循环动画掐掉。
                // A_Start 同理 —— 它后面还接着 B_Loop，不该被当成"卡住了"。
                //
                // 另外这只是第二道保险：动画收尾器里的回收动作在超时后仍然armed，
                // VPet 只要还会回调就会自己把宠物带回待机。这里管的是"回调永远不来"那种。
                if (request.Type != AnimationRequestType.Stop
                    && request.AnimatType == VPet_Simulator.Core.GraphInfo.AnimatType.Single)
                {
                    Logger.Log($"AnimationCoordinator: Single 动画未能收尾，执行兜底回收");
                    ExecuteFallback(session, request);
                }
            }
            catch (Exception ex) when (!session.Token.IsCancellationRequested)
            {
                Logger.Log($"AnimationCoordinator: Error processing request: {ex.Message}");
                ExecuteFallback(session, request);
            }
        }

        /// <summary>
        /// 等待动画就绪
        /// </summary>
        private static async Task<bool> WaitForAnimationReadyAsync(Session session, AnimationRequest request)
        {
            // 如果没有指定动画名称，直接返回 true
            if (string.IsNullOrEmpty(request.AnimationName) && !request.TargetGraphType.HasValue)
            {
                return true;
            }

            // 尝试获取动画并检查就绪状态
            var graph = session.MainWindow.Main?.Core?.Graph;
            if (graph is null) return false;

            var mode = session.MainWindow.Main.Core.Save.Mode;
            IGraph targetGraph = null;

            if (!string.IsNullOrEmpty(request.AnimationName))
            {
                targetGraph = graph.FindGraph(request.AnimationName, request.AnimatType, mode);
            }
            else if (request.TargetGraphType.HasValue)
            {
                var name = graph.FindName(request.TargetGraphType.Value);
                targetGraph = graph.FindGraph(name, request.AnimatType, mode);
            }

            if (targetGraph is null)
            {
                Logger.Log($"AnimationCoordinator: Target animation not found");
                return false;
            }

            // 等待动画就绪。
            // 用 Stopwatch 而不是 DateTime.Now：墙钟会被 NTP 校时、夏令时、用户手动改表拨动，
            // 拨过去一次就可能让这里当场判超时，或者反过来永远等不到超时。
            var sw = global::System.Diagnostics.Stopwatch.StartNew();
            while (!targetGraph.IsReady)
            {
                if (targetGraph.IsFail)
                {
                    Logger.Log($"AnimationCoordinator: Animation failed to load: {targetGraph.FailMessage}");
                    return false;
                }

                if (sw.ElapsedMilliseconds > request.TimeoutMs)
                {
                    Logger.Log($"AnimationCoordinator: Timeout waiting for animation to be ready");
                    return false;
                }

                await Task.Delay(50, session.Token);
            }

            return true;
        }

        /// <summary>
        /// 执行停止请求
        /// </summary>
        private static bool ExecuteStop(Session session, AnimationRequest request)
        {
            return session.Synchronizer.ExecuteOnUIThread(() =>
            {
                if (session.Token.IsCancellationRequested || !session.Synchronizer.CanDispatch(session.MainWindow, request))
                    return false;
                try
                {
                    session.Synchronizer.BeginDisplay();
                    session.MainWindow.Main.DisplayToNomal();
                    session.Synchronizer.MarkAnimationCompleted();
                    return true;
                }
                catch (Exception ex)
                {
                    Logger.Log($"AnimationCoordinator: Error executing stop: {ex.Message}");
                    return false;
                }
            });
        }

        /// <summary>
        /// 执行回退动画（仅在非触摸/提起动画状态下才调用，避免打断用户交互和扰乱随机移动调度）
        /// </summary>
        private static void ExecuteFallback(Session session, AnimationRequest request)
        {
            if (session.Token.IsCancellationRequested) return;
            session.Synchronizer.ExecuteOnUIThread(() =>
            {
                if (session.Token.IsCancellationRequested || session.Synchronizer.CurrentState.IsUserInteracting) return;
                try
                {
                    if (request.Type == AnimationRequestType.StateChange &&
                        global::VPetLLM.Utils.UI.AnimationStateChecker.IsTraveling(session.MainWindow)) return;
                    // 这里原来是一份手写的保护清单，只认 Touch_Head / Touch_Body /
                    // Raised_Dynamic / Raised_Static / Move 五种，漏掉了全部 Switch_*、
                    // StartUP / Shutdown，也不管 Say+语音 和宿主瞬时动画。
                    // 于是动画一出错回退，就可能在 VPet 自己的过渡/启动/关机动画中间
                    // 强行 DisplayToNomal() 把它掐掉。现在统一问策略。
                    var blockReason = global::VPetLLM.Core.Services.VPetMovementPolicy
                        .GetAnimationOverrideBlockReason(session.MainWindow);

                    if (blockReason is null)
                    {
                        // 同样要推进代际：我们正在接管显示权。
                        session.Synchronizer.BeginDisplay();
                        session.MainWindow.Main.DisplayToNomal();
                    }
                    else
                    {
                        Logger.Log($"AnimationCoordinator: Fallback skipped - {blockReason}");
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log($"AnimationCoordinator: Error executing fallback: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// 关停协调器：停处理循环、清空待处理请求、松开对主窗口的引用。
        /// 关停之后还能再 <see cref="Initialize"/> 起来（插件重载要用）。
        /// </summary>
        public void Shutdown()
        {
            lock (_lifecycleLock)
            {
                ShutdownCore();
            }
        }

        /// <summary>关停的实际执行体，调用方必须已经持有 _lifecycleLock。</summary>
        private void ShutdownCore()
        {
            var session = _session;
            if (session is null) return;
            _session = null;
            session.Stop.Cancel();

            // 待处理请求全部丢弃：它们捕获的 EndAction 可能指向已经卸载的插件代码。
            session.Queue.Clear();

            Logger.Log("AnimationCoordinator: Shutdown 完成");
        }

        public void Dispose() => Shutdown();
    }
}
