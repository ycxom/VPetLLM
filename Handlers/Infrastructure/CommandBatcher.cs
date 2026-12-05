namespace VPetLLM.Handlers.Infrastructure
{
    /// <summary>将窗口内到达的命令按原顺序交给队列。</summary>
    public class CommandBatcher : IDisposable
    {
        private readonly int _batchWindowMs;
        private readonly Action<List<string>> _onBatchReady;
        private readonly List<string> _pendingCommands = new();
        private readonly object _lock = new();
        private readonly object _deliveryLock = new();
        private Timer? _timer;
        private object? _batchId;
        private bool _disposed;

        public CommandBatcher(int batchWindowMs, Action<List<string>> onBatchReady)
        {
            if (batchWindowMs <= 0)
                throw new ArgumentException("批处理窗口时间必须大于0", nameof(batchWindowMs));
            _batchWindowMs = batchWindowMs;
            _onBatchReady = onBatchReady ?? throw new ArgumentNullException(nameof(onBatchReady));
        }

        public void AddCommand(string command)
        {
            if (string.IsNullOrEmpty(command)) return;
            lock (_lock)
            {
                if (_disposed) return;
                _pendingCommands.Add(command);
                if (_timer is null)
                {
                    _batchId = new object();
                    _timer = new Timer(DeliverBatch, _batchId, _batchWindowMs, Timeout.Infinite);
                }
            }
        }

        private void DeliverBatch(object? timerBatchId)
        {
            // Flush must also wait for a timer that already took its batch to hand it off.
            lock (_deliveryLock)
            {
                List<string> batch;
                lock (_lock)
                {
                    if (timerBatchId is not null && timerBatchId != _batchId) return;
                    if (_pendingCommands.Count == 0) return;
                    batch = new List<string>(_pendingCommands);
                    ClearLocked();
                }
                try
                {
                    _onBatchReady(batch);
                }
                catch (Exception ex)
                {
                    Logger.Log($"CommandBatcher: 批处理回调异常: {ex.Message}");
                }
            }
        }

        public void Flush() => DeliverBatch(null);

        public int PendingCount
        {
            get { lock (_lock) return _pendingCommands.Count; }
        }

        public bool HasPendingCommands => PendingCount > 0;

        private void ClearLocked()
        {
            _pendingCommands.Clear();
            _timer?.Dispose();
            _timer = null;
            _batchId = null;
        }

        public void Clear()
        {
            lock (_deliveryLock)
            lock (_lock) ClearLocked();
        }

        public void Dispose()
        {
            lock (_lock) _disposed = true;
            Flush();
        }
    }
}
