using System.Net.Http;
using VPetLLM.Utils.Localization;
#if VPET_AVALONIA
using Avalonia.Threading;
using HostMain = VPet_Simulator.Core.MutiPlatform.Display.Main;
using HostFunction = VPet_Simulator.Core.MutiPlatform.Function;
#else
using System.Windows;
using System.Windows.Threading;
using HostMain = VPet_Simulator.Core.Main;
using HostFunction = VPet_Simulator.Core.Function;
#endif

namespace VPetLLM.UI.Windows
{
    public partial class TalkBox : VPet_Simulator.Windows.Interface.TalkBox
    {
        public override string APIName { get; } = "VPetLLM";
        private readonly VPetLLM _plugin;
        private readonly SmartMessageProcessor _messageProcessor;
        public event Action<string> OnSendMessage;

        // 思考动画控制
        private CancellationTokenSource? _thinkingCancellationTokenSource;

        // 流式处理状态管理
        private enum StreamingState { Idle, FirstResponse, Streaming }
        private StreamingState _streamingState = StreamingState.Idle;
        private readonly object _stateLock = new object();

        // 回复级别串行化：确保多个AI回复按顺序处理，防止跨回复的消息乱序
        private Task _responseTail = Task.CompletedTask;

        internal Task WaitForPendingResponsesAsync()
        {
            lock (_stateLock) return _responseTail;
        }

        /// <summary>
        /// 获取消息处理器（用于流式处理等待）
        /// </summary>
        public SmartMessageProcessor MessageProcessor => _messageProcessor;

        /// <summary>
        /// 获取统一气泡门面（新系统）
        /// </summary>
        public UnifiedBubbleFacade BubbleFacade => _messageProcessor?.BubbleFacade;

#if VPET_AVALONIA
        private static Dispatcher UiDispatcher => Dispatcher.UIThread;

        public TalkBox(VPetLLM plugin) : base(plugin.MW)
#elif VPET_UNIFIED_WPF
        private static Dispatcher UiDispatcher => Application.Current.Dispatcher;

        public TalkBox(VPetLLM plugin) : base(plugin.LegacyTalkHost)
#else
        private static Dispatcher UiDispatcher => Application.Current.Dispatcher;

        public TalkBox(VPetLLM plugin) : base(plugin)
#endif
        {
            _plugin = plugin;
            _messageProcessor = new SmartMessageProcessor(_plugin);
            if (_plugin.ChatCore is not null)
            {
                _plugin.ChatCore.SetResponseHandler(HandleResponse);
                _plugin.ChatCore.SetErrorHandler(HandleErrorResponse);
            }

#if !VPET_AVALONIA
            // 预初始化 MessageBarHelper
            _ = UiDispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() =>
                {
                    try
                    {
                        var msgBar = BubbleGuard.RealMsgBar;
                        if (msgBar is not null)
                        {
                            MessageBarHelper.PreInitialize(msgBar);
                        }
                    }
                    catch { }
                }));
#endif

            Logger.Log("TalkBox created with BubbleManager integration.");
        }

#if !VPET_AVALONIA
        private void ShowBubble(string text) => DirectBubbleManager.ShowBubble(_plugin, text);

        private object? _thinkingBar;
        private CancellationToken _thinkingBubbleToken;
        private string? _thinkingBubbleText;

        private void ShowThinkingBubble(string text, CancellationToken cancellationToken)
        {
            UiDispatcher.Invoke(() =>
            {
                if (cancellationToken.IsCancellationRequested || BubbleGuard.RealMsgBar is not { } bar) return;
                MessageBarHelper.ShowBubbleQuick(bar, text, _plugin.MW.Core.Save.Name);
                _thinkingBar = bar;
                _thinkingBubbleToken = cancellationToken;
                _thinkingBubbleText = text;
            });
        }

        private void EndThinkingBubble()
        {
            UiDispatcher.Invoke(() =>
            {
                if (!_thinkingBubbleToken.IsCancellationRequested) return;
                var bar = _thinkingBar;
                var text = _thinkingBubbleText;
                _thinkingBar = null;
                _thinkingBubbleToken = default;
                _thinkingBubbleText = null;
                if (bar is null || !ReferenceEquals(bar, BubbleGuard.RealMsgBar) || IsBarTimerRunning(bar, "ShowTimer")) return;
                if (MessageBarHelper.GetFieldValue<System.Windows.Controls.TextBox>(bar, "TText")?.Text == text)
                    FastForwardBubbleClose(bar);
            });
        }
#endif

        public void HandleNormalResponse(string message)
        {
            StopThinkingAnimationWithoutHide();
            ShowBubble(message);
        }

        /// <summary>
        /// 处理调用失败的错误文本（SetErrorHandler 挂进来的通道）——只给用户看一句话，全程不碰 TTS。
        ///
        /// 错误一旦混进 <see cref="HandleResponse"/> 的回复管线，会被 SmartMessageProcessor
        /// 当成没带命令的模型回复拆成 say 命令送去 TTS —— 真实事故：2302 字符的网络异常
        /// 堆栈被整段朗读了出来。所以错误走独立通道：完整文本只进日志，
        /// 气泡上只放第一行截断后的人话，不经过消息处理器，自然不会变成语音。
        /// </summary>
        public void HandleErrorResponse(string message)
        {
            StopThinkingAnimationWithoutHide();
            // 本轮已被用户中断：迟到的错误没有展示价值
            if (InterruptManager.IsInterrupted)
                return;

            // 完整错误（可能含堆栈）只进日志，供排查
            Logger.Log($"HandleErrorResponse: {message}");

            try
            {
                // 复用 HandleResponse 首响分支的收尾：停思考动画、复位流式状态
                ResetStreamingState();

                // 状态灯置错误态，等下一轮对话自然恢复
                _plugin.FloatingSidebarManager?.SetErrorStatus();
            }
            catch (Exception ex)
            {
                Logger.Log($"HandleErrorResponse: 收尾失败: {ex.Message}");
            }

            // 气泡只放第一行截断后的人话；异常堆栈从第二行起，全部留在日志里
            var display = (message ?? string.Empty).Split('\n')[0].Trim();
            if (display.Length == 0)
                return;
            if (display.Length > 80)
                display = display[..80] + "…";
            ShowBubble(display);
        }

        /// <summary>
        /// 中断当前这一轮的输出：停掉思考动画、气泡队列和 TTS 播放。
        /// LLM 请求本身由 <see cref="InterruptManager"/> 的取消令牌断开，这里只负责已经落到本地的输出。
        /// </summary>
        public void AbortCurrentResponse()
        {
            Logger.Log("TalkBox: 中断当前回复");

            try { StopThinkingAnimationWithoutHide(); }
            catch (Exception ex) { Logger.Log($"TalkBox: 中断时停止思考动画失败: {ex.Message}"); }

            // 先让停播动起来（内部是火抛的后台任务）：宿主的气泡收尾分支会先看
            // PlayingVoice，语音还没停时它会继续等，早一点开始停就早一点收干净
            try { _messageProcessor?.Abort(); }
            catch (Exception ex) { Logger.Log($"TalkBox: 中断消息处理器失败: {ex.Message}"); }

            // 用户中断时也要结束已经开始显示的正文和宿主动画。
            try { CloseBubbleAndRestoreAnimation(); }
            catch (Exception ex) { Logger.Log($"TalkBox: 中断时收尾气泡/动画失败: {ex.Message}"); }

            // 清空还没执行的命令队列并收掉正在接管的插件。
            // 火抛：结束接管要走插件自己的收尾逻辑，不能让中断卡在这
            _ = Handlers.Core.StreamingCommandProcessor.AbortAllAsync();

            ResetStreamingState();
        }

#if !VPET_AVALONIA
        /// <summary>
        /// 中断时把气泡和桌宠动画带回常态 —— 走宿主自己的收尾流程，只是把它快进。
        ///
        /// 不能用宿主的 ForceClose()：它内部是 <c>CloseTimer.Close()</c>（等同 Dispose），
        /// 而之后每条气泡结束时 EndTimer_Elapsed 都会去 <c>CloseTimer.Start()</c> ——
        /// 对已释放的计时器调用会在计时器线程上抛 ObjectDisposedException。
        /// 也就是说点一次中断，之后所有气泡的关闭流程就都废了。
        ///
        /// 快进的办法是喂给宿主它自己认得的终止条件：
        ///   · 清掉没打完的字 → 下一个 ShowTimer tick 走进"说完了"分支，
        ///     那里会停打字机、启动 EndTimer，并接上 C_End 把桌宠带回常态
        ///   · timeleft 打到底 → EndTimer 下一跳就转交 CloseTimer 淡出
        /// </summary>
        private void CloseBubbleAndRestoreAnimation()
        {
            UiDispatcher.Invoke(() =>
            {
                var main = _plugin.MW?.Main;
                if (main is null) return;

                try { FastForwardBubbleClose(BubbleGuard.Real(main.MsgBar)); }
                catch (Exception ex) { Logger.Log($"TalkBox: 收起气泡失败: {ex.Message}"); }

                try { RestoreAnimationToNormal(main); }
                catch (Exception ex) { Logger.Log($"TalkBox: 恢复动画失败: {ex.Message}"); }
            });
        }

        /// <summary>
        /// 把气泡推进宿主的关闭流程。必须在 UI 线程调用。
        /// </summary>
        private void FastForwardBubbleClose(object msgBar)
        {
            if (msgBar is null) return;

            MessageBarHelper.GetFieldValue<List<char>>(msgBar, "outputtext")?.Clear();
            MessageBarHelper.SetFieldValue(msgBar, "timeleft", 1);

            // 思考气泡是直接写文本显示出来的，三个计时器一个都没在跑，
            // 没有任何人会去关它 —— 这种情况手动把它送进淡出流程
            if (IsBarTimerRunning(msgBar, "ShowTimer")
                || IsBarTimerRunning(msgBar, "EndTimer")
                || IsBarTimerRunning(msgBar, "CloseTimer"))
            {
                Logger.Log("TalkBox: 气泡已在宿主的收尾流程中，仅快进");
                return;
            }

            MessageBarHelper.GetFieldValue<global::System.Timers.Timer>(msgBar, "CloseTimer")?.Start();
            Logger.Log("TalkBox: 气泡无计时器推进（思考气泡），已手动启动关闭流程");
        }

        private static bool IsBarTimerRunning(object msgBar, string fieldName)
        {
            return MessageBarHelper.GetFieldValue<global::System.Timers.Timer>(msgBar, fieldName)?.Enabled == true;
        }

#endif

        /// <summary>
        /// 把桌宠动画带回常态。必须在 UI 线程调用。
        /// </summary>
        private void RestoreAnimationToNormal(HostMain main)
        {
            var display = main.DisplayType;
            if (display is null) return;

            // 思考动画不在气泡的收尾路径里（那时 DisplayType 是 think 而不是 say），
            // 不单独收的话，在等模型时中断，桌宠会一直转着思考动作
            if (display.Name == "think")
            {
                var thinkEnd = _plugin.MW.Core.Graph.FindGraphs(
                    "think",
                    VPet_Simulator.Core.GraphInfo.AnimatType.C_End,
                    _plugin.MW.Core.Save.Mode);

                if (thinkEnd.Count > 0)
                {
                    main.Display(thinkEnd[HostFunction.Rnd.Next(thinkEnd.Count)],
                        () => Logger.Log("TalkBox: 思考结束动画播放完成（中断）"));
                }
                else
                {
                    main.DisplayToNomal();
                    Logger.Log("TalkBox: 无思考结束动画，直接回到常态（中断）");
                }
                return;
            }

            // 说话动画：气泡若已经打完字，宿主自己接过 C_End 了；
            // 没接上的情况（比如打字机被我们清空前就停了）在这里补一次。
            // 与宿主 ShowTimer 收尾分支同样的判断条件，避免重复触发。
            if (display.Type == VPet_Simulator.Core.GraphInfo.GraphType.Say
                && display.Animat != VPet_Simulator.Core.GraphInfo.AnimatType.C_End)
            {
                main.DisplayCEndtoNomal(display.Name);
                Logger.Log("TalkBox: 说话动画已接 C_End 回到常态（中断）");
            }
        }

        /// <summary>
        /// 重置流式处理状态（在新对话开始时调用）
        /// </summary>
        public void ResetStreamingState()
        {
            lock (_stateLock)
            {
                _streamingState = StreamingState.Idle;
                Logger.Log("ResetStreamingState: 流式状态已重置为Idle");
            }
        }

        /// <summary>
        /// 处理AI回复 - 统一流式处理核心方法（优化：避免UI线程阻塞）
        /// 修改：统一流式和非流式处理流程，简化架构
        /// </summary>
        public void HandleResponse(string response)
        {
            lock (_stateLock)
            {
                var token = InterruptManager.Token;
                if (token.IsCancellationRequested) return;
                bool isFirstResponse = _streamingState == StreamingState.Idle;
                _streamingState = isFirstResponse ? StreamingState.FirstResponse : StreamingState.Streaming;
                var previous = _responseTail;
                _responseTail = Task.Run(async () =>
                {
                    try { await previous.ConfigureAwait(false); }
                    catch (Exception ex) { Logger.Log($"TalkBox: 上一段回复处理失败: {ex.Message}"); }
                    if (!token.IsCancellationRequested)
                        await ProcessResponseAsync(response, isFirstResponse, token).ConfigureAwait(false);
                });
            }
        }

        private async Task ProcessResponseAsync(string response, bool isFirstResponse, CancellationToken token)
        {
            try
            {
                // 带图回灌可以在同一轮重新启动思考气泡，此时回复未必是首个分片。
                StopThinkingAnimationWithoutHide();
                // 用户已中断本轮：在途的流式片段一律丢弃，不再进入输出管线
                if (InterruptManager.IsInterrupted)
                {
                    Logger.LogVerbose("HandleResponse: 本轮已被中断，丢弃该回复片段");
                    return;
                }

                // 这条走 Log 而不是 LogVerbose：排查"消息解析对不对"时，原始回复是唯一
                // 能作数的证据 —— 只看"检测到 N 个命令"分不清是模型没写、还是我们漏解析了。
                // 而它偏偏是过去被静音的那一条，每次排查都得先让用户开 verbose 重现一遍。
                // 流式分片会调很多次，所以截断；完整性判断看下面的 begin/end 计数就够。
                Logger.Log($"HandleResponse: 收到AI回复: {Truncate(response, 400)}");

                // 首次响应时更新状态灯。
                if (isFirstResponse)
                {
                    // 更新状态灯为输出中
                    _plugin.FloatingSidebarManager?.SetOutputtingStatus();
                }

                if (IsCompleteMessage(response))
                    await ProcessCompleteMessageAsStreaming(response);
                else
                    await _messageProcessor.ProcessMessageAsync(response, !isFirstResponse, autoSetIdleOnComplete: false);
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested) return;
                Logger.Log($"HandleResponse: 处理错误: {ex.Message}");
                _plugin.FloatingSidebarManager?.SetErrorStatus();
                await UiDispatcher.InvokeAsync(() => ShowBubble(response));
            }
        }
        public override async void Responded(string text)
        {
            // 检查是否为默认插件，如果不是则不处理
            if (!_plugin.IsVPetLLMDefaultPlugin())
            {
                Logger.Log("VPetLLM不是默认插件，忽略消息处理");
                return;
            }

            // async void（宿主直接调用）：订阅方异常必须兜住，不能带崩宿主
            try
            {
                OnSendMessage?.Invoke(text);
            }
            catch (Exception ex)
            {
                Logger.Log($"OnSendMessage subscriber failed: {ex.Message}");
            }
            Logger.Log($"Responded called with text: {text}");

            try
            {
                // 检查是否为 Debug 模式
                bool isDebugMode = _plugin.Settings.Role == "VPetLLM_DeBug";

                if (isDebugMode)
                {
                    await NotifyProcessingStartAsync(text);
                    Logger.Log("=== Debug 模式已激活 ===");
                    Logger.Log($"用户输入将直接作为 LLM 输出处理: {text}");

                    // 不经过调度器的旁路，新一轮的令牌/流式状态得自己开
                    ChatDispatcher.BeginRound();

                    // 直接将用户输入作为 LLM 的输出处理
                    HandleResponse(text);

                    Logger.Log("Debug 模式处理完成");
                    return;
                }

                // 检查是否为身体交互触发（带有[System]标记）
                bool isBodyInteraction = text.StartsWith("[System]");

                Logger.Log("Calling ChatCore.Chat...");
                if (_plugin.ChatCore == null)
                {
                    Logger.Log("ChatCore is null, cannot process chat");
                    await UiDispatcher.InvokeAsync(() =>
                    {
                        ShowBubble("Chat core is not initialized. Please restart the application.");
                    });
                    return;
                }
                
                // 经调度器过闸：触摸/插件/语音几路同时到达时先并成一条再发，
                // 不再各自唤起一次 LLM（见 ChatDispatcher）
                await ChatDispatcher.SubmitAsync(
                    !isBodyInteraction, text,
                    isBodyInteraction ? ChatPriority.Interaction : ChatPriority.User,
                    source: "TalkBox.Responded",
                    newRound: true,
                    beforeDispatch: () => NotifyProcessingStartAsync(text),
                    afterResponse: () => ProcessTools(text));
                Logger.Log("Responded finished.");
            }
            catch (Exception e)
            {
                // 中断引发的异常不是错误：不亮红灯、不弹错误气泡
                if (InterruptManager.IsInterrupted)
                {
                    Logger.Log("Responded: 本轮已被用户中断");
                    return;
                }

                Logger.Log($"An error occurred in Responded: {e}");

                // 通知生命周期插件：处理错误
                try
                {
                    await _plugin.ProcessingLifecycleManager?.NotifyProcessingErrorAsync(e);
                }
                catch (Exception ex)
                {
                    Logger.Log($"ProcessingLifecycleManager.NotifyProcessingErrorAsync failed: {ex.Message}");
                }
                
                // 更新状态灯为错误状态
                _plugin.FloatingSidebarManager?.SetErrorStatus();
                await UiDispatcher.InvokeAsync(() =>
                {
                    // 使用直接气泡管理器显示错误消息
                    ShowBubble(e.ToString());
                });
            }
        }

        private async Task NotifyProcessingStartAsync(string text)
        {
            try
            {
                if (_plugin.ProcessingLifecycleManager is { } lifecycle)
                    await lifecycle.NotifyProcessingStartAsync(text);
                _plugin.FloatingSidebarManager?.SetProcessingStatus();
            }
            catch (Exception ex)
            {
                Logger.Log($"Responded: 通知处理开始失败: {ex.Message}");
            }
        }

        internal void StartDispatchThinking()
        {
            UiDispatcher.Invoke(() =>
            {
                if (!AnimationStateChecker.IsPlayingImportantAnimation(_plugin.MW))
                    DisplayThink();
                StartThinkingAnimation();
            });
        }

        /// <summary>
        /// 发送聊天消息（带动画处理）
        /// 注意：动画状态由 SmartMessageProcessor 在处理完成后自动管理
        /// </summary>
        /// <param name="text">消息文本</param>
        /// <param name="newRound">
        /// 是否开启新一轮对话。插件回执回灌时传 false —— 它是上一轮的延续，
        /// 换令牌会把这一轮的中断链路断开。
        /// </param>
        public async Task SendChat(string text, bool newRound = true)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            Logger.Log($"SendChat called with text: {text}");

            // 换令牌与重置流式状态由 ChatDispatcher 在真正派发这条消息时执行，
            // 避免打断可能仍在进行的上一轮

            try
            {
                // 发送消息
                // ChatCore.Chat() 内部会通过 ResponseHandler 触发 SmartMessageProcessor
                // SmartMessageProcessor 会在处理完成后自动管理动画状态
                if (_plugin.ChatCore is not null)
                {
                    await ChatDispatcher.SubmitAsync(
                        true, text,
                        newRound ? ChatPriority.User : ChatPriority.Plugin,
                        source: "TalkBox.SendChat",
                        isRetry: !newRound,
                        newRound: newRound,
                        originToken: newRound ? default : InterruptManager.Token);
                }
            }
            catch (Exception e)
            {
                if (InterruptManager.IsInterrupted)
                {
                    Logger.Log("SendChat: 本轮已被用户中断");
                    return;
                }

                Logger.Log($"An error occurred in SendChat: {e}");
                await UiDispatcher.InvokeAsync(() =>
                {
                    // 使用直接气泡管理器显示错误消息
                    ShowBubble(e.ToString());
                });
            }
        }

        /// <summary>
        /// 发送带图片的聊天消息（带动画处理）
        /// 注意：动画状态由 SmartMessageProcessor 在处理完成后自动管理
        /// </summary>
        /// <param name="text">消息文本</param>
        /// <param name="imageData">图片数据</param>
        public Task SendChatWithImage(string text, byte[] imageData)
            => SendChatWithImages(text, new[] { imageData });

        /// <summary>
        /// 发送带多张图片的聊天消息（一次请求内一并送出）
        /// </summary>
        /// <param name="newRound">
        /// 是否开启新一轮对话。插件回执带图回灌时传 false —— 它是上一轮的延续，
        /// 换令牌会把这一轮的中断链路断开。
        /// </param>
        public async Task SendChatWithImages(string text, IReadOnlyList<byte[]> images, bool newRound = true)
        {
            images = images?.Where(i => i is not null && i.Length > 0).ToList() ?? new List<byte[]>();

            if (images.Count == 0)
            {
                await SendChat(text, newRound);
                return;
            }

            Logger.Log($"SendChatWithImages called with text: {text}, images: {images.Count}, total {images.Sum(i => i.Length)} bytes");

            // 换令牌与重置流式状态由 ChatDispatcher 在真正派发这条消息时执行，
            // 避免打断可能仍在进行的上一轮

            try
            {
                // 发送带图片的消息
                // ChatCore.ChatWithImage() 内部会通过 ResponseHandler 触发 SmartMessageProcessor
                // SmartMessageProcessor 会在处理完成后自动管理动画状态
                if (_plugin.ChatCore is not null)
                {
                    await ChatDispatcher.SubmitAsync(
                        true, text,
                        newRound ? ChatPriority.User : ChatPriority.Plugin,
                        images,
                        "TalkBox.SendChatWithImages",
                        isRetry: !newRound,
                        newRound: newRound,
                        originToken: newRound ? default : InterruptManager.Token);
                }
            }
            catch (Exception e)
            {
                if (InterruptManager.IsInterrupted)
                {
                    Logger.Log("SendChatWithImages: 本轮已被用户中断");
                    return;
                }

                Logger.Log($"An error occurred in SendChatWithImages: {e}");
                await UiDispatcher.InvokeAsync(() =>
                {
                    // 使用直接气泡管理器显示错误消息
                    ShowBubble(e.ToString());
                });
            }
        }

        private async Task ProcessTools(string text)
        {
            if (_plugin.Settings.Tools is null) return;

            foreach (var tool in _plugin.Settings.Tools)
            {
                if (!tool.IsEnabled) continue;

                // 使用正确的代理设置创建HttpClient
                using (var client = CreateHttpClientWithProxy())
                {
                    var requestData = new { prompt = text };
                    var content = new StringContent(JsonConvert.SerializeObject(requestData), Encoding.UTF8, "application/json");

                    try
                    {
                        var response = await client.PostAsync(tool.Url, content);
                        response.EnsureSuccessStatusCode();
                        var responseString = await response.Content.ReadAsStringAsync();
                        var actionQueue = _plugin.ActionProcessor.Process(responseString, _plugin.Settings);

                        foreach (var item in actionQueue)
                        {
                            var execution = UiDispatcher.Invoke(() => item.Handler.Execute(item.Value, _plugin.MW));
                            await execution;
                        }
                    }
                    catch (Exception e)
                    {
                        Logger.Log($"An error occurred in ProcessTools: {e}");
                    }
                }
            }
        }

        public override void Setting()
        {
            _plugin.Setting();
        }

        /// <summary>
        /// 创建带有正确代理设置的HttpClient
        /// </summary>
        private HttpClient CreateHttpClientWithProxy()
        {
            var handler = new HttpClientHandler();

            // 获取插件代理设置
            var proxy = GetPluginProxy();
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

            return new HttpClient(handler);
        }

        /// <summary>
        /// 获取插件专用的代理设置
        /// </summary>
        private System.Net.IWebProxy GetPluginProxy()
        {
            var proxySettings = _plugin.Settings.Proxy;

            // 如果代理未启用，返回null
            if (proxySettings is null || !proxySettings.IsEnabled)
            {
                return null;
            }

            bool useProxy = false;

            // 如果ForAllAPI为true，则对所有API使用代理
            if (proxySettings.ForAllAPI)
            {
                useProxy = true;
            }
            else
            {
                // 如果ForAllAPI为false，则根据ForPlugin设置决定
                useProxy = proxySettings.ForPlugin;
            }

            if (useProxy)
            {
                if (proxySettings.FollowSystemProxy)
                {
                    return System.Net.WebRequest.GetSystemWebProxy();
                }
                else if (!string.IsNullOrEmpty(proxySettings.Address))
                {
                    if (string.IsNullOrEmpty(proxySettings.Protocol))
                    {
                        proxySettings.Protocol = "http";
                    }
                    var protocol = proxySettings.Protocol.ToLower() == "socks" ? "socks5" : "http";
                    return new System.Net.WebProxy(new Uri($"{protocol}://{proxySettings.Address}"));
                }
            }

            return null;
        }

        /// <summary>
        /// 显示动态的“思考中”气泡，直到回复接管。
        /// </summary>
        public void StartThinkingAnimation()
        {
            var cts = new CancellationTokenSource();
            var token = cts.Token;
            CancelThinking(Interlocked.Exchange(ref _thinkingCancellationTokenSource, cts));

            // 获取宠物名称和思考文本
            var petName = _plugin.Settings.AiName ?? "VPet";
            var template = LanguageHelper.Get("Thinking.Text", _plugin.Settings.Language);
            if (string.IsNullOrEmpty(template)) template = "{PetName} thinking";
            var baseText = template.Replace("{PetName}", petName);

            StartThinkingAnimationDirect(baseText, token);
        }

        /// <summary>
        /// 定时更新思考气泡，直到当前思考任务取消。
        /// </summary>
        private void StartThinkingAnimationDirect(string baseText, CancellationToken cancellationToken)
        {
            var dots = new[] { "", " ..", " ....", " ......", " ........" };

            _ = Task.Run(async () =>
            {
                int i = 0;
                try
                {
                    while (!cancellationToken.IsCancellationRequested)
                    {
                        var text = baseText + dots[i++ % dots.Length];
                        ShowThinkingBubble(text, cancellationToken);
                        await Task.Delay(450, cancellationToken);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    Logger.Log($"TalkBox: 更新思考气泡失败: {ex.Message}");
                }
                Logger.Log("TalkBox: 思考动画循环已退出");
            });
        }

        private static void CancelThinking(CancellationTokenSource? source)
        {
            if (source is null) return;
            try { source.Cancel(); }
            finally { source.Dispose(); }
        }

        /// <summary>
        /// 停止刷新，只让仍显示本次思考文字的气泡淡出。保留已接管气泡的正文。
        /// </summary>
        public void StopThinkingAnimationWithoutHide()
        {
            var source = Interlocked.Exchange(ref _thinkingCancellationTokenSource, null);
            if (source is null) return;
            CancelThinking(source);
            try
            {
                EndThinkingBubble();
            }
            catch (Exception ex)
            {
                Logger.Log($"TalkBox: 同步清理失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 检测是否为完整消息（非流式模式的特征）
        /// </summary>
        private bool IsCompleteMessage(string response)
        {
            if (string.IsNullOrEmpty(response))
                return false;

            // 检测是否包含多个完整的命令标记
            // 完整消息通常包含多个 <|xxx_begin|>...<|xxx_end|> 对
            var beginCount = System.Text.RegularExpressions.Regex.Matches(response, @"<\|\w+_begin\|>").Count;
            var endCount = System.Text.RegularExpressions.Regex.Matches(response, @"<\|\w+_end\|>").Count;

            // 如果begin和end标记数量相等且大于1，认为是完整消息
            bool isComplete = beginCount == endCount && beginCount > 1;

            if (isComplete)
            {
                Logger.Log($"HandleResponse: 检测到完整消息 - 包含 {beginCount} 个完整命令");
            }

            return isComplete;
        }

        /// <summary>
        /// 将完整消息按流式方式处理
        /// 统一流式和非流式的处理逻辑，避免架构复杂性
        /// 修复：等待所有命令真正处理完成后再结束会话
        /// 修复：在外层管理独占会话，让会话覆盖所有命令
        /// </summary>
        /// <summary>日志用：长回复截断，保留头部（命令都在前面）并标出原长度。</summary>
        private static string Truncate(string text, int max)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= max) return text ?? "";
            return text.Substring(0, max) + $"…[共 {text.Length} 字]";
        }

        private async Task ProcessCompleteMessageAsStreaming(string completeMessage)
        {
            // 检查是否需要使用独占会话模式
            var vpetTTSIntegration = _messageProcessor.GetVPetTTSIntegration();
            var useExclusiveSession = vpetTTSIntegration?.CanUseExclusiveMode() ?? false;
            string exclusiveSessionId = null;

            try
            {
                // 如果启用独占模式，在处理所有命令前启动独占会话
                if (useExclusiveSession)
                {
                    Logger.Log("统一流式处理: 启动独占会话（覆盖所有命令）");
                    exclusiveSessionId = await vpetTTSIntegration.StartExclusiveSessionAsync();
                    Logger.Log($"统一流式处理: 独占会话已启动，会话 ID: {exclusiveSessionId}");
                }

                // 每句语音随命令提交，避免预合成拖住整条回复。
                if (InterruptManager.IsInterrupted)
                {
                    Logger.Log("统一流式处理: 已中断，不再处理本条消息");
                    return;
                }

                var streamProcessor = new Handlers.Core.StreamingCommandProcessor(
                    command => _messageProcessor.ProcessMessageAsync(command,
                        skipInitialization: true, autoSetIdleOnComplete: false,
                        existingSessionId: exclusiveSessionId), _plugin);

                // 将完整消息逐字符添加到StreamingCommandProcessor
                // 这样可以模拟流式接收，触发命令检测和处理
                foreach (char c in completeMessage)
                {
                    // 中断后立刻停手：这是逐字符喂，一条几百字的回复就是几百次
                    // "已中断，丢弃"的空转 —— 既刷屏也白费
                    if (InterruptManager.IsInterrupted)
                    {
                        Logger.Log("统一流式处理: 已中断，停止投喂剩余内容");
                        break;
                    }

                    streamProcessor.AddText(c.ToString());
                }

                await streamProcessor.CompleteAsync();
            }
            catch (Exception ex)
            {
                Logger.Log($"统一流式处理: 处理完整消息失败: {ex.Message}");
                throw;
            }
            finally
            {
                // 确保独占会话一定会结束（在所有命令处理完成后）
                if (useExclusiveSession && !string.IsNullOrEmpty(exclusiveSessionId))
                {
                    try
                    {
                        await vpetTTSIntegration.EndExclusiveSessionAsync();
                        Logger.Log($"统一流式处理: 结束独占会话（所有命令完成后），会话 ID: {exclusiveSessionId}");
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"统一流式处理: 结束独占会话失败: {ex.Message}");
                    }
                }
                
                // 通知生命周期插件：处理完成（流式处理）
                try
                {
                    await _plugin.ProcessingLifecycleManager?.NotifyProcessingCompleteAsync();
                    Logger.Log("统一流式处理: 已通知生命周期插件处理完成");
                }
                catch (Exception ex)
                {
                    Logger.Log($"统一流式处理: 通知生命周期插件失败: {ex.Message}");
                }
            }
        }

    }
}
