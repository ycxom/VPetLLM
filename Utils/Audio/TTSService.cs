using System.Reflection;
using VPetLLMUtils = VPetLLM.Utils.System;

namespace VPetLLM.Utils.Audio
{
    public class TTSService : ITTSService
    {
        private IMediaPlayer? _mediaPlayer;
        // 只在创建服务或更换设置时组合这两个引用。同一轮的提供商和代理取自同一个对象，
        // 设置页原地修改的音量、语音和请求参数仍能在下一次合成时生效。
        private volatile Setting _coreSettings;
        private Setting.TTSSetting TtsSettings => _coreSettings.TTS;
        private readonly object _playbackLock = new object();
        private Task _playbackTail = Task.CompletedTask;
        private int _playbackGeneration;
        internal Func<bool> IsHostMuted { get; init; } = HostVoicePlayer.IsMuted;

        private volatile bool _isServiceUnavailable;

        public bool IsServiceUnavailable => _isServiceUnavailable;

        public event EventHandler<bool>? ServiceAvailabilityChanged;

        private void OnTTSSuccess()
        {
            if (_isServiceUnavailable)
            {
                _isServiceUnavailable = false;
                ServiceAvailabilityChanged?.Invoke(this, false);
            }
        }

        private void OnTTSFailure()
        {
            if (!_isServiceUnavailable)
            {
                _isServiceUnavailable = true;
                ServiceAvailabilityChanged?.Invoke(this, true);
            }
        }

        // 统一TTS系统集成 - 通过依赖注入
        private readonly ITTSDispatcher? _unifiedTTSDispatcher;
        private readonly bool _useUnifiedSystem;

        /// <summary>
        /// 实时检测 VPet TTS 插件状态的委托
        /// </summary>
        private Func<bool>? _checkVPetTTSPluginEnabled;

        public TTSService(Setting.TTSSetting settings, Setting.ProxySetting? proxySettings = null)
        {
            _coreSettings = new Setting(settings, proxySettings);
            _useUnifiedSystem = false;

            // 初始化传统播放器
            InitializePlayer();
        }

        /// <summary>
        /// 构造函数 - 支持统一TTS系统注入
        /// </summary>
        /// <param name="settings">TTS设置</param>
        /// <param name="proxySettings">代理设置</param>
        /// <param name="unifiedTTSDispatcher">统一TTS调度器（可选）</param>
        public TTSService(Setting.TTSSetting settings, Setting.ProxySetting? proxySettings, ITTSDispatcher? unifiedTTSDispatcher)
        {
            _coreSettings = new Setting(settings, proxySettings);
            _unifiedTTSDispatcher = unifiedTTSDispatcher;
            _useUnifiedSystem = _unifiedTTSDispatcher is not null;

            VPetLLMUtils.Logger.Log($"TTSService: 初始化完成，使用统一系统: {_useUnifiedSystem}");

            // 只有在不使用统一系统时才初始化传统播放器
            if (!_useUnifiedSystem)
            {
                InitializePlayer();
            }
        }

        /// <summary>
        /// 设置实时检测 VPet TTS 插件状态的委托
        /// 由 VPetLLM 主类在初始化时设置
        /// </summary>
        public void SetVPetTTSPluginChecker(Func<bool> checker)
        {
            _checkVPetTTSPluginEnabled = checker;
            VPetLLMUtils.Logger.Log("TTS: 已设置 VPet TTS 插件实时检测委托");
        }

        /// <summary>
        /// 实时检测 VPet TTS 插件是否启用
        /// </summary>
        private bool IsVPetTTSPluginEnabled()
        {
            if (_checkVPetTTSPluginEnabled is null)
            {
                return false;
            }

            try
            {
                return _checkVPetTTSPluginEnabled();
            }
            catch (Exception ex)
            {
                VPetLLMUtils.Logger.Log($"TTS: 检测 VPet TTS 插件状态时发生错误: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 获取 VPet TTS 插件是否被检测到（实时检测）
        /// </summary>
        public bool IsVPetTTSPluginDetected => IsVPetTTSPluginEnabled();

        private void InitializePlayer()
        {
            // 用户显式选择宿主播放器：走 Main.PlayVoice，宿主自动保持说话动画到语音结束
            if (TtsSettings.UseHostPlayer && TryCreateHostPlayer("设置启用"))
            {
                return;
            }

            // 使用与 Language.json 相同的方式获取插件目录
            var dllPath = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);

            var mpvExePath = MpvPlayer.GetDefaultExecutablePath();

            if (!File.Exists(mpvExePath))
            {
                // mpv 缺失时降级到宿主播放器，而不是让整个 TTS 不可用
                var executableName = OperatingSystem.IsWindows() ? "mpv.exe" : "mpv";
                if (TryCreateHostPlayer($"{executableName} 未找到"))
                {
                    return;
                }

                var installHint = OperatingSystem.IsWindows()
                    ? $"请将 mpv 文件夹放到插件目录: {dllPath}"
                    : "请安装当前平台的 mpv 并将其加入 PATH";
                var errorMsg = $"{executableName} 未找到！\n{installHint}\n下载: https://mpv.io/installation/";
                VPetLLMUtils.Logger.Log($"TTS: {errorMsg}");
                throw new FileNotFoundException(errorMsg);
            }

            try
            {
                // 使用 mpv 播放器，指定 exe 路径
                _mediaPlayer = new MpvPlayer(mpvExePath);
            }
            catch (Exception ex)
            {
                if (TryCreateHostPlayer($"mpv 初始化失败: {ex.Message}"))
                {
                    return;
                }
                throw new InvalidOperationException($"无法初始化 mpv 播放器: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// 尝试创建宿主播放器（Main.PlayVoice）。宿主不可用时返回 false。
        /// </summary>
        private bool TryCreateHostPlayer(string reason)
        {
            var mainWindow = VPetLLM.Instance?.MW;
            if (mainWindow?.Main is null)
            {
                VPetLLMUtils.Logger.Log($"TTS: 无法使用宿主播放器（宿主不可用），原因: {reason}");
                return false;
            }

#if VPET_AVALONIA
            if (mainWindow.Main.VoicePlayer is null)
            {
                VPetLLMUtils.Logger.Log($"TTS: VPet 宿主没有注册语音播放器，原因: {reason}");
                return false;
            }
#endif
            _mediaPlayer = new HostVoicePlayer(mainWindow);
            VPetLLMUtils.Logger.Log($"TTS: 使用 VPet 宿主播放器（{reason}），语音期间宿主将自动保持说话动画");
            return true;
        }

        /// <summary>
        /// 获取当前 TTS Core 实例
        /// </summary>
        private TTSCoreBase GetTTSCore()
        {
            // 每次仍按最新的提供商创建 Core，Free 等提供商可读取更新后的服务配置。
            var settings = _coreSettings;
            return settings.TTS.Provider switch
            {
                "OpenAI" => new OpenAITTSCore(settings),
                "DIY" => new DIYTTSCore(settings),
                "GPT-SoVITS" => new GPTSoVITSTTSCore(settings),
                "Free" => new FreeTTSCore(settings),
                _ => new URLTTSCore(settings)
            };
        }

        /// <summary>
        /// 仅下载TTS音频文件（不播放）
        /// </summary>
        /// <param name="text">要转换的文本</param>
        /// <returns>音频文件路径，失败时返回null</returns>
        public async Task<string?> DownloadTTSAudioAsync(string text)
        {
            // 实时检测 VPet TTS 插件状态
            if (IsVPetTTSPluginEnabled())
            {
                VPetLLMUtils.Logger.Log("TTS: VPet TTS 插件已启用，跳过内置TTS下载");
                return null;
            }

            if (!TtsSettings.IsEnabled || string.IsNullOrWhiteSpace(text) || IsHostMuted())
            {
                return null;
            }

            try
            {
                byte[] audioData;
                string fileExtension;

                if (_useUnifiedSystem && _unifiedTTSDispatcher is not null)
                {
                    // 使用统一TTS系统
                    var request = new ModelsTTSRequest
                    {
                        RequestId = Guid.NewGuid().ToString(),
                        Text = text,
                        Settings = new TTSRequestSettings
                        {
                            Voice = "default",
                            Speed = 1.0f,
                            Volume = 1.0f
                        }
                    };

                    var response = await _unifiedTTSDispatcher.ProcessRequestAsync(request);
                    if (!response.Success || response.AudioData is null)
                    {
                        VPetLLMUtils.Logger.Log($"TTS: 统一系统处理失败: {response.ErrorMessage}");
                        OnTTSFailure();
                        return null;
                    }

                    audioData = response.AudioData;
                    fileExtension = response.AudioFormat ?? "mp3";
                }
                else
                {
                    var ttsCore = GetTTSCore();
                    audioData = await ttsCore.GenerateAudioAsync(text);
                    fileExtension = ttsCore.GetAudioFormat();
                }

                if (audioData is null || audioData.Length == 0)
                {
                    VPetLLMUtils.Logger.Log("TTS: 未获取到音频数据");
                    OnTTSFailure();
                    return null;
                }

                var tempDir = Path.GetTempPath();
                var tempFileName = $"VPetLLM_TTS_{Guid.NewGuid():N}.{fileExtension}";
                var tempFile = Path.Combine(tempDir, tempFileName);
                await File.WriteAllBytesAsync(tempFile, audioData);

                OnTTSSuccess();
                return tempFile;
            }
            catch (Exception ex)
            {
                VPetLLMUtils.Logger.Log($"TTS下载错误: {ex.Message}");
                OnTTSFailure();
                return null;
            }
        }

        /// <summary>
        /// 直接播放音频文件
        /// </summary>
        /// <param name="filePath">音频文件路径</param>
        /// <returns></returns>
        public async Task PlayAudioFileDirectAsync(string filePath)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            {
                VPetLLMUtils.Logger.Log($"TTS: 音频文件不存在: {filePath}");
                return;
            }

            try
            {

                // 播放音频文件
                await PlayAudioFileAsync(filePath);

            }
            catch (Exception ex)
            {
                VPetLLMUtils.Logger.Log($"TTS直接播放错误: {ex.Message}");
                VPetLLMUtils.Logger.Log($"TTS直接播放异常堆栈: {ex.StackTrace}");
            }
        }



        /// <summary>
        /// 等待当前播放完成
        /// </summary>
        public Task WaitForCurrentPlaybackAsync()
        {
            lock (_playbackLock)
            {
                return _playbackTail;
            }
        }

        /// <summary>
        /// 开始播放文本转语音（等待当前播放完成后再播放新音频，但立即返回）
        /// </summary>
        /// <param name="text">要转换的文本</param>
        /// <returns></returns>
        public async Task<bool> StartPlayTextAsync(string text)
        {
            if (IsVPetTTSPluginEnabled())
            {
                VPetLLMUtils.Logger.Log("TTS: VPet TTS 插件已启用，跳过内置TTS播放");
                return false;
            }

            if (!TtsSettings.IsEnabled || string.IsNullOrWhiteSpace(text) || IsHostMuted())
            {
                return false;
            }

            await WaitForCurrentPlaybackAsync();
            if (IsHostMuted()) return false;

            try
            {
                VPetLLMUtils.Logger.Log($"TTS: 开始转换文本: {text.Substring(0, Math.Min(text.Length, 50))}...");

                byte[] audioData;
                string fileExtension;

                if (_useUnifiedSystem && _unifiedTTSDispatcher is not null)
                {
                    var request = new ModelsTTSRequest
                    {
                        RequestId = Guid.NewGuid().ToString(),
                        Text = text,
                        Settings = new TTSRequestSettings
                        {
                            Voice = "default",
                            Speed = 1.0f,
                            Volume = 1.0f
                        }
                    };

                    var response = await _unifiedTTSDispatcher.ProcessRequestAsync(request);
                    if (!response.Success || response.AudioData is null)
                    {
                        VPetLLMUtils.Logger.Log($"TTS: 统一系统处理失败: {response.ErrorMessage}");
                        OnTTSFailure();
                        return false;
                    }

                    audioData = response.AudioData;
                    fileExtension = response.AudioFormat ?? "mp3";
                }
                else
                {
                    var ttsCore = GetTTSCore();
                    audioData = await ttsCore.GenerateAudioAsync(text);
                    fileExtension = ttsCore.GetAudioFormat();
                }

                if (audioData is null || audioData.Length == 0)
                {
                    VPetLLMUtils.Logger.Log("TTS: 未获取到音频数据");
                    OnTTSFailure();
                    return false;
                }

                VPetLLMUtils.Logger.Log($"TTS: 成功获取音频数据，大小: {audioData.Length} 字节");

                var tempDir = Path.GetTempPath();
                var tempFileName = $"VPetLLM_TTS_{Guid.NewGuid():N}.{fileExtension}";
                var tempFile = Path.Combine(tempDir, tempFileName);
                await File.WriteAllBytesAsync(tempFile, audioData);
                VPetLLMUtils.Logger.Log($"TTS: 音频文件保存到: {tempFile}");

                _ = PlayAudioFileAsync(tempFile);
                VPetLLMUtils.Logger.Log($"TTS: 音频开始播放，立即返回");

                OnTTSSuccess();
                return true;
            }
            catch (Exception ex)
            {
                VPetLLMUtils.Logger.Log($"TTS播放错误: {ex.Message}");
                OnTTSFailure();
                return false;
            }
        }

        /// <summary>
        /// 开始播放文本转语音并返回可等待的任务
        /// </summary>
        /// <param name="text">要转换的文本</param>
        /// <returns>可等待的播放任务</returns>
        public async Task<Task> StartPlayTextAsyncWithTask(string text)
        {
            if (IsVPetTTSPluginEnabled())
            {
                VPetLLMUtils.Logger.Log("TTS: VPet TTS 插件已启用，跳过内置TTS播放");
                return Task.CompletedTask;
            }

            if (!TtsSettings.IsEnabled || string.IsNullOrWhiteSpace(text) || IsHostMuted())
            {
                return Task.CompletedTask;
            }

            await WaitForCurrentPlaybackAsync();
            if (IsHostMuted()) return Task.CompletedTask;

            try
            {
                VPetLLMUtils.Logger.Log($"TTS: 开始转换文本: {text.Substring(0, Math.Min(text.Length, 50))}...");

                byte[] audioData;
                string fileExtension;

                if (_useUnifiedSystem && _unifiedTTSDispatcher is not null)
                {
                    var request = new ModelsTTSRequest
                    {
                        RequestId = Guid.NewGuid().ToString(),
                        Text = text,
                        Settings = new TTSRequestSettings
                        {
                            Voice = "default",
                            Speed = 1.0f,
                            Volume = 1.0f
                        }
                    };

                    var response = await _unifiedTTSDispatcher.ProcessRequestAsync(request);
                    if (!response.Success || response.AudioData is null)
                    {
                        VPetLLMUtils.Logger.Log($"TTS: 统一系统处理失败: {response.ErrorMessage}");
                        OnTTSFailure();
                        return Task.CompletedTask;
                    }

                    audioData = response.AudioData;
                    fileExtension = response.AudioFormat ?? "mp3";
                }
                else
                {
                    var ttsCore = GetTTSCore();
                    audioData = await ttsCore.GenerateAudioAsync(text);
                    fileExtension = ttsCore.GetAudioFormat();
                }

                if (audioData is null || audioData.Length == 0)
                {
                    VPetLLMUtils.Logger.Log("TTS: 未获取到音频数据");
                    OnTTSFailure();
                    return Task.CompletedTask;
                }

                VPetLLMUtils.Logger.Log($"TTS: 成功获取音频数据，大小: {audioData.Length} 字节");

                var tempDir = Path.GetTempPath();
                var tempFileName = $"VPetLLM_TTS_{Guid.NewGuid():N}.{fileExtension}";
                var tempFile = Path.Combine(tempDir, tempFileName);
                await File.WriteAllBytesAsync(tempFile, audioData);
                VPetLLMUtils.Logger.Log($"TTS: 音频文件保存到: {tempFile}");

                var playTask = PlayAudioFileAsync(tempFile);
                VPetLLMUtils.Logger.Log($"TTS: 音频开始播放，返回播放任务");

                OnTTSSuccess();
                return playTask;
            }
            catch (Exception ex)
            {
                VPetLLMUtils.Logger.Log($"TTS播放错误: {ex.Message}");
                OnTTSFailure();
                return Task.CompletedTask;
            }
        }

        /// <summary>
        /// 播放文本转语音
        /// </summary>
        /// <param name="text">要转换的文本</param>
        /// <returns></returns>
        public async Task<bool> PlayTextAsync(string text)
        {
            if (IsVPetTTSPluginEnabled())
            {
                VPetLLMUtils.Logger.Log("TTS: VPet TTS 插件已启用，跳过内置TTS播放");
                return false;
            }

            if (!TtsSettings.IsEnabled || string.IsNullOrWhiteSpace(text) || IsHostMuted())
            {
                return false;
            }

            try
            {
                VPetLLMUtils.Logger.Log($"TTS: 开始转换文本: {text.Substring(0, Math.Min(text.Length, 50))}...");

                byte[] audioData;
                string fileExtension;

                if (_useUnifiedSystem && _unifiedTTSDispatcher is not null)
                {
                    var request = new ModelsTTSRequest
                    {
                        RequestId = Guid.NewGuid().ToString(),
                        Text = text,
                        Settings = new TTSRequestSettings
                        {
                            Voice = "default",
                            Speed = 1.0f,
                            Volume = 1.0f
                        }
                    };

                    var response = await _unifiedTTSDispatcher.ProcessRequestAsync(request);
                    if (!response.Success || response.AudioData is null)
                    {
                        VPetLLMUtils.Logger.Log($"TTS: 统一系统处理失败: {response.ErrorMessage}");
                        OnTTSFailure();
                        return false;
                    }

                    audioData = response.AudioData;
                    fileExtension = response.AudioFormat ?? "mp3";
                }
                else
                {
                    var ttsCore = GetTTSCore();
                    audioData = await ttsCore.GenerateAudioAsync(text);
                    fileExtension = ttsCore.GetAudioFormat();
                }

                if (audioData is null || audioData.Length == 0)
                {
                    VPetLLMUtils.Logger.Log("TTS: 未获取到音频数据");
                    OnTTSFailure();
                    return false;
                }

                VPetLLMUtils.Logger.Log($"TTS: 成功获取音频数据，大小: {audioData.Length} 字节");

                var tempDir = Path.GetTempPath();
                var tempFileName = $"VPetLLM_TTS_{Guid.NewGuid():N}.{fileExtension}";
                var tempFile = Path.Combine(tempDir, tempFileName);
                await File.WriteAllBytesAsync(tempFile, audioData);
                VPetLLMUtils.Logger.Log($"TTS: 音频文件保存到: {tempFile}");

                await PlayAudioFileAsync(tempFile);

                OnTTSSuccess();
                return true;
            }
            catch (Exception ex)
            {
                VPetLLMUtils.Logger.Log($"TTS播放错误: {ex.Message}");
                OnTTSFailure();
                return false;
            }
        }



        /// <summary>
        /// 播放音频文件
        /// </summary>
        /// <param name="filePath">音频文件路径</param>
        /// <returns></returns>
        public Task PlayAudioFileAsync(string filePath) => PlayAudioFileAsync(filePath, CancellationToken.None);

        internal async Task PlayAudioFileAsync(string filePath, CancellationToken cancellationToken)
        {
            var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task previous;
            int generation;
            lock (_playbackLock)
            {
                previous = _playbackTail;
                _playbackTail = finished.Task;
                generation = _playbackGeneration;
            }

            try
            {
                await previous.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                if (generation != Volatile.Read(ref _playbackGeneration) || cancellationToken.IsCancellationRequested) return;
                var player = _mediaPlayer;
                if (player is null || IsHostMuted()) return;

                // 设置音量和增益（直接传递给 mpv）
                var tts = TtsSettings;
                player.SetVolume(tts.Volume);
                player.SetGain(tts.VolumeGain);

                VPetLLMUtils.Logger.Log($"TTS: 开始播放音频: {filePath}");

                // mpv 播放时用静音占位驱动宿主保持说话动画（宿主播放器自身播放无需占位）
                // 该能力恒开启，无需设置开关：纯增强，无实质代价
                var holdAnimation = player is not HostVoicePlayer
                    && SilentVoiceAnimationHold.Begin();

                try
                {
                    // 使用播放器播放
                    Task playback;
                    lock (_playbackLock)
                    {
                        if (generation != _playbackGeneration || cancellationToken.IsCancellationRequested) return;
                        playback = player.PlayAsync(filePath);
                    }
                    await playback.ConfigureAwait(false);
                }
                finally
                {
                    if (holdAnimation)
                    {
                        SilentVoiceAnimationHold.End();
                    }
                }

                VPetLLMUtils.Logger.Log($"TTS: 音频播放完成: {filePath}");
            }
            catch (Exception ex)
            {
                VPetLLMUtils.Logger.Log($"TTS播放错误: {ex.Message}");
            }
            finally
            {
                finished.TrySetResult(true);
                // 清理临时文件
                _ = Task.Run(async () =>
                {
                    await Task.Delay(1000);
                    try
                    {
                        if (File.Exists(filePath) && filePath.Contains("VPetLLM_TTS_"))
                        {
                            File.Delete(filePath);
                            VPetLLMUtils.Logger.Log($"TTS: 已删除临时文件: {filePath}");
                        }
                    }
                    catch (Exception ex)
                    {
                        VPetLLMUtils.Logger.Log($"TTS: 删除临时文件失败: {ex.Message}");
                    }
                });
            }
        }

        /// <summary>
        /// 停止当前播放
        /// </summary>
        public void Stop()
        {
            var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_playbackLock)
            {
                _playbackGeneration++;
                _playbackTail = Task.WhenAll(_playbackTail, stopped.Task);
            }
            try
            {
                _mediaPlayer?.Stop();

                VPetLLMUtils.Logger.Log("TTS: 已停止播放");
            }
            catch (Exception ex)
            {
                VPetLLMUtils.Logger.Log($"TTS停止播放错误: {ex.Message}");
            }
            finally
            {
                stopped.TrySetResult(true);
            }
        }

        /// <summary>
        /// 检查是否正在播放
        /// </summary>
        public bool IsPlaying
        {
            get
            {
                return _mediaPlayer?.IsPlaying ?? false;
            }
        }

        /// <summary>
        /// 服务提供商名称
        /// </summary>
        public string ProviderName => TtsSettings?.Provider ?? "Unknown";

        /// <summary>
        /// 服务是否启用
        /// </summary>
        public bool IsEnabled => TtsSettings?.IsEnabled ?? false;

        /// <summary>
        /// 更新TTS设置
        /// </summary>
        /// <param name="settings">新的设置</param>
        /// <param name="proxySettings">代理设置</param>
        public void UpdateSettings(Setting.TTSSetting settings, Setting.ProxySetting? proxySettings = null)
        {
            var previous = TtsSettings;
            var oldVolume = previous?.Volume ?? 1.0;
            var oldVolumeGain = previous?.VolumeGain ?? 0.0;

            _coreSettings = new Setting(settings, proxySettings);

            // 播放器选择变化：重建播放器（宿主播放器 ↔ mpv）。
            // 注意不能比较新旧设置对象——设置是就地修改的（同一引用），
            // 只能对比"目标状态 vs 实际播放器类型"
            var isHostPlayerActive = _mediaPlayer is HostVoicePlayer;
            if (settings.UseHostPlayer != isHostPlayerActive && !_useUnifiedSystem)
            {
                try
                {
                    var oldPlayer = _mediaPlayer;
                    InitializePlayer();
                    oldPlayer?.Dispose();
                    VPetLLMUtils.Logger.Log($"TTS: 播放器已切换为 {_mediaPlayer?.Name}");
                }
                catch (Exception ex)
                {
                    VPetLLMUtils.Logger.Log($"TTS: 切换播放器失败: {ex.Message}");
                }
            }

            // 如果音量设置发生变化，立即应用到当前播放器
            if (Math.Abs(oldVolume - settings.Volume) > 0.01 || Math.Abs(oldVolumeGain - settings.VolumeGain) > 0.01)
            {
                UpdateCurrentPlayerVolume();
            }
        }

        /// <summary>
        /// 立即更新当前播放器的音量
        /// </summary>
        private void UpdateCurrentPlayerVolume()
        {
            if (_mediaPlayer is not null)
            {
                try
                {
                    // 直接设置音量和增益（由 mpv 处理）
                    var tts = TtsSettings;
                    _mediaPlayer.SetVolume(tts.Volume);
                    _mediaPlayer.SetGain(tts.VolumeGain);
                }
                catch (Exception ex)
                {
                    VPetLLMUtils.Logger.Log($"TTS: 更新播放器音量失败: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// 公共方法：立即更新音量设置并应用到当前播放器
        /// </summary>
        /// <param name="volume">基础音量百分比 (0-100)</param>
        /// <param name="volumeGain">音量增益 (dB)</param>
        public void UpdateVolumeSettings(double volume, double volumeGain)
        {
            var tts = TtsSettings;
            tts.Volume = volume;
            tts.VolumeGain = volumeGain;
            UpdateCurrentPlayerVolume();
        }

        /// <summary>
        /// 测试TTS功能
        /// </summary>
        /// <returns></returns>
        public async Task<bool> TestTTSAsync()
        {
            var testText = "这是一个TTS测试，Hello World!";
            VPetLLMUtils.Logger.Log("TTS: 开始测试TTS功能");

            // 手动测试必须真的打一次服务器，不能复用预检缓存。
            //
            // 预检结论有 120 秒 TTL：服务器曾经不可用时，这两分钟内的每次测试都会在
            // 预检那一步直接判失败、连请求都不发。用户改完配置、或服务已经恢复，
            // 点测试却依然失败，等于"服务不可用时反而没法测试是否恢复"。
            //
            // 清掉缓存后，本次探测和真实请求的结论会回填同一条目
            // （见 FreeServiceHealthCheck.ReportOutcome），服务可用即刻反映到状态里。
            Utils.Network.FreeServiceHealthCheck.Invalidate();
            VPetLLMUtils.Logger.Log("TTS: 已清除服务可用性缓存，本次测试将重新探测");

            return await PlayTextAsync(testText);
        }

        /// <summary>
        /// 实现 ITTSService.SynthesizeAsync - 将文本合成为音频数据
        /// </summary>
        public async Task<byte[]?> SynthesizeAsync(string text)
        {
            // 实时检测 VPet TTS 插件状态
            if (IsVPetTTSPluginEnabled())
            {
                VPetLLMUtils.Logger.Log("TTS: VPet TTS 插件已启用，跳过内置TTS合成");
                return null;
            }

            if (!TtsSettings.IsEnabled || string.IsNullOrWhiteSpace(text) || IsHostMuted())
            {
                return null;
            }

            try
            {
                if (_useUnifiedSystem && _unifiedTTSDispatcher is not null)
                {
                    // 使用统一TTS系统
                    var request = new ModelsTTSRequest
                    {
                        RequestId = Guid.NewGuid().ToString(),
                        Text = text,
                        Settings = new TTSRequestSettings
                        {
                            Voice = "default",
                            Speed = 1.0f,
                            Volume = 1.0f
                        }
                    };

                    var response = await _unifiedTTSDispatcher.ProcessRequestAsync(request);
                    if (!response.Success || response.AudioData is null)
                    {
                        VPetLLMUtils.Logger.Log($"TTS: 统一系统合成失败: {response.ErrorMessage}");
                        return null;
                    }

                    return response.AudioData;
                }
                else
                {
                    // 使用传统TTS Core
                    var ttsCore = GetTTSCore();
                    var audioData = await ttsCore.GenerateAudioAsync(text);

                    if (audioData is null || audioData.Length == 0)
                    {
                        return null;
                    }

                    // 音量增益由 mpv 播放器处理，这里直接返回原始音频数据
                    return audioData;
                }
            }
            catch (Exception ex)
            {
                VPetLLMUtils.Logger.Log($"TTS合成错误: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 实现 ITTSService.PlayAsync - 将文本合成并播放
        /// </summary>
        async Task ITTSService.PlayAsync(string text)
        {
            await PlayTextAsync(text);
        }

        /// <summary>
        /// 实现 ITTSService.SetVolume
        /// </summary>
        public void SetVolume(double volume)
        {
            TtsSettings.Volume = volume;
            UpdateCurrentPlayerVolume();
        }

        /// <summary>
        /// 实现 ITTSService.SetSpeed
        /// </summary>
        public void SetSpeed(double speed)
        {
            TtsSettings.Speed = speed;
        }

        /// <summary>
        /// 释放资源
        /// </summary>
        public void Dispose()
        {
            try
            {
                _mediaPlayer?.Dispose();
                _mediaPlayer = null;
                VPetLLMUtils.Logger.Log("TTS: 资源已释放");
            }
            catch (Exception ex)
            {
                VPetLLMUtils.Logger.Log($"TTS释放资源错误: {ex.Message}");
            }
        }
    }
}
