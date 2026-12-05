namespace VPetLLM.Handlers.TTS
{
    /// <summary>
    /// TTS请求序列化器，确保TTS请求按顺序处理，避免播放冲突
    /// 解决VPetLLM与VPetTTS协作时的播放顺序问题
    /// </summary>
    public class TTSRequestSerializer
    {
        private readonly object _lockObject = new object();
        private readonly Queue<TTSRequest> _requestQueue = new Queue<TTSRequest>();
        private volatile bool _isProcessing = false;
        private TTSRequest _currentRequest = null;
        private SmartMessageProcessor _smartMessageProcessor = null;
        private bool _externalPlaybackUnresolved;
        private Task<bool>? _externalStop;
        private readonly TTSOperationTracker _operationTracker;

        public TTSRequestSerializer()
        {
            _operationTracker = new TTSOperationTracker();
            Logger.Log("TTSRequestSerializer: 初始化完成，操作跟踪器已启用");
        }

        /// <summary>
        /// TTS请求信息
        /// </summary>
        public class TTSRequest
        {
            public string Id { get; set; } = Guid.NewGuid().ToString();
            public string Text { get; set; }
            public string ActionContent { get; set; }
            public DateTime RequestTime { get; set; } = DateTime.Now;
            internal CancellationToken CancellationToken { get; init; }
            public TaskCompletionSource<bool> CompletionSource { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>
        /// 处理TTS请求（异步，线程安全）
        /// </summary>
        /// <param name="text">TTS文本内容</param>
        /// <param name="actionContent">动作内容</param>
        /// <returns>处理是否成功</returns>
        public Task<bool> ProcessTTSRequestAsync(string text, string actionContent) =>
            ProcessTTSRequestAsync(text, actionContent, InterruptManager.Token);

        internal Task<bool> ProcessTTSRequestAsync(string text, string actionContent, CancellationToken cancellationToken)
        {
            var request = new TTSRequest
            {
                Text = text,
                ActionContent = actionContent,
                CancellationToken = cancellationToken
            };

            // 入队和"由我来排空"必须在同一把锁里定下。
            // 分开做的话有一个窗口：排空循环刚看到队列空、还没把 _isProcessing 置回 false 时，
            // 新请求入队并读到 _isProcessing 仍为 true，于是不启动新的排空；紧接着排空循环退出
            // 并置 false —— 这个请求就永远躺在队列里，调用方 await 一个不会完成的任务，
            // 表现为偶发某一句既不出声也不出字。
            bool startDrain;
            lock (_lockObject)
            {
                _requestQueue.Enqueue(request);
                startDrain = !_isProcessing;
                if (startDrain)
                {
                    _isProcessing = true;
                }
                Logger.Log($"TTSRequestSerializer: 请求已入队 {request.Id}, 队列长度: {_requestQueue.Count}");
            }

            if (startDrain)
            {
                _ = Task.Run(ProcessQueueAsync);
            }

            return request.CompletionSource.Task;
        }

        /// <summary>
        /// 处理队列中的请求（私有方法）。
        ///
        /// 调用方（<see cref="ProcessTTSRequestAsync"/>）已经在入队的同一把锁里把
        /// <c>_isProcessing</c> 置为 true，这里不再自行抢占；退出时只在"看到队列已空"的
        /// 那把锁里置回 false，保证"队列非空 ⟹ 有排空任务在跑或即将跑"这个不变式成立。
        /// </summary>
        private async Task ProcessQueueAsync()
        {
            try
            {
                while (true)
                {
                    TTSRequest request;

                    lock (_lockObject)
                    {
                        // 中断：排队等着说的话不用再说了。必须逐个把 CompletionSource 结掉，
                        // 否则提交这些请求的调用方会一直 await 一个永远不会完成的任务
                        if (InterruptManager.IsInterrupted)
                        {
                            var dropped = _requestQueue.Count;
                            while (_requestQueue.Count > 0)
                            {
                                _requestQueue.Dequeue().CompletionSource.TrySetResult(false);
                            }
                            _currentRequest = null;
                            if (dropped > 0)
                                Logger.Log($"TTSRequestSerializer: 已中断，丢弃 {dropped} 个排队请求");

                            _isProcessing = false;
                            return;
                        }

                        if (_requestQueue.Count == 0)
                        {
                            _isProcessing = false;
                            return;
                        }

                        request = _requestQueue.Dequeue();
                        _currentRequest = request;
                    }

                    Logger.Log($"TTSRequestSerializer: 开始处理请求 {request.Id}");
                    var startTime = DateTime.Now;

                    try
                    {
                        // 执行实际的TTS处理
                        await ProcessSingleRequestAsync(request);

                        var duration = (DateTime.Now - startTime).TotalMilliseconds;
                        Logger.Log($"TTSRequestSerializer: 请求 {request.Id} 处理完成，耗时: {duration}ms");

                        request.CompletionSource.TrySetResult(true);
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"TTSRequestSerializer: 请求 {request.Id} 处理失败: {ex.Message}");
                        request.CompletionSource.TrySetResult(false);
                    }
                    finally
                    {
                        _currentRequest = null;
                    }
                }
            }
            catch (Exception ex)
            {
                // 循环体本身出意外（锁外的日志、Task.Run 调度等）也必须交还排空权，
                // 否则 _isProcessing 永远留在 true，后续请求再也没有人来排空
                lock (_lockObject)
                {
                    _currentRequest?.CompletionSource.TrySetResult(false);
                    while (_requestQueue.Count > 0)
                        _requestQueue.Dequeue().CompletionSource.TrySetResult(false);
                    _currentRequest = null;
                    _isProcessing = false;
                }
                Logger.Log($"TTSRequestSerializer: 队列排空异常终止: {ex.Message}");
            }
        }

        /// <summary>
        /// 处理单个TTS请求
        /// 集成现有的TTS处理逻辑，确保与VPetTTS的正确协调
        /// 支持独占会话中的请求ID提交和等待（通过 VPetTTSIntegrationManager）
        /// </summary>
        /// <param name="request">TTS请求</param>
        private async Task ProcessSingleRequestAsync(TTSRequest request)
        {
            Logger.Log($"TTSRequestSerializer: 处理请求 {request.Id} - 文本: {request.Text}");

            // 开始跟踪操作
            _operationTracker.StartOperation(request.Id, request.Text);

            var vpetTTSIntegration = _smartMessageProcessor?.GetVPetTTSIntegration();
            var useExclusiveSession = vpetTTSIntegration?.IsInExclusiveSession() ?? false;

            string ttsRequestId = null;
            var submittedAt = DateTime.Now;

            try
            {
                request.CancellationToken.ThrowIfCancellationRequested();
                // 如果在独占会话中，提交TTS请求并获取请求ID
                if (useExclusiveSession && vpetTTSIntegration != null)
                {
                    Logger.Log($"TTSRequestSerializer: 在独占会话中提交TTS请求");

                    // 旧插件可能无法停止卡住的播放。在它恢复前只出气泡。
                    _externalPlaybackUnresolved = _externalPlaybackUnresolved &&
                        (_externalStop?.IsCompleted == false || IsExternalPlaybackActive(vpetTTSIntegration));
                    if (!_externalPlaybackUnresolved)
                    {
                        try
                        {
                            ttsRequestId = await vpetTTSIntegration.SubmitTTSRequestAsync(request.Text);
                        }
                        catch (Exception ex) when (!request.CancellationToken.IsCancellationRequested)
                        {
                            Logger.Log($"TTSRequestSerializer: 提交失败，回退到宿主气泡: {ex.Message}");
                        }
                    }
                }

                // 等语音真正出声，再放气泡 —— 这是气泡/语音同步的关键一步。
                // 提交只是把请求排进 VPetTTS 的队列，音频可能还在合成、或在等前一句播完；
                // 在这里显示气泡，字就会比声音早几百毫秒到几秒。
                var durationMs = await WaitForPlaybackStartAsync(vpetTTSIntegration, ttsRequestId, request.CancellationToken);
                request.CancellationToken.ThrowIfCancellationRequested();

                _operationTracker.MarkPlaybackStart(request.Id);
                await ExecuteActionAsync(request.ActionContent);
                if (_externalPlaybackUnresolved && useExclusiveSession)
                    throw new InvalidOperationException("上一个外置语音请求仍未停止");

                // 等待TTS完成
                if (useExclusiveSession && !string.IsNullOrEmpty(ttsRequestId) && vpetTTSIntegration != null)
                {
                    await WaitForSubmittedPlaybackAsync(vpetTTSIntegration, ttsRequestId, durationMs, request);
                    if (vpetTTSIntegration.GetStateMonitor()?.GetPlaybackErrorSince(submittedAt) is string error)
                        throw new InvalidOperationException(error);
                }
                else
                {
                    // 非独占会话，使用传统等待方式
                    await WaitForExternalTTSCompleteAsync(request.Text);
                }

                request.CancellationToken.ThrowIfCancellationRequested();
                // 标记操作成功完成
                _operationTracker.CompleteOperation(request.Id, true);

                Logger.Log($"TTSRequestSerializer: 请求 {request.Id} 处理完成");
            }
            catch (Exception ex)
            {
                // 标记操作失败
                _operationTracker.CompleteOperation(request.Id, false, ex.Message);

                Logger.Log($"TTSRequestSerializer: 请求 {request.Id} 处理异常: {ex.Message}");
                throw; // 重新抛出异常，让调用方处理
            }
        }

        /// <summary>
        /// 等语音真正出声，之后调用方才把气泡放出来。
        ///
        /// 旧版插件、合成失败或起播超时仍照常显示气泡。用户中断则取消显示。
        /// </summary>
        private async Task<long> WaitForPlaybackStartAsync(
            VPetTTSIntegrationManager vpetTTSIntegration, string ttsRequestId, CancellationToken cancellationToken)
        {
            if (vpetTTSIntegration is null || string.IsNullOrEmpty(ttsRequestId))
            {
                return -1;
            }

            var settings = TTSCoordinationSettings.Instance;
            if (!settings.EnablePlaybackStartSync || settings.PlaybackStartTimeoutMs <= 0)
            {
                return -1;
            }

            var timeoutMs = settings.PlaybackStartTimeoutMs;
            var waitStart = global::System.Diagnostics.Stopwatch.StartNew();
            var durationMs = -1L;
            try
            {
                durationMs = await vpetTTSIntegration.WaitForPlaybackStartAsync(ttsRequestId, timeoutMs)
                    .WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), cancellationToken);
            }
            catch (TimeoutException)
            {
                // 旧版或未响应的外部协调器可能没有实现自己的超时。
            }
            var waited = waitStart.ElapsedMilliseconds;

            // durationMs 只用于记日志：它能直接告诉你旧时序下气泡早出来了多久
            Logger.Log(durationMs >= 0
                ? $"TTSRequestSerializer: 语音已起播（等待 {waited}ms，音频时长 {durationMs}ms），现在显示气泡"
                : $"TTSRequestSerializer: 等待 {waited}ms 未检测到起播，直接显示气泡");
            return durationMs;
        }

        private static bool IsExternalPlaybackActive(VPetTTSIntegrationManager integration) =>
            integration.GetStateMonitor()?.IsPlaying == true || integration.IsProcessing();

        private async Task WaitForSubmittedPlaybackAsync(VPetTTSIntegrationManager integration, string id, long durationMs, TTSRequest request)
        {
            var token = request.CancellationToken;
            var timeoutMs = Math.Max(1, TTSCoordinationSettings.Instance.RequestCompleteTimeoutMs);
            var waitMs = Math.Min(Math.Max(0, durationMs), int.MaxValue - timeoutMs) + timeoutMs;
            bool terminal;
            try
            {
                terminal = await integration.WaitForRequestCompleteAsync(id, TimeSpan.FromMilliseconds(waitMs), token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Logger.Log($"TTSRequestSerializer: 请求状态不可用，等待外置播放器: {ex.Message}");
                await WaitForExternalTTSCompleteAsync(request.Text).WaitAsync(token);
                terminal = !IsExternalPlaybackActive(integration);
            }
            token.ThrowIfCancellationRequested();
            // 已经起播的长音频可以继续。只对持续没有进度的播放器执行停播。
            var monitor = integration.GetStateMonitor();
            if (monitor?.IsPlaying == true)
            {
                var position = monitor.GetPlaybackProgress().PositionMs;
                var stalled = global::System.Diagnostics.Stopwatch.StartNew();
                while (monitor.IsPlaying && stalled.ElapsedMilliseconds < timeoutMs)
                {
                    await Task.Delay(Math.Min(200, timeoutMs), token);
                    var current = monitor.GetPlaybackProgress().PositionMs;
                    if (current > position) stalled.Restart();
                    position = current;
                }
                if (!IsExternalPlaybackActive(integration)) return;
            }
            else if (terminal) return;

            _externalPlaybackUnresolved = true;
            _externalStop = integration.InterruptAsync();
            await _externalStop.WaitAsync(TimeSpan.FromSeconds(3), token);
            throw new TimeoutException($"外置语音请求 {id} 未报告完成");
        }

        /// <summary>
        /// 执行动作指令（集成SmartMessageProcessor的逻辑）
        /// </summary>
        /// <param name="actionContent">动作内容</param>
        private async Task ExecuteActionAsync(string actionContent)
        {
            Logger.Log($"TTSRequestSerializer: 执行动作指令: {actionContent}");

            try
            {
                // 通过SmartMessageProcessor实例执行动作
                if (_smartMessageProcessor is not null)
                {
                    await _smartMessageProcessor.ExecuteActionInternalAsync(actionContent);
                }
                else
                {
                    Logger.Log($"TTSRequestSerializer: SmartMessageProcessor未设置，跳过动作执行");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"TTSRequestSerializer: 动作执行失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 等待外置TTS播放完成（集成SmartMessageProcessor的逻辑）
        /// </summary>
        /// <param name="text">TTS文本</param>
        private async Task WaitForExternalTTSCompleteAsync(string text)
        {
            try
            {
                Logger.Log("TTSRequestSerializer: 开始等待外置TTS播放完成...");

                // 通过SmartMessageProcessor实例等待外置TTS
                // 注意：会话跟踪已在 SmartMessageProcessor.WaitForExternalTTSCompleteAsync 中实现
                if (_smartMessageProcessor is not null)
                {
                    await _smartMessageProcessor.WaitForExternalTTSInternalAsync(text);
                }
                else
                {
                    Logger.Log($"TTSRequestSerializer: SmartMessageProcessor未设置，使用默认等待");
                    await Task.Delay(2000); // 默认等待时间
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"TTSRequestSerializer: 等待外置TTS失败: {ex.Message}");
                // 最后的回退：固定等待时间
                await Task.Delay(2000);
            }
        }

        /// <summary>
        /// 获取当前处理状态
        /// </summary>
        public bool IsProcessing => _isProcessing;

        /// <summary>
        /// 获取队列长度
        /// </summary>
        public int QueueLength
        {
            get
            {
                lock (_lockObject)
                {
                    return _requestQueue.Count;
                }
            }
        }

        /// <summary>
        /// 获取当前处理的请求信息
        /// </summary>
        public TTSRequest CurrentRequest => _currentRequest;

        /// <summary>
        /// 设置SmartMessageProcessor引用，用于执行动作和等待外置TTS
        /// </summary>
        /// <param name="processor">SmartMessageProcessor实例</param>
        public void SetSmartMessageProcessor(SmartMessageProcessor processor)
        {
            _smartMessageProcessor = processor;
            Logger.Log("TTSRequestSerializer: SmartMessageProcessor引用已设置");
        }

        /// <summary>
        /// 获取操作跟踪器
        /// </summary>
        public TTSOperationTracker OperationTracker => _operationTracker;

        /// <summary>
        /// 生成性能报告
        /// </summary>
        /// <returns>TTS性能报告</returns>
        public TTSPerformanceReport GeneratePerformanceReport()
        {
            return _operationTracker.GenerateReport();
        }

        /// <summary>
        /// 清理旧的操作记录
        /// </summary>
        public void CleanupOldRecords()
        {
            var maxAge = TimeSpan.FromHours(TTSCoordinationSettings.Instance.MaxRecordRetentionHours);
            _operationTracker.CleanupOldRecords(maxAge);
        }
    }
}
