#if VPET_AVALONIA
using Avalonia.Threading;
#else
using System.Windows;
#endif
using VPet_Simulator.Windows.Interface;
using VPetLLM.Core.Services;

namespace VPetLLM.Utils.Audio
{
    /// <summary>
    /// VPet 宿主播放器：把音频交给 Main.PlayVoice 播放。
    ///
    /// 收益：宿主的说话动画/气泡保持闭环自动生效——MessageBar 打字机在
    /// PlayingVoice 且剩余时长 &gt; 2 秒时拒绝收尾（与 EdgeTTS 插件同机制），
    /// 无需插件侧任何时序估算。
    /// 限制：单通道（PlayVoice 全局一个 VoicePlayer）；不支持音量增益。
    /// </summary>
    public class HostVoicePlayer : IMediaPlayer
    {
        private const int PollIntervalMs = 200;
        private const int MaxPlaybackMs = 10 * 60 * 1000; // 安全上限 10 分钟
        private const int StartupGraceMs = 500;           // 给 Clock 建立留时间

        private readonly IMainWindow _mainWindow;
        private volatile bool _stopRequested;
        private volatile bool _playingClip;
        private double _volume = 1;

        public HostVoicePlayer(IMainWindow mainWindow)
        {
            _mainWindow = mainWindow ?? throw new ArgumentNullException(nameof(mainWindow));
        }

        public string Name => "VPet 内置播放器";

        public bool IsPlaying => _mainWindow?.Main?.PlayingVoice == true;

        // 静音热键只改当前音量，不改 Set.VoiceVolume。WPF 的 getter 会同步切到 UI 线程，
        // 调用时不能持有播放锁，否则 UI 线程上的 Stop 会与之互相等待。
        internal static bool IsMuted()
        {
            try
            {
                return VPetLLM.Instance?.MW?.Main?.PlayVoiceVolume <= 0;
            }
            catch (OperationCanceledException) { return true; } // 宿主正在退出
            catch (InvalidOperationException) { return true; }
        }

        /// <summary>
        /// 播放音频文件并等待播放完成（阻塞语义与 MpvPlayer 一致，保证分段串行）。
        /// </summary>
        public async Task PlayAsync(string filePath)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            {
                throw new FileNotFoundException($"音频文件不存在: {filePath}");
            }

            var main = _mainWindow?.Main;
            if (main is null)
            {
                throw new InvalidOperationException("VPet 宿主不可用，无法使用宿主播放器");
            }

            _stopRequested = false;
            bool StartOnUIThread()
            {
                // 检查和设置在同一个 UI 回调内完成，热键不可能在二者之间插入。
                var volume = Volatile.Read(ref _volume);
                if (_stopRequested || volume <= 0 || main.PlayVoiceVolume <= 0) return false;
#if VPET_AVALONIA
                if (main.VoicePlayer is null)
                    throw new InvalidOperationException("VPet 宿主没有注册语音播放器");
#endif
                main.PlayVoiceVolume = volume;
#if VPET_AVALONIA
                main.PlayVoice(Path.GetFullPath(filePath));
#else
                main.PlayVoice(new Uri(Path.GetFullPath(filePath)));
#endif
                _playingClip = true;
                return true;
            }
#if VPET_AVALONIA
            var started = await Dispatcher.UIThread.InvokeAsync(StartOnUIThread);
#else
            var started = await Application.Current.Dispatcher.InvokeAsync(StartOnUIThread);
#endif
            if (!started) return;

            // PlayVoice 首行同步置 PlayingVoice=true，Clock_Completed 置回 false。
            // 轮询等待播放结束；MessageBar 在此期间自动保持说话动画。
            await Task.Delay(StartupGraceMs);

            var elapsed = StartupGraceMs;
            while (main.PlayingVoice && !_stopRequested && elapsed < MaxPlaybackMs)
            {
                await Task.Delay(PollIntervalMs);
                elapsed += PollIntervalMs;
            }

            _playingClip = false;
            if (elapsed >= MaxPlaybackMs)
            {
                Logger.Log($"HostVoicePlayer: 播放等待达到安全上限 {MaxPlaybackMs}ms，停止等待");
            }
        }

        /// <summary>
        /// 停止播放：停掉宿主 VoicePlayer 的 Clock 并复位 PlayingVoice。
        /// </summary>
        public void Stop()
        {
            _stopRequested = true;
            _playingClip = false;

            var main = _mainWindow?.Main;
            if (main is null) return;

            try
            {
#if VPET_AVALONIA
                Dispatcher.UIThread.Invoke(main.StopVoice);
#else
                Application.Current.Dispatcher.Invoke(() =>
                {
                    if (VPetHostAdapter.GetVoicePlayer(_mainWindow) is global::System.Windows.Controls.MediaElement voicePlayer)
                    {
                        voicePlayer.Clock?.Controller?.Stop();
                        voicePlayer.Clock = null;
                    }
                    main.PlayingVoice = false;
                });
#endif
            }
            catch (Exception ex)
            {
                Logger.Log($"HostVoicePlayer: 停止播放失败: {ex.Message}");
            }
        }

        public void SetVolume(double volume)
        {
            // 播放前只记下本段音量，真正开始时再与宿主静音状态一起检查。
            Volatile.Write(ref _volume, Math.Clamp(volume, 0, 100) / 100.0);
            if (!_playingClip) return;
            void UpdateOnUIThread()
            {
                if (!_playingClip || !IsPlaying) return;
                var level = Volatile.Read(ref _volume);
                // 插件滑块拉到 0 只停止本段，不能把宿主永久设成静音。
                if (level <= 0) Stop();
                else if (_mainWindow.Main.PlayVoiceVolume > 0) _mainWindow.Main.PlayVoiceVolume = level;
            }
#if VPET_AVALONIA
            Dispatcher.UIThread.Invoke(UpdateOnUIThread);
#else
            Application.Current.Dispatcher.Invoke(UpdateOnUIThread);
#endif
        }

        public void SetGain(double gainDb)
        {
            // 宿主播放器不支持增益，静默忽略（设置界面已提示该限制）
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
