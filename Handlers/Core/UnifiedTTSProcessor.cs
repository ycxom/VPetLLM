using TTSServiceType = VPetLLM.Utils.Audio.TTSService;

namespace VPetLLM.Handlers.Core
{
    /// <summary>
    /// 统一的TTS处理器 - 整合所有内置TTS的下载、缓存、播放逻辑
    /// 
    /// 职责：
    /// 1. 管理TTS音频下载（第一个立即下载，其余按需下载）
    /// 2. 智能预下载策略（播放音频N时，自动下载音频N+1）
    /// 3. 音频缓存管理（避免重复下载，自动清理）
    /// 
    /// 使用流程：
    /// 可选批次模式：StartBatchDownload() → 启动第一个下载
    /// SmartMessageProcessor → GetAudioAsync() → 获取音频（等待下载完成）
    /// SmartMessageProcessor → OnAudioPlayStart() → 触发下一个预下载
    /// </summary>
    public class UnifiedTTSProcessor
    {
        private readonly TTSServiceType _ttsService;
        private readonly Dictionary<string, AudioCacheEntry> _audioCache = new();
        private readonly Dictionary<string, Task<string?>> _downloads = new();
        private readonly object _lock = new object();
        
        private List<string>? _currentBatchTexts = null;
        private int _currentPlayingIndex = -1;
        
        private const int MAX_CACHE_SIZE = 20;
        private const int DOWNLOAD_TIMEOUT_MS = 30000;

        public UnifiedTTSProcessor(TTSServiceType ttsService)
        {
            _ttsService = ttsService ?? throw new ArgumentNullException(nameof(ttsService));
            Logger.Log("UnifiedTTSProcessor: 初始化完成");
        }

        #region 公共接口

        /// <summary>
        /// 开始批次下载
        /// 立即启动第一个音频的下载
        /// </summary>
        public Task<string?> StartBatchDownload(List<string> texts)
        {
            if (texts is null || texts.Count == 0)
                return Task.FromResult<string?>(null);

            lock (_lock)
            {
                _currentBatchTexts = texts;
                _currentPlayingIndex = -1;
            }

            Logger.Log($"UnifiedTTSProcessor: 开始批次下载，共 {texts.Count} 个文本");
            return GetOrDownloadAsync(texts[0], 0);
        }

        /// <summary>
        /// 获取音频文件（由 SmartMessageProcessor 调用）
        /// 等待下载完成或立即启动下载
        /// </summary>
        public async Task<string?> GetAudioAsync(string text, int index)
        {
            var path = await GetOrDownloadAsync(text, index, limitWaitForExisting: true).ConfigureAwait(false);
            // 下载期间切换静音时也由消息处理器走完整的无语音气泡和动画流程。
            return path is not null && !_ttsService.IsHostMuted() ? path : null;
        }

        /// <summary>
        /// 通知开始播放（触发下一个音频预下载）
        /// </summary>
        public void OnAudioPlayStart(int index)
        {
            string nextText;
            lock (_lock)
            {
                _currentPlayingIndex = index;
                
                // 检查是否有下一个音频
                if (_currentBatchTexts is null || index + 1 >= _currentBatchTexts.Count)
                    return;
                
                nextText = _currentBatchTexts[index + 1];
            }

            _ = GetOrDownloadAsync(nextText, index + 1);
        }

        /// <summary>
        /// 通知播放完成
        /// </summary>
        public void OnAudioPlayComplete(int index)
        {
            Logger.Log($"UnifiedTTSProcessor: 音频 #{index} 播放完成");
        }

        /// <summary>
        /// 重置状态（新批次开始时调用）
        /// </summary>
        public void Reset()
        {
            lock (_lock)
            {
                _currentBatchTexts = null;
                _currentPlayingIndex = -1;
                Logger.Log("UnifiedTTSProcessor: 状态已重置");
            }
        }

        /// <summary>
        /// 清理所有缓存
        /// </summary>
        public void ClearCache()
        {
            lock (_lock)
            {
                foreach (var entry in _audioCache.Values)
                {
                    DeleteAudioFile(entry.AudioFilePath);
                }
                
                _audioCache.Clear();
                _downloads.Clear();
                Logger.Log("UnifiedTTSProcessor: 缓存已清理");
            }
        }

        #endregion

        #region 内部实现

        /// <summary>
        /// 按需获取和批次预下载共享同一份缓存。播放后临时文件会被删除，命中前需确认路径仍有效。
        /// </summary>
        private Task<string?> GetOrDownloadAsync(string text, int index, bool limitWaitForExisting = false)
        {
            if (string.IsNullOrWhiteSpace(text) || _ttsService.IsHostMuted()) return Task.FromResult<string?>(null);

            // 两个字典仅属于当前处理器，服务实例固定，直接用原文作键即可。
            TaskCompletionSource<string?> completion;
            lock (_lock)
            {
                if (_audioCache.TryGetValue(text, out var cached))
                {
                    if (File.Exists(cached.AudioFilePath))
                    {
                        cached.LastAccessTime = DateTime.Now;
                        return Task.FromResult(cached.AudioFilePath);
                    }
                    _audioCache.Remove(text);
                }

                if (_downloads.TryGetValue(text, out var pending))
                    return limitWaitForExisting ? WaitForDownloadAsync(pending, index) : pending;

                // 必须先登记再调用提供商。即使提供商同步返回或重入，也只有一个请求负责下载。
                completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _downloads.Add(text, completion.Task);
            }

            return DownloadAudioAsync(text, index, completion);
        }

        private static async Task<string?> WaitForDownloadAsync(Task<string?> pending, int index)
        {
            try
            {
                // 等待者只接收这一次的结果，失败留给下一次独立请求重试。
                var path = await pending.WaitAsync(TimeSpan.FromMilliseconds(DOWNLOAD_TIMEOUT_MS)).ConfigureAwait(false);
                return File.Exists(path) ? path : null;
            }
            catch (TimeoutException)
            {
                Logger.Log($"UnifiedTTSProcessor: 音频下载超时 #{index}");
                return null;
            }
        }

        private async Task<string?> DownloadAudioAsync(string text, int index, TaskCompletionSource<string?> completion)
        {
            string? path = null;
            try
            {
                Logger.Log($"UnifiedTTSProcessor: 开始下载音频 #{index}: {Truncate(text, 30)}");
                var audioFile = await _ttsService.DownloadTTSAudioAsync(text).ConfigureAwait(false);
                if (File.Exists(audioFile)) path = audioFile;
                else Logger.Log($"UnifiedTTSProcessor: 音频下载失败 #{index}");
            }
            catch (Exception ex)
            {
                Logger.Log($"UnifiedTTSProcessor: 音频下载异常 #{index}: {ex.Message}");
            }
            finally
            {
                CompleteDownload(text, path, completion);
            }

            return path;
        }

        private void CompleteDownload(string text, string? path, TaskCompletionSource<string?> completion)
        {
            string? evicted = null;
            lock (_lock)
            {
                // ClearCache 期间旧下载仍可完成，但不得覆盖同一句话的新请求。
                if (_downloads.TryGetValue(text, out var current) && current == completion.Task)
                {
                    _downloads.Remove(text);
                    if (path is not null)
                    {
                        if (_audioCache.Count >= MAX_CACHE_SIZE)
                        {
                            var oldest = _audioCache.Values.MinBy(e => e.LastAccessTime)!;
                            _audioCache.Remove(oldest.CacheKey);
                            evicted = oldest.AudioFilePath;
                        }

                        var now = DateTime.Now;
                        _audioCache.Add(text, new AudioCacheEntry
                        {
                            Text = text,
                            CacheKey = text,
                            AudioFilePath = path,
                            IsDownloaded = true,
                            CreatedTime = now,
                            LastAccessTime = now
                        });
                    }
                }
                completion.SetResult(path);
            }

            DeleteAudioFile(evicted);
        }

        /// <summary>
        /// 删除音频文件
        /// </summary>
        private void DeleteAudioFile(string? filePath)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                return;
            
            try
            {
                File.Delete(filePath);
            }
            catch { }
        }

        /// <summary>
        /// 截断文本用于日志
        /// </summary>
        private string Truncate(string text, int maxLength)
        {
            if (text.Length <= maxLength)
                return text;
            
            return text.Substring(0, maxLength) + "...";
        }

        #endregion
    }

    /// <summary>
    /// 音频缓存条目
    /// </summary>
    public class AudioCacheEntry
    {
        public string Text { get; set; } = string.Empty;
        public string CacheKey { get; set; } = string.Empty;
        public string? AudioFilePath { get; set; }
        public bool IsDownloaded { get; set; }
        public Task<string?>? DownloadTask { get; set; }
        public DateTime CreatedTime { get; set; }
        public DateTime LastAccessTime { get; set; }
    }
}
