using System.Diagnostics;

namespace VPetLLM.Infrastructure.Logging
{
    /// <summary>
    /// 结构化日志记录器实现
    /// </summary>
    public class StructuredLogger : IStructuredLogger, IDisposable
    {
        private readonly LoggingConfiguration _configuration;
        private readonly Queue<LogEntry> _logQueue = new();
        private readonly Queue<LogEntry> _memoryBuffer = new();
        private readonly ThreadLocal<Stack<object>> _scopes = new(() => new Stack<object>());
        private readonly object _flushLock = new();
        private Timer? _flushTimer;
        private string? _logFilePath;
        private volatile bool _disposed;

        public StructuredLogger(LoggingConfiguration configuration = null)
        {
            _configuration = configuration ?? new LoggingConfiguration();
        }

        public void LogTrace(string message, object context = null)
        {
            Log(LogLevel.Trace, message, null, context);
        }

        public void LogDebug(string message, object context = null)
        {
            Log(LogLevel.Debug, message, null, context);
        }

        public void LogInformation(string message, object context = null)
        {
            Log(LogLevel.Information, message, null, context);
        }

        public void LogWarning(string message, object context = null)
        {
            Log(LogLevel.Warning, message, null, context);
        }

        public void LogError(Exception exception, string message, object context = null)
        {
            Log(LogLevel.Error, message, exception, context);
        }

        public void LogError(string message, object context = null)
        {
            Log(LogLevel.Error, message, null, context);
        }

        public void LogCritical(Exception exception, string message, object context = null)
        {
            Log(LogLevel.Critical, message, exception, context);
        }

        public void LogCritical(string message, object context = null)
        {
            Log(LogLevel.Critical, message, null, context);
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return logLevel >= _configuration.MinimumLevel;
        }

        public IDisposable BeginScope<TState>(TState state)
        {
            if (state is null)
                throw new ArgumentNullException(nameof(state));

            var scopes = _scopes.Value!;
            scopes.Push(state);
            return new LogScope(() => scopes.Pop());
        }

        private void Log(LogLevel level, string message, Exception exception, object context)
        {
            // 宿主默认没有配置输出目标。此时不生成日志条目，也不反射读取上下文。
            var targets = _configuration.Targets;
            if (_disposed || !IsEnabled(level) || targets is not { Count: > 0 })
                return;

            var logEntry = new LogEntry
            {
                Level = level,
                Message = message,
                Exception = exception,
                Source = GetCallerInfo(),
                ThreadId = Thread.CurrentThread.ManagedThreadId
            };

            // 添加上下文信息
            if (context is not null)
            {
                AddContextToLogEntry(logEntry, context);
            }

            // 添加异常上下文
            if (exception is not null)
            {
                AddExceptionContext(logEntry, exception);
            }

            lock (_logQueue)
            {
                if (_disposed)
                    return;

                if (_configuration.IncludeScopes && _scopes.Value is { Count: > 0 } scopes)
                    logEntry.Scopes.AddRange(scopes.Reverse());

                // 内存目标直接写入缓冲区，只有其余目标才需要后台刷新。
                if (targets.Contains(LogTarget.Memory))
                {
                    _memoryBuffer.Enqueue(logEntry);
                    int limit = Math.Max(0, _configuration.MaxLogEntries);
                    while (_memoryBuffer.Count > limit)
                        _memoryBuffer.Dequeue();
                }

                if (!targets.Exists(static target => target != LogTarget.Memory))
                    return;

                if (_configuration.EnableAsyncLogging)
                {
                    _logQueue.Enqueue(logEntry);
                    if (_logQueue.Count == 1)
                    {
                        _flushTimer ??= new Timer(FlushLogs);
                        _flushTimer.Change(1000, Timeout.Infinite);
                    }
                    return;
                }
            }

            WriteLogEntry(logEntry);
        }

        private void AddContextToLogEntry(LogEntry logEntry, object context)
        {
            try
            {
                if (context is Dictionary<string, object> dict)
                {
                    foreach (var kvp in dict)
                    {
                        logEntry.Context[kvp.Key] = kvp.Value;
                    }
                }
                else
                {
                    // 使用反射获取对象属性
                    var properties = context.GetType().GetProperties();
                    foreach (var property in properties)
                    {
                        try
                        {
                            var value = property.GetValue(context);
                            logEntry.Context[property.Name] = value;
                        }
                        catch
                        {
                            // 忽略无法访问的属性
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logEntry.Context["ContextError"] = $"Failed to serialize context: {ex.Message}";
            }
        }

        private void AddExceptionContext(LogEntry logEntry, Exception exception)
        {
            logEntry.Context["ExceptionType"] = exception.GetType().Name;
            logEntry.Context["ExceptionMessage"] = exception.Message;

            if (_configuration.IncludeStackTrace)
            {
                logEntry.Context["StackTrace"] = exception.StackTrace;
            }

            if (exception.InnerException is not null)
            {
                logEntry.Context["InnerException"] = exception.InnerException.Message;
            }

            // 添加异常数据
            if (exception.Data.Count > 0)
            {
                var exceptionData = new Dictionary<string, object>();
                foreach (var key in exception.Data.Keys)
                {
                    exceptionData[key.ToString()] = exception.Data[key];
                }
                logEntry.Context["ExceptionData"] = exceptionData;
            }
        }

        private string GetCallerInfo()
        {
            // 每条日志走 StackTrace(true) 会在启动和健康检查路径上造成明显 CPU 开销
            return string.Empty;
        }

        private void FlushLogs(object? state)
        {
            // 保持批次和关停写出的顺序。队列锁仅覆盖出队和调度，写入期间仍可接收新日志。
            lock (_flushLock)
            {
                LogEntry[] batch;
                lock (_logQueue)
                {
                    if (_disposed)
                        return;

                    batch = new LogEntry[Math.Min(_logQueue.Count, 100)];
                    for (int i = 0; i < batch.Length; i++)
                        batch[i] = _logQueue.Dequeue();

                    if (_logQueue.Count > 0)
                        _flushTimer!.Change(1000, Timeout.Infinite);
                }

                foreach (var entry in batch)
                    WriteLogEntry(entry);
            }
        }

        private void WriteLogEntry(LogEntry logEntry)
        {
            try
            {
                foreach (var target in _configuration.Targets)
                {
                    switch (target)
                    {
                        case LogTarget.Console:
                            WriteToConsole(logEntry);
                            break;
                        case LogTarget.File:
                            WriteToFile(logEntry);
                            break;
                        case LogTarget.Debug:
                            WriteToDebug(logEntry);
                            break;
                        case LogTarget.EventLog:
                            WriteToEventLog(logEntry);
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error writing log entry: {ex.Message}");
            }
        }

        private void WriteToConsole(LogEntry logEntry)
        {
            var message = FormatLogEntry(logEntry);

            // 根据日志级别设置控制台颜色
            var originalColor = Console.ForegroundColor;
            try
            {
                Console.ForegroundColor = GetConsoleColor(logEntry.Level);
                Console.WriteLine(message);
            }
            finally
            {
                Console.ForegroundColor = originalColor;
            }
        }

        private void WriteToFile(LogEntry logEntry)
        {
            if (_logFilePath is null)
            {
                var logDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs");
                Directory.CreateDirectory(logDirectory);
                _logFilePath = Path.Combine(logDirectory, $"VPetLLM_{DateTime.Now:yyyyMMdd}.log");
            }

            var jsonEntry = JsonSerializer.Serialize(new
            {
                logEntry.Id,
                logEntry.Timestamp,
                Level = logEntry.Level.ToString(),
                logEntry.Message,
                logEntry.Source,
                logEntry.ThreadId,
                logEntry.Context,
                Exception = logEntry.Exception?.ToString(),
                logEntry.Scopes
            });

            try
            {
                File.AppendAllText(_logFilePath, jsonEntry + Environment.NewLine);
            }
            catch
            {
                // 忽略文件写入异常，避免日志记录本身导致问题
            }
        }

        private void WriteToDebug(LogEntry logEntry)
        {
            var message = FormatLogEntry(logEntry);
            Debug.WriteLine(message);
        }

        private void WriteToEventLog(LogEntry logEntry)
        {
            try
            {
                var eventLogLevel = GetEventLogLevel(logEntry.Level);
                var message = FormatLogEntry(logEntry);

                // 注意：写入事件日志需要管理员权限，这里只是示例
                // 实际使用时可能需要检查权限或使用其他方式
                EventLog.WriteEntry("VPetLLM", message, eventLogLevel);
            }
            catch
            {
                // 忽略事件日志写入异常
            }
        }

        private string FormatLogEntry(LogEntry logEntry)
        {
            var template = _configuration.MessageTemplate;

            var formatted = template
                .Replace("{Timestamp:yyyy-MM-dd HH:mm:ss.fff}", logEntry.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff"))
                .Replace("{Level}", logEntry.Level.ToString().ToUpper())
                .Replace("{Source}", logEntry.Source)
                .Replace("{Message}", logEntry.Message);

            if (logEntry.Exception is not null)
            {
                formatted += Environment.NewLine + logEntry.Exception.ToString();
            }

            if (logEntry.Context.Any())
            {
                var contextJson = JsonSerializer.Serialize(logEntry.Context, new JsonSerializerOptions { WriteIndented = true });
                formatted += Environment.NewLine + "Context: " + contextJson;
            }

            return formatted;
        }

        private ConsoleColor GetConsoleColor(LogLevel level)
        {
            return level switch
            {
                LogLevel.Trace => ConsoleColor.Gray,
                LogLevel.Debug => ConsoleColor.White,
                LogLevel.Information => ConsoleColor.Green,
                LogLevel.Warning => ConsoleColor.Yellow,
                LogLevel.Error => ConsoleColor.Red,
                LogLevel.Critical => ConsoleColor.Magenta,
                _ => ConsoleColor.White
            };
        }

        private EventLogEntryType GetEventLogLevel(LogLevel level)
        {
            return level switch
            {
                LogLevel.Warning => EventLogEntryType.Warning,
                LogLevel.Error => EventLogEntryType.Error,
                LogLevel.Critical => EventLogEntryType.Error,
                _ => EventLogEntryType.Information
            };
        }

        /// <summary>
        /// 获取内存中的日志条目
        /// </summary>
        public IEnumerable<LogEntry> GetMemoryLogs()
        {
            lock (_logQueue)
                return _memoryBuffer.ToArray();
        }

        /// <summary>
        /// 清空内存日志
        /// </summary>
        public void ClearMemoryLogs()
        {
            lock (_logQueue)
                _memoryBuffer.Clear();
        }

        public void Dispose()
        {
            lock (_flushLock)
            {
                lock (_logQueue)
                {
                    if (_disposed)
                        return;

                    _disposed = true;
                    _flushTimer?.Dispose();
                    _scopes.Dispose();
                }

                // 新日志已停止入队，关停时写完所有批次，包括还没到首次刷新时间的日志。
                while (_logQueue.TryDequeue(out var entry))
                    WriteLogEntry(entry);
            }
        }

        /// <summary>
        /// 日志作用域实现
        /// </summary>
        private class LogScope : IDisposable
        {
            private readonly Action _disposeAction;

            public LogScope(Action disposeAction)
            {
                _disposeAction = disposeAction;
            }

            public void Dispose()
            {
                _disposeAction?.Invoke();
            }
        }
    }
}
