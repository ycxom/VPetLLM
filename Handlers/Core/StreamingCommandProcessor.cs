using System.Buffers;
using System.Text.RegularExpressions;
using VPetLLM.Handlers.Infrastructure;

namespace VPetLLM.Handlers.Core
{
    /// <summary>
    /// 流式命令处理器 - 在流式传输过程中实时检测和处理完整的命令
    /// 优化：支持命令批处理，减少UI更新频率
    /// </summary>
    public class StreamingCommandProcessor : IAsyncDisposable
    {
        // 保留 GetFullText 所需的原文。扫描时在锁内直接读连续的字符区，不为每个 delta 复制整条回复。
        private readonly ArrayBufferWriter<char> _buffer = new();
        private readonly Action<string>? _onCompleteCommand;
        private readonly Func<string, Task>? _onCompleteCommandAsync;
        private int _commandScanFrom;
        private int _commandStart = -1;
        private string? _closingTag;
        private readonly Queue<string> _commandQueue = new Queue<string>();
        private readonly Queue<string> _incomingChunks = new Queue<string>();
        private bool _isProcessing = false;
        private bool _pumpRunning;
        private TaskCompletionSource? _pumpDrained;
        private Task _dispatchTask = Task.CompletedTask;
        private Task? _completion;
        private readonly List<Task> _liveCallbacks = new();
        private bool _inputClosed;
        private bool _aborted;
        private readonly object _lock = new object();
        private readonly VPetLLM _plugin;
        private readonly PluginTakeoverManager _takeoverManager = new PluginTakeoverManager();

        // 命令批处理器
        private CommandBatcher _commandBatcher;
        // 中断丢弃日志只打一次的标记（上游是逐字符投喂）
        private bool _interruptLogged;
        private bool _oldFormatWarned;
        private bool _useBatching = false;
        private int _batchWindowMs = 100;
        // 唯一可能延伸到下一片的接管请求从最后一个 '<' 开始。
        private int _pluginScanFrom;

        private static readonly Regex PluginBeginRegex = new(
            @"<\|\s*plugin\s*_begin\s*\|>\s*(\w+)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // 存活实例登记表。处理器是各 Provider / TalkBox 按请求现场 new 出来的局部对象，
        // 外面拿不到引用，中断时没法逐个通知；用弱引用登记既能广播中断，又不会把
        // 已经用完的处理器钉在内存里。
        private static readonly List<WeakReference<StreamingCommandProcessor>> _liveProcessors = new();
        private static readonly object _liveLock = new object();

        public StreamingCommandProcessor(Action<string> onCompleteCommand, VPetLLM plugin = null)
            : this(plugin)
        {
            _onCompleteCommand = onCompleteCommand;
        }

        public StreamingCommandProcessor(Func<string, Task> onCompleteCommand, VPetLLM plugin = null)
            : this(plugin)
        {
            _onCompleteCommandAsync = onCompleteCommand;
        }

        private StreamingCommandProcessor(VPetLLM plugin)
        {
            _plugin = plugin;

            lock (_liveLock)
            {
                // 顺手清掉已被回收的登记项，避免表随会话数无限增长
                _liveProcessors.RemoveAll(w => !w.TryGetTarget(out _));
                _liveProcessors.Add(new WeakReference<StreamingCommandProcessor>(this));
            }

            // 从设置中读取批处理配置
            InitializeBatching();
        }

        /// <summary>
        /// 中断所有存活的处理器：清空命令队列、结束插件接管。
        /// </summary>
        public static async Task AbortAllAsync()
        {
            List<StreamingCommandProcessor> targets = new();
            lock (_liveLock)
            {
                foreach (var weak in _liveProcessors)
                {
                    if (weak.TryGetTarget(out var processor))
                        targets.Add(processor);
                }
                _liveProcessors.RemoveAll(w => !w.TryGetTarget(out _));
            }

            await Task.WhenAll(targets.Select(async processor =>
            {
                try
                {
                    await processor.AbortAsync();
                }
                catch (Exception ex)
                {
                    Logger.Log($"StreamingCommandProcessor: 中断处理器失败: {ex.Message}");
                }
            })).ConfigureAwait(false);
        }

        /// <summary>
        /// 初始化批处理配置
        /// </summary>
        private void InitializeBatching()
        {
            var pluginInstance = _plugin ?? VPetLLM.Instance;
            _useBatching = pluginInstance?.Settings?.EnableStreamingBatch ?? false;
            _batchWindowMs = pluginInstance?.Settings?.StreamingBatchWindowMs ?? 100;

            if (_useBatching)
            {
                _commandBatcher = new CommandBatcher(_batchWindowMs, OnBatchReady);
                Logger.LogVerbose($"StreamingCommandProcessor: 批处理模式已启用，窗口: {_batchWindowMs}ms");
            }
        }

        /// <summary>
        /// 批处理回调 - 处理一批命令
        /// </summary>
        private void OnBatchReady(List<string> commands)
        {
            if (commands is null || commands.Count == 0) return;

            Logger.LogVerbose($"StreamingCommandProcessor: 批处理回调，命令数: {commands.Count}");

            // 将命令添加到队列
            lock (_lock)
            {
                if (_aborted) return;
                foreach (var command in commands)
                {
                    _commandQueue.Enqueue(command);
                }
                if (!_isProcessing)
                {
                    _isProcessing = true;
                    _dispatchTask = Task.Run(ProcessQueueAsync);
                }
            }
        }

        /// <summary>
        /// 添加新的文本片段并检测完整的命令
        /// 优先检测接管请求，确保流式接管能够正常工作
        /// </summary>
        public void AddChunk(string chunk)
        {
            if (string.IsNullOrEmpty(chunk))
                return;

            if (InterruptManager.IsInterrupted)
            {
                if (!_interruptLogged)
                {
                    _interruptLogged = true;
                    Logger.Log("StreamingCommandProcessor: 已中断，丢弃后续片段");
                }
                return;
            }

            lock (_lock)
            {
                if (_inputClosed) return;
                _incomingChunks.Enqueue(chunk);
                if (_pumpRunning)
                    return;
                _pumpRunning = true;
            }

            _ = PumpChunksAsync();
        }

        private async Task PumpChunksAsync()
        {
            while (true)
            {
                string chunk;
                lock (_lock)
                {
                    if (_incomingChunks.Count == 0)
                    {
                        _pumpRunning = false;
                        _pumpDrained?.TrySetResult();
                        _pumpDrained = null;
                        return;
                    }
                    chunk = _incomingChunks.Dequeue();
                }
                try
                {
                    await ProcessIncomingChunkAsync(chunk).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.Log($"StreamingCommandProcessor: AddChunk error: {ex.Message}");
                }
            }
        }

        private async Task ProcessIncomingChunkAsync(string chunk)
        {
            if (InterruptManager.IsInterrupted)
                return;

            if (_takeoverManager.IsTakingOver)
            {
                await _takeoverManager.ProcessChunkAsync(chunk).ConfigureAwait(false);
                return;
            }

            (int Start, int End, string Name)? takeover;
            lock (_lock)
            {
                if (_aborted) return;
                _buffer.Write(chunk.AsSpan());
                takeover = FindPluginLocked(chunk);

                // 纯正文无需第二次进锁。扫描范围包含上次留下的 '<' 或 '['，不能只看本片。
                if (takeover is null && _commandStart < 0 && _buffer.WrittenSpan[_commandScanFrom..].IndexOfAny('<', '[') < 0)
                {
                    _commandScanFrom = _buffer.WrittenCount;
                    return;
                }
            }

            if (takeover is { } plugin && await TryBeginPluginTakeoverAsync(plugin).ConfigureAwait(false))
                return;

            ProcessCompleteCommands();
        }

        private (int Start, int End, string Name)? FindPluginLocked(string chunk)
        {
            if (_plugin is null) return null;

            var text = _buffer.WrittenSpan;
            var from = _pluginScanFrom;
            int previousLength = text.Length - chunk.Length;
            int lastOpen = chunk.LastIndexOf('<');
            if (lastOpen >= 0)
                _pluginScanFrom = previousLength + lastOpen;
            else if (from == previousLength)
            {
                _pluginScanFrom = text.Length;
                return null;
            }

            var matches = PluginBeginRegex.EnumerateMatches(text[from..]);
            if (!matches.MoveNext())
            {
                // 排除裸 '<' 和普通标记。若 '>' 后已有非空白字符却仍未匹配，后续正文也无法补全它。
                var tail = text[_pluginScanFrom..];
                int endTag = tail.IndexOf('>');
                if ((tail.Length >= 2 && (tail[1] != '|' || tail[2..].TrimStart() is [not 'p', ..])) ||
                    (endTag >= 0 && !tail[(endTag + 1)..].TrimStart().IsEmpty))
                    _pluginScanFrom = text.Length;
                return null;
            }

            int start = from + matches.Current.Index;
            int end = start + matches.Current.Length;
            var match = text[start..end];
            return (start, end, match[(match.IndexOf('>') + 1)..].TrimStart().ToString());
        }

        private async Task<bool> TryBeginPluginTakeoverAsync((int Start, int End, string Name) match)
        {
            var pluginName = match.Name;
            var plugin = _plugin?.Plugins.Find(p =>
                p.Name.Replace(" ", "_").Equals(pluginName, StringComparison.OrdinalIgnoreCase) &&
                p is IPluginTakeover takeover && takeover.SupportsTakeover);

            string pluginContent;
            lock (_lock)
            {
                if (_aborted || match.End > _buffer.WrittenCount) return false;
                if (plugin is not IPluginTakeover)
                {
                    // 名字贴着片尾时可能还没传完。仅越过已终结的未知名字，保留之后的 '<'。
                    if (match.End < _buffer.WrittenCount && _pluginScanFrom < match.End)
                        _pluginScanFrom = _buffer.WrittenCount;
                    return false;
                }
                pluginContent = _buffer.WrittenSpan[match.Start..].ToString();
            }

            Logger.Log($"StreamingCommandProcessor: 检测到支持接管的插件 {pluginName}，准备启动接管");

            await _takeoverManager.ProcessChunkAsync(pluginContent).ConfigureAwait(false);
            if (!_takeoverManager.IsTakingOver)
                return false;

            lock (_lock)
            {
                if (_aborted || match.End > _buffer.WrittenCount) return true;
                // ResetWrittenCount 不清零，直接保留插件之前的字符。跨片接管可能截断待解析的标签。
                _buffer.ResetWrittenCount();
                _buffer.Advance(match.Start);
                int lastOpen = _buffer.WrittenSpan.LastIndexOf('<');
                _pluginScanFrom = lastOpen < 0 ? match.Start : lastOpen;
                int pending = _commandStart < 0 ? _commandScanFrom : _commandStart;
                ResetCommandScan(Math.Min(match.Start, pending));
            }

            Logger.Log($"StreamingCommandProcessor: 插件 {_takeoverManager.CurrentTakeoverPlugin} 开始接管");
            return true;
        }

        /// <summary>
        /// 获取当前累积的完整文本
        /// </summary>
        public string GetFullText()
        {
            lock (_lock)
            {
                return _buffer.WrittenSpan.ToString();
            }
        }

        /// <summary>
        /// 处理所有已完整接收的命令
        /// 只支持新格式: <|command_type_begin|> ... <|command_type_end|>
        /// </summary>
        private void ProcessCompleteCommands()
        {
            List<string>? found = null;

            lock (_lock)
            {
                var text = _buffer.WrittenSpan;

                if (!_oldFormatWarned && text[Math.Max(0, _commandScanFrom - 1)..].Contains("[:", StringComparison.Ordinal))
                {
                    _oldFormatWarned = true;
                    Logger.Log("StreamingCommandProcessor: 警告 - 检测到旧格式命令 [:，已弃用。请使用新格式: <|command_type_begin|> ... <|command_type_end|>");
                }

                while (_commandScanFrom < text.Length)
                {
                    if (_commandStart < 0)
                    {
                        if (!TryConsumeMarker(text, "<|")) break;
                        _commandStart = _commandScanFrom - 2;
                    }

                    if (_closingTag is null)
                    {
                        const string begin = "_begin|>";
                        if (!TryConsumeMarker(text, begin)) break;
                        var type = text[(_commandStart + 2)..(_commandScanFrom - begin.Length)].Trim();
                        _closingTag = string.Concat("<|", type, "_end|>");
                    }

                    if (!TryConsumeMarker(text, _closingTag)) break;
                    var command = text[_commandStart.._commandScanFrom].ToString();
                    (found ??= new()).Add(command);
                    ResetCommandScan(_commandScanFrom);
                }
            }

            if (found is null) return;

            if (Logger.VerboseEnabled)
            {
                foreach (var command in found)
                {
                    var type = command.AsSpan(2, command.IndexOf("_begin|>", 2, StringComparison.Ordinal) - 2).Trim();
                    Logger.LogVerbose($"StreamingCommandProcessor: 检测到完整命令类型: {type}, 格式: 新格式, 命令: {command[..Math.Min(command.Length, 100)]}...");
                }
            }

            if (_useBatching && _commandBatcher is not null)
            {
                foreach (var fullCommand in found)
                {
                    _commandBatcher.AddCommand(fullCommand);
                }
                return;
            }

            OnBatchReady(found);
        }

        /// <summary>
        /// 未找到完整标记时，下一片最多回看标记长度减一的重叠部分，避免从命令开头重扫正文。
        /// </summary>
        private bool TryConsumeMarker(ReadOnlySpan<char> text, string marker)
        {
            int offset = text[_commandScanFrom..].IndexOf(marker, StringComparison.Ordinal);
            if (offset < 0)
            {
                _commandScanFrom = Math.Max(_commandScanFrom, text.Length - marker.Length + 1);
                return false;
            }
            _commandScanFrom += offset + marker.Length;
            return true;
        }

        private void ResetCommandScan(int from)
        {
            _commandScanFrom = from;
            _commandStart = -1;
            _closingTag = null;
        }

        /// <summary>
        /// 异步处理命令队列，确保命令按顺序执行
        /// </summary>
        private async Task ProcessQueueAsync()
        {
            try
            {
                var pluginInstance = _plugin ?? VPetLLM.Instance;

                while (true)
                {
                    string command;

                    // 中断：队列里还没执行的命令（很可能包含 plugin/tool）直接丢弃，
                    // 不要一条条空转过去 —— 空转本身还会带着每条命令的等待逻辑
                    if (InterruptManager.IsInterrupted)
                    {
                        lock (_lock)
                        {
                            var dropped = _commandQueue.Count;
                            _commandQueue.Clear();
                            _isProcessing = false;
                            if (dropped > 0)
                                Logger.Log($"StreamingCommandProcessor: 已中断，丢弃 {dropped} 条未执行命令");
                        }
                        break;
                    }

                    lock (_lock)
                    {
                        if (_commandQueue.Count == 0)
                        {
                            // 队列空只代表当前分片已派发。消息和语音各自结束会话，调度器等待整轮输出后收尾。
                            // 在这里延迟重置侧栏会跨过下一次请求，误清它的忙碌状态。
                            _isProcessing = false;
                            break;
                        }
                        command = _commandQueue.Dequeue();
                    }

                    bool isLiveMode = pluginInstance?.Settings?.EnableLiveMode ?? false;
                    try
                    {
                        if (_onCompleteCommandAsync is not null)
                        {
                            var callback = _onCompleteCommandAsync(command);
                            if (isLiveMode)
                            {
                                lock (_lock) _liveCallbacks.Add(callback);
                            }
                            else
                                await callback.ConfigureAwait(false);
                        }
                        else
                        {
                            _onCompleteCommand?.Invoke(command);
                            if (!isLiveMode)
                                await WaitForCommandCompleteAsync(command).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"StreamingCommandProcessor: 命令处理失败: {ex.Message}");
                    }
                }
            }
            catch
            {
                lock (_lock)
                {
                    _isProcessing = false;
                }
            }
        }

        /// <summary>
        /// 智能等待命令执行完成
        /// </summary>
        private async Task WaitForCommandCompleteAsync(string command)
        {
            Logger.LogVerbose($"StreamingCommandProcessor.WaitForCommandCompleteAsync: 进入方法，命令: {command}");

            if (string.IsNullOrEmpty(command))
            {
                await InterruptManager.Delay(50).ConfigureAwait(false);
                return;
            }

            // 获取命令类型
            var match = Regex.Match(command, @"<\|\s*(\w+)\s*_begin\s*\|>");
            if (!match.Success)
            {
                await InterruptManager.Delay(50).ConfigureAwait(false);
                return;
            }
            
            var commandType = match.Groups[1].Value.ToLower();
            Logger.LogVerbose($"StreamingCommandProcessor.WaitForCommandCompleteAsync: 命令类型: {commandType}");

            var pluginInstance = _plugin ?? VPetLLM.Instance;

            // 对于plugin和tool命令，使用特殊的等待逻辑
            if (commandType == "plugin" || commandType == "tool")
            {
                Logger.LogVerbose($"StreamingCommandProcessor: 检测到{commandType}命令，使用特殊等待逻辑");
                await WaitForPluginCommandAsync().ConfigureAwait(false);
                Logger.LogVerbose($"StreamingCommandProcessor: {commandType}命令等待完成");
                return;
            }

            // 等待 SmartMessageProcessor 完成当前命令的处理
            if (pluginInstance?.TalkBox?.MessageProcessor is not null)
            {
                int maxWaitTime = 30000;
                int checkInterval = 150;  // 优化：增加轮询间隔从 50ms 改到 150ms，减少 CPU 唤醒
                int elapsedTime = 0;
                int startWaitTime = 0;

                // 等待消息开始处理
                while (!pluginInstance.TalkBox.MessageProcessor.IsProcessing && !InterruptManager.IsInterrupted && startWaitTime < 1000)
                {
                    await InterruptManager.Delay(100).ConfigureAwait(false);  // 优化：50ms → 100ms
                    startWaitTime += 100;
                }

                // 等待 FloatingSidebarManager 的活动会话结束（包括音频播放）
                while (pluginInstance.FloatingSidebarManager?.ActiveSessionCount > 0 && !InterruptManager.IsInterrupted && elapsedTime < maxWaitTime)
                {
                    await InterruptManager.Delay(checkInterval).ConfigureAwait(false);
                    elapsedTime += checkInterval;
                }
            }
            else
            {
                // 如果无法访问 MessageProcessor，使用传统的等待策略
                Logger.LogVerbose("StreamingCommandProcessor: 无法访问 MessageProcessor，使用传统等待策略");

                switch (commandType)
                {
                    case "say":
                    case "talk":
                        await InterruptManager.Delay(500).ConfigureAwait(false);
                        break;
                    case "action":
                    case "move":
                        await InterruptManager.Delay(300).ConfigureAwait(false);
                        break;
                    case "buy":
                    case "happy":
                    case "health":
                    case "exp":
                        await InterruptManager.Delay(100).ConfigureAwait(false);
                        break;
                    case "plugin":
                    case "tool":
                        await InterruptManager.Delay(800).ConfigureAwait(false);
                        break;
                    default:
                        await InterruptManager.Delay(30).ConfigureAwait(false);
                        break;
                }
            }
        }

        /// <summary>
        /// 智能等待 plugin/tool 命令完成（替代硬编码延迟）
        /// </summary>
        private async Task WaitForPluginCommandAsync()
        {
            var pluginInstance = _plugin ?? VPetLLM.Instance;
            int elapsedTime = 0;
            int maxWaitTime = 3000;
            int pollInterval = 100;  // 增加轮询间隔，减少 CPU 唤醒

            // 等待 ActiveSessionCount 变为 0（命令完成）
            while (pluginInstance?.FloatingSidebarManager?.ActiveSessionCount > 0 && !InterruptManager.IsInterrupted && elapsedTime < maxWaitTime)
            {
                await InterruptManager.Delay(pollInterval).ConfigureAwait(false);
                elapsedTime += pollInterval;
            }

            // 如果无法访问 SessionCount，用保守的固定延迟
            if (pluginInstance?.FloatingSidebarManager == null)
            {
                await InterruptManager.Delay(800).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// 中断：丢弃缓冲区和未执行的命令，并结束可能正在进行的插件接管。
        /// 与 <see cref="Reset"/> 的区别只在于会把接管中的插件也收掉。
        /// </summary>
        public async Task AbortAsync()
        {
            int dropped;
            Task pump;
            lock (_lock)
            {
                dropped = _commandQueue.Count;
                _buffer.Clear();
                ResetCommandScan(0);
                _pluginScanFrom = 0;
                _incomingChunks.Clear();
                _commandQueue.Clear();
                _aborted = true;
                _inputClosed = true;
                pump = PumpDrainedLocked();
            }

            _commandBatcher?.Clear();
            await pump.ConfigureAwait(false);

            if (_takeoverManager.IsTakingOver)
            {
                var pluginName = _takeoverManager.CurrentTakeoverPlugin;
                try
                {
                    await _takeoverManager.ForceEndTakeoverAsync();
                    Logger.Log($"StreamingCommandProcessor: 中断时已结束插件接管: {pluginName}");
                }
                catch (Exception ex)
                {
                    Logger.Log($"StreamingCommandProcessor: 结束插件接管失败: {ex.Message}");
                    _takeoverManager.Reset();
                }
            }

            Logger.Log($"StreamingCommandProcessor: 已中断，丢弃 {dropped} 条待处理命令");
        }

        /// <summary>
        /// 重置处理器状态
        /// </summary>
        public void Reset()
        {
            lock (_lock)
            {
                _buffer.Clear();
                ResetCommandScan(0);
                _pluginScanFrom = 0;
                _incomingChunks.Clear();
                _commandQueue.Clear();
                _aborted = false;
                _inputClosed = false;
                _completion = null;
            }
            _takeoverManager.Reset();
            _commandBatcher?.Clear();
        }

        /// <summary>
        /// 刷新批处理器
        /// </summary>
        public void FlushBatch()
        {
            _commandBatcher?.Flush();
        }

        /// <summary>
        /// 设置批处理配置
        /// </summary>
        public void SetBatchingConfig(bool enabled, int windowMs = 100)
        {
            _useBatching = enabled;
            _batchWindowMs = windowMs;

            if (enabled && _commandBatcher is null)
            {
                _commandBatcher = new CommandBatcher(windowMs, OnBatchReady);
                Logger.LogVerbose($"StreamingCommandProcessor: 批处理模式已启用，窗口: {windowMs}ms");
            }
            else if (!enabled && _commandBatcher is not null)
            {
                _commandBatcher.Flush();
                _commandBatcher.Dispose();
                _commandBatcher = null;
                Logger.LogVerbose("StreamingCommandProcessor: 批处理模式已禁用");
            }
        }

        /// <summary>
        /// 获取接管管理器
        /// </summary>
        public PluginTakeoverManager TakeoverManager => _takeoverManager;

        /// <summary>
        /// 是否启用批处理
        /// </summary>
        public bool IsBatchingEnabled => _useBatching;

        /// <summary>将已经收齐的多命令回复交给与流式输入相同的队列。</summary>
        public void AddCompleteMessage(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (!PluginBeginRegex.IsMatch(text))
            {
                AddChunk(text);
                return;
            }

            // 接管插件按分片判断何时结束。保持原来的边界，避免把后续命令当成插件的初始参数。
            foreach (char c in text)
            {
                if (InterruptManager.IsInterrupted) break;
                AddChunk(c.ToString());
            }
        }

        /// <summary>
        /// 添加文本片段（用于统一流式处理）
        /// </summary>
        public void AddText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return;

            AddChunk(text);
        }

        /// <summary>
        /// 完成文本输入（用于统一流式处理）
        /// </summary>
        public void Complete() => _ = CompleteAsync();

        public Task CompleteAsync()
        {
            lock (_lock)
            {
                _inputClosed = true;
                return _completion ??= Task.Run(DrainAsync);
            }
        }

        private Task PumpDrainedLocked() => _pumpRunning
            ? (_pumpDrained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task
            : Task.CompletedTask;

        private async Task DrainAsync()
        {
            Task pump;
            lock (_lock) pump = PumpDrainedLocked();
            await pump.ConfigureAwait(false);
            ProcessCompleteCommands();
            _commandBatcher?.Flush();

            Task dispatch;
            lock (_lock) dispatch = _dispatchTask;
            await dispatch.ConfigureAwait(false);

            Task[] liveCallbacks;
            lock (_lock)
            {
                liveCallbacks = _liveCallbacks.ToArray();
                _liveCallbacks.Clear();
            }
            await Task.WhenAll(liveCallbacks).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => new(CompleteAsync());
    }
}
