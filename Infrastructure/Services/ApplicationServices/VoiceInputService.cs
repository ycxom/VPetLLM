#if VPET_AVALONIA
using Avalonia.Threading;
#else
using System.Windows;
using System.Windows.Threading;
#endif
using VPetLLM.Infrastructure.Configuration.Configurations;
using VPetLLM.UI.Windows;

namespace VPetLLM.Infrastructure.Services.ApplicationServices
{
    /// <summary>
    /// 语音输入服务 - 使用新架构重�?
    /// </summary>
    public class VoiceInputService : ServiceBase<ASRConfiguration>
    {
        private readonly VPetLLM _plugin;
        private GlobalHotkey? _voiceInputHotkey;
        internal GlobalHotkey? Hotkey => _voiceInputHotkey;
        private winVoiceInput? _currentVoiceInputWindow;
        private VoiceInputState _currentState = VoiceInputState.Idle;
        private const int VOICE_INPUT_HOTKEY_ID = 9001;

#if VPET_AVALONIA
        private static Dispatcher UiDispatcher => Dispatcher.UIThread;
#else
        private static Dispatcher UiDispatcher => Application.Current.Dispatcher;
#endif

        public override string ServiceName => "VoiceInputService";
        public override Version Version => new Version(2, 0, 0);

        /// <summary>
        /// 当前语音输入状�?
        /// </summary>
        public VoiceInputState CurrentState => _currentState;

        /// <summary>
        /// 转录完成事件
        /// </summary>
        public event EventHandler<string>? TranscriptionCompleted;

        /// <summary>
        /// 状态变更事�?
        /// </summary>
        public event EventHandler<VoiceInputState>? StateChanged;

        public VoiceInputService(
            VPetLLM plugin,
            ASRConfiguration configuration,
            IStructuredLogger logger,
            IEventBus eventBus)
            : base(configuration, logger, eventBus)
        {
            _plugin = plugin ?? throw new ArgumentNullException(nameof(plugin));
        }

        protected override async Task OnInitializeAsync(CancellationToken cancellationToken)
        {
            LogInformation("Initializing voice input service");

            // 订阅配置变更事件
            await _eventBus.SubscribeAsync<ConfigurationChangedEvent<ASRConfiguration>>(OnConfigurationChanged);

            LogInformation("Voice input service initialized successfully");
        }

        protected override async Task OnStartAsync(CancellationToken cancellationToken)
        {
            LogInformation("Starting voice input service");

            if (GlobalHotkey.RequiresAsyncRegistration)
                _ = InitializeHotkeyAsync();
            else
                await InitializeHotkeyAsync();

            // 发布服务启动事件
            await PublishEventAsync(new VoiceInputServiceStartedEvent
            {
                ServiceName = ServiceName,
                Configuration = _configuration
            });

            LogInformation("Voice input service started successfully");
        }

        protected override async Task OnStopAsync(CancellationToken cancellationToken)
        {
            LogInformation("Stopping voice input service");

            await UiDispatcher.InvokeAsync(CleanupHotkey);
#if VPET_AVALONIA
            var cancelRecording = await UiDispatcher.InvokeAsync<Task>(CancelRecordingAsync);
            await cancelRecording;
#else
            await CancelRecordingAsync();
#endif

            // 发布服务停止事件
            await PublishEventAsync(new VoiceInputServiceStoppedEvent
            {
                ServiceName = ServiceName
            });

            LogInformation("Voice input service stopped successfully");
        }

        protected override async Task<ServiceHealthStatus> OnCheckHealthAsync()
        {
            var healthStatus = new ServiceHealthStatus
            {
                Status = HealthStatus.Healthy,
                Description = "Voice input service is running normally"
            };

            // 检查配置状�?
            if (!_configuration.IsEnabled)
            {
                healthStatus.Status = HealthStatus.Degraded;
                healthStatus.Description = "ASR is disabled in configuration";
            }

            // 检查快捷键状�?
            bool hotkeyRegistered = _voiceInputHotkey?.IsRegistered == true;
            if (_configuration.IsEnabled && !hotkeyRegistered)
            {
                healthStatus.Status = HealthStatus.Degraded;
                healthStatus.Description = "Hotkey is not registered";
            }

            // 添加健康指标
            healthStatus.Metrics["CurrentState"] = _currentState.ToString();
            healthStatus.Metrics["HotkeyRegistered"] = hotkeyRegistered;
            healthStatus.Metrics["ASREnabled"] = _configuration.IsEnabled;
            healthStatus.Metrics["WindowActive"] = _currentVoiceInputWindow is not null;

            return healthStatus;
        }

        protected override Task OnConfigurationChangedAsync()
        {
            if (Status is not (InfraServiceStatus.Starting or InfraServiceStatus.Running))
                return Task.CompletedTask;

            var registration = InitializeHotkeyAsync();
            // Keep configuration events flowing while the portal waits for user consent.
            return GlobalHotkey.RequiresAsyncRegistration ? Task.CompletedTask : registration;
        }

        public async Task InitializeHotkeyAsync()
        {
            try
            {
                var attempt = await UiDispatcher.InvokeAsync<(GlobalHotkey Hotkey, Task<bool> Registration, string Modifiers, string Key)?>(() =>
                {
                    if (Status is InfraServiceStatus.Stopping or InfraServiceStatus.Stopped or InfraServiceStatus.Disposed)
                        return null;

                    var configuration = _configuration;
                    string keyName = configuration.HotkeyKey;
                    string modifierNames = configuration.HotkeyModifiers;
                    uint key = configuration.IsEnabled ? GlobalHotkey.ParseKey(keyName) : 0;
                    uint modifiers = configuration.IsEnabled ? GlobalHotkey.ParseModifiers(modifierNames) : 0;
                    if (key != 0 && _voiceInputHotkey?.HasCurrentWaylandRegistration(modifiers, key) == true)
                        return null;

                    CleanupHotkey();
                    if (!configuration.IsEnabled)
                    {
                        LogInformation("ASR is disabled, skipping hotkey registration");
                        return null;
                    }
                    if (key == 0)
                    {
                        LogWarning($"Invalid hotkey key: {keyName}");
                        return null;
                    }
                    if (HostHotkeys.FindConflict(_plugin.MW, modifiers, key) is { } conflict)
                    {
                        LogWarning($"Skipping voice input hotkey {modifierNames}+{keyName} reserved by VPet ({conflict.Action})");
                        return null;
                    }

#if VPET_AVALONIA
                    var mainWindow = _plugin.MW;
#else
                    var mainWindow = Application.Current.MainWindow;
#endif
                    if (mainWindow is null)
                    {
                        LogWarning("Main window not found, cannot register voice input hotkey");
                        return null;
                    }

                    var hotkey = new GlobalHotkey(mainWindow, VOICE_INPUT_HOTKEY_ID);
                    hotkey.HotkeyPressed += OnVoiceInputHotkeyPressed;
                    _voiceInputHotkey = hotkey;
                    var registration = hotkey.RegisterAsync(modifiers, key, "VPetLLM Voice Input");
                    return (hotkey, registration, modifierNames, keyName);
                });
                if (attempt is not { } pending) return;

                if (!pending.Registration.IsCompleted) _plugin.RefreshHotkeyStatus();
                bool registered = await pending.Registration;
                var notification = await UiDispatcher.InvokeAsync<Task>(() =>
                {
                    if (!ReferenceEquals(_voiceInputHotkey, pending.Hotkey)) return Task.CompletedTask;
                    if (!registered || !pending.Hotkey.IsRegistered)
                    {
                        CleanupHotkey();
                        LogWarning($"Failed to register voice input hotkey: {pending.Modifiers}+{pending.Key}");
                        return Task.CompletedTask;
                    }

                    LogInformation($"Voice input hotkey registered: {pending.Modifiers}+{pending.Key}");
                    return PublishEventAsync(new VoiceInputHotkeyRegisteredEvent
                    {
                        Modifiers = pending.Modifiers,
                        Key = pending.Key
                    });
                });
                await notification;
            }
            catch (Exception ex)
            {
                LogError("Error initializing voice input hotkey", ex);
            }
            finally
            {
                _plugin.RefreshHotkeyStatus();
            }
        }

        private void CleanupHotkey()
        {
            var hotkey = _voiceInputHotkey;
            _voiceInputHotkey = null;
            hotkey?.Dispose();
        }

        private async void OnVoiceInputHotkeyPressed(object? sender, EventArgs e)
        {
            try
            {
                LogDebug($"Voice input hotkey pressed, current state: {_currentState}");

                await HandleHotkeyPressedAsync();
            }
            catch (Exception ex)
            {
                LogError("Error handling voice input hotkey", ex);
            }
        }

        /// <summary>
        /// 处理快捷键按下事�?
        /// </summary>
        public async Task HandleHotkeyPressedAsync()
        {
            switch (_currentState)
            {
                case VoiceInputState.Idle:
                    await StartRecordingAsync();
                    break;

                case VoiceInputState.Recording:
                    await StopRecordingAsync();
                    break;

                case VoiceInputState.Editing:
                    await CancelRecordingAsync();
                    await StartRecordingAsync();
                    break;
            }
        }

        /// <summary>
        /// 开始录�?
        /// </summary>
        public async Task StartRecordingAsync()
        {
            try
            {
                LogInformation("Starting voice input recording");

                if (_currentVoiceInputWindow is not null)
                {
                    LogInformation("Previous voice input window still exists, closing it first");
                    try
                    {
                        _currentVoiceInputWindow.Close();
                    }
                    catch (Exception ex)
                    {
                        LogWarning($"Error closing previous window: {ex.Message}");
                    }
                    _currentVoiceInputWindow = null;
                }

                await SetStateAsync(VoiceInputState.Recording);

                bool quickMode = _configuration.AutoSend;
                _currentVoiceInputWindow = new winVoiceInput(_plugin, quickMode);

                _currentVoiceInputWindow.Closed += async (s, e) =>
                {
                    _currentVoiceInputWindow = null;
                    await SetStateAsync(VoiceInputState.Idle);
                    LogInformation("Voice input window closed, state reset to Idle");
                };

                _currentVoiceInputWindow.RecordingStopped += (s, e) =>
                {
                    LogInformation("Recording stopped, waiting for transcription...");
                };

                _currentVoiceInputWindow.TranscriptionCompleted += OnWindowTranscriptionCompleted;

                _currentVoiceInputWindow.Show();
                LogInformation("Voice input window shown");

                // 发布录音开始事�?
                await PublishEventAsync(new VoiceInputRecordingStartedEvent
                {
                    QuickMode = quickMode
                });
            }
            catch (Exception ex)
            {
                LogError("Error starting voice input", ex);
                await SetStateAsync(VoiceInputState.Idle);

                // 发布错误事件
                await PublishEventAsync(new VoiceInputErrorEvent
                {
                    ErrorMessage = $"启动语音输入失败: {ex.Message}",
                    Exception = ex
                });
            }
        }

        /// <summary>
        /// 停止录音
        /// </summary>
        public async Task StopRecordingAsync()
        {
            try
            {
                LogInformation("Stopping voice input recording");

                if (_currentVoiceInputWindow is null)
                {
                    LogInformation("No voice input window to stop, resetting state to Idle");
                    await SetStateAsync(VoiceInputState.Idle);
                    return;
                }

                if (!_currentVoiceInputWindow.IsRecording)
                {
                    LogInformation("Window is not recording, resetting state to Idle");
                    await SetStateAsync(VoiceInputState.Idle);
                    return;
                }

                _currentVoiceInputWindow.StopRecording();

                // 发布录音停止事件
                await PublishEventAsync(new VoiceInputRecordingStoppedEvent());
            }
            catch (Exception ex)
            {
                LogError("Error stopping voice input", ex);
                await SetStateAsync(VoiceInputState.Idle);
            }
        }

        /// <summary>
        /// 取消录音
        /// </summary>
        public async Task CancelRecordingAsync()
        {
            try
            {
                LogInformation("Canceling voice input recording");

                if (_currentVoiceInputWindow is not null)
                {
                    _currentVoiceInputWindow.Close();
                    _currentVoiceInputWindow = null;
                }

                await SetStateAsync(VoiceInputState.Idle);

                // 发布录音取消事件
                await PublishEventAsync(new VoiceInputRecordingCancelledEvent());
            }
            catch (Exception ex)
            {
                LogError("Error canceling voice input", ex);
                await SetStateAsync(VoiceInputState.Idle);
            }
        }

        /// <summary>
        /// 更新快捷键
        /// </summary>
        public Task UpdateHotkeyAsync()
        {
            // 服务创建时拿到的是设置快照，界面修改的则是插件当前的 ASR 设置。
            var settings = _plugin.Settings.ASR;
            _configuration.IsEnabled = settings.IsEnabled;
            _configuration.HotkeyModifiers = settings.HotkeyModifiers;
            _configuration.HotkeyKey = settings.HotkeyKey;
            return InitializeHotkeyAsync();
        }

        /// <summary>
        /// 显示语音输入窗口
        /// </summary>
        public async Task ShowVoiceInputWindowAsync()
        {
#if VPET_AVALONIA
            var handling = await UiDispatcher.InvokeAsync<Task>(HandleHotkeyPressedAsync);
            await handling;
#else
            await HandleHotkeyPressedAsync();
#endif
        }

        private async void OnWindowTranscriptionCompleted(object? sender, string transcription)
        {
            // async void：异常外泄会崩掉宿主进程，必须整体兜底
            try
            {
                LogInformation($"Transcription completed, text length: {transcription?.Length ?? 0}");

                if (!string.IsNullOrWhiteSpace(transcription))
                {
                    LogInformation("Transcription received, raising events");
                    await SetStateAsync(VoiceInputState.Idle);

                    // 发布转录完成事件
                    await PublishEventAsync(new VoiceInputTranscriptionCompletedEvent
                    {
                        Transcription = transcription
                    });

                    // 触发传统事件（向后兼容）
                    TranscriptionCompleted?.Invoke(this, transcription);
                }
                else
                {
                    LogInformation("Empty transcription, resetting to Idle");
                    await SetStateAsync(VoiceInputState.Idle);
                }
            }
            catch (Exception ex)
            {
                LogError("Error handling transcription completion", ex);
            }
        }

        private async Task SetStateAsync(VoiceInputState newState)
        {
            if (_currentState != newState)
            {
                var oldState = _currentState;
                _currentState = newState;

                // 发布状态变更事�?
                await PublishEventAsync(new VoiceInputStateChangedEvent
                {
                    OldState = oldState,
                    NewState = newState
                });

                // 触发传统事件（向后兼容）
                StateChanged?.Invoke(this, newState);

                LogDebug($"Voice input state changed: {oldState} -> {newState}");
            }
        }

        private async Task OnConfigurationChanged(ConfigurationChangedEvent<ASRConfiguration> configEvent)
        {
            try
            {
                await UpdateConfigurationAsync(configEvent.NewConfiguration);
            }
            catch (Exception ex)
            {
                LogError("Failed to handle configuration change", ex);
            }
        }

        protected override void OnDispose()
        {
            base.OnDispose();

            UiDispatcher.Invoke(CleanupHotkey);

            if (_currentVoiceInputWindow is not null)
            {
                try
                {
                    _currentVoiceInputWindow.Close();
                }
                catch { }
                _currentVoiceInputWindow = null;
            }
        }
    }

    #region Event Classes

    /// <summary>
    /// 语音输入状态枚�?
    /// </summary>
    public enum VoiceInputState
    {
        Idle,
        Recording,
        Editing
    }

    /// <summary>
    /// 语音输入服务启动事件
    /// </summary>
    public class VoiceInputServiceStartedEvent
    {
        public string ServiceName { get; set; }
        public ASRConfiguration Configuration { get; set; }
    }

    /// <summary>
    /// 语音输入服务停止事件
    /// </summary>
    public class VoiceInputServiceStoppedEvent
    {
        public string ServiceName { get; set; }
    }

    /// <summary>
    /// 语音输入快捷键注册事�?
    /// </summary>
    public class VoiceInputHotkeyRegisteredEvent
    {
        public string Modifiers { get; set; }
        public string Key { get; set; }
    }

    /// <summary>
    /// 语音输入录音开始事�?
    /// </summary>
    public class VoiceInputRecordingStartedEvent
    {
        public bool QuickMode { get; set; }
    }

    /// <summary>
    /// 语音输入录音停止事件
    /// </summary>
    public class VoiceInputRecordingStoppedEvent
    {
    }

    /// <summary>
    /// 语音输入录音取消事件
    /// </summary>
    public class VoiceInputRecordingCancelledEvent
    {
    }

    /// <summary>
    /// 语音输入转录完成事件
    /// </summary>
    public class VoiceInputTranscriptionCompletedEvent
    {
        public string Transcription { get; set; }
    }

    /// <summary>
    /// 语音输入状态变更事�?
    /// </summary>
    public class VoiceInputStateChangedEvent
    {
        public VoiceInputState OldState { get; set; }
        public VoiceInputState NewState { get; set; }
    }

    /// <summary>
    /// 语音输入错误事件
    /// </summary>
    public class VoiceInputErrorEvent
    {
        public string ErrorMessage { get; set; }
        public Exception Exception { get; set; }
    }

    #endregion
}
