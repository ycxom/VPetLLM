using VPet_Simulator.Windows.Interface;
using VPetLLM.Utils.Localization;
using GraphInfo = VPet_Simulator.Core.GraphInfo;
#if VPET_AVALONIA
using PetMain = VPet_Simulator.Core.MutiPlatform.Display.Main;
#else
using PetMain = VPet_Simulator.Core.Main;
#endif

namespace VPetLLM.Handlers.UI
{
    /// <summary>
    /// 身体交互处理器 - 处理用户与VPet身体的交互并提供LLM反馈
    /// </summary>
    public class TouchInteractionHandler
    {
        private readonly VPetLLM _plugin;
        private readonly IMainWindow _mainWindow;
        private readonly List<TouchInteraction> _recentInteractions;
        private readonly object _lockObject = new object();

        // 交互冷却时间（毫秒）
        private DateTime _lastInteractionTime = DateTime.MinValue;

        // 连续交互计数
        private int _consecutiveTouchCount = 0;
        private DateTime _lastTouchTime = DateTime.MinValue;

        private PetMain? _registeredMain;
        private bool _isRaised;
        private DateTime _lastPinchCallTime = DateTime.MinValue;
        private volatile bool _disposed;

        // 宿主在 DisplayTouch 调用栈内同步触发事件。标记不跨线程、不跨窗口，也不延续到下一次输入。
        [ThreadStatic] private static (IMainWindow Window, TouchType Type) _syntheticTouch;
        // 动画协调器由多个窗口共享，最后一次拖动结束时才恢复队列。
        private static readonly object _actionStateLock = new object();
        private static int _raisedCount;

        public TouchInteractionHandler(VPetLLM plugin)
        {
            _plugin = plugin;
            _mainWindow = plugin.MW;
            _recentInteractions = new List<TouchInteraction>();
            _ = RegisterTouchEventsAsync();
        }

        private async Task RegisterTouchEventsAsync()
        {
            try
            {
                var main = _mainWindow?.Main;
                if (main is null)
                {
                    // 保留宿主尚未加载完毕时的一次延迟重试。
                    await Task.Delay(1000).ConfigureAwait(false);
                    if (_disposed) return;
                    main = _mainWindow?.Main;
                }

                if (main is null)
                {
                    Logger.Log("Failed to register touch events: MW.Main not available.");
                    return;
                }

                lock (_actionStateLock)
                {
                    if (_disposed) return;
                    _registeredMain = main;
                    main.Event_TouchHead += OnTouchHead;
                    main.Event_TouchBody += OnTouchBody;
                    main.GraphDisplayHandler += OnGraphDisplayed;
                    UpdateRaised(main.DisplayType);
                }
                Logger.Log("Touch events registered successfully.");
            }
            catch (Exception ex)
            {
                Logger.Log($"Error in RegisterTouchEvents: {ex.Message}");
            }
        }

        /// <summary>
        /// 摸头事件处理
        /// </summary>
        private async void OnTouchHead()
        {
            await HandleTouchInteraction(TouchType.Head);
        }

        /// <summary>
        /// 摸身体事件处理
        /// </summary>
        private async void OnTouchBody()
        {
            await HandleTouchInteraction(TouchType.Body);
        }

        // 在 _actionStateLock 内调用。没有捏脸配置的模型也可以拖动。
        private void UpdateRaised(GraphInfo? current)
        {
            bool raised = current?.Type is GraphInfo.GraphType.Raised_Dynamic or GraphInfo.GraphType.Raised_Static;
            if (raised == _isRaised || (raised && !Animation.AnimationHelper.IsInitialized)) return;
            _isRaised = raised;
            _raisedCount += raised ? 1 : -1;
            Animation.AnimationHelper.SetUserInteracting(_raisedCount > 0);
        }

        private void OnGraphDisplayed(GraphInfo graph)
        {
            try
            {
                lock (_actionStateLock)
                {
                    if (_disposed || _registeredMain is null) return;
                    // 两端都先更新 DisplayType，再同步通知。WPF 可能并发切图，拖动取最新状态。
                    UpdateRaised(_registeredMain.DisplayType);
                    if (graph.Animat != GraphInfo.AnimatType.A_Start || graph.Name != "pinch" ||
                        IsSyntheticTouch(_mainWindow, TouchType.Pinch) ||
                        _registeredMain.Core?.Graph?.GraphConfig?.Data?.ContainsLine("pinch") != true) return;

                    var now = DateTime.Now;
                    if ((now - _lastPinchCallTime).TotalMilliseconds <= 500) return;
                    _lastPinchCallTime = now;
                }

                // 在宿主回调里先检查线程标记，反馈仍在后台处理，避免阻塞首帧。
                _ = Task.Run(() => HandleTouchInteraction(TouchType.Pinch));
            }
            catch (Exception ex)
            {
                Logger.Log($"Error handling display event: {ex.Message}");
            }
        }

        /// <summary>
        /// 处理触摸交互
        /// </summary>
        private async Task HandleTouchInteraction(TouchType touchType)
        {
            try
            {
                if (_disposed || IsSyntheticTouch(_mainWindow, touchType)) return;

                // 检查是否为默认插件
                if (!_plugin.IsVPetLLMDefaultPlugin())
                {
                    return;
                }

                // 检查是否启用触摸反馈
                if (!_plugin.Settings.TouchFeedback.EnableTouchFeedback)
                {
                    return;
                }

                // 仅启用 Free 时连触摸提示词也不生成。混合渠道留给调度器统一选路，避免重复抽取权重。
                if (FreeChatQuota.Exhausted && !_plugin.Settings.EnumerateChannels().Any(c => c.CanRoute && c is not Setting.FreeNodeSetting))
                    return;

                // 宿主触摸事件和后台捏脸反馈可能并发，共用同一次冷却判断和记录。
                TouchInteraction interaction;
                lock (_lockObject)
                {
                    if (_disposed) return;
                    var now = DateTime.Now;
                    if ((now - _lastInteractionTime).TotalMilliseconds < _plugin.Settings.TouchFeedback.TouchCooldown)
                    {
                        Logger.Log($"Touch interaction on cooldown, ignoring {touchType} touch.");
                        return;
                    }

                    UpdateConsecutiveTouchCount(now);
                    _lastInteractionTime = now;
                    interaction = new TouchInteraction
                    {
                        Type = touchType,
                        Timestamp = now,
                        ConsecutiveCount = _consecutiveTouchCount,
                        PetMood = GetPetMood(),
                        PetHealth = GetPetHealth()
                    };
                    _recentInteractions.Add(interaction);
                    // 保持最近10次交互记录
                    if (_recentInteractions.Count > 10)
                    {
                        _recentInteractions.RemoveAt(0);
                    }
                }

                Logger.Log($"Processing {touchType} touch interaction (consecutive: {interaction.ConsecutiveCount})");

                // 生成LLM反馈
                await GenerateTouchFeedback(interaction);
            }
            catch (Exception ex)
            {
                Logger.Log($"Error handling touch interaction: {ex.Message}");
            }
        }

        /// <summary>
        /// 更新连续触摸计数
        /// </summary>
        private void UpdateConsecutiveTouchCount(DateTime now)
        {
            // 如果距离上次触摸超过5秒，重置计数
            if ((now - _lastTouchTime).TotalSeconds > 5)
            {
                _consecutiveTouchCount = 1;
            }
            else
            {
                _consecutiveTouchCount++;
            }

            _lastTouchTime = now;
        }

        /// <summary>
        /// 生成触摸反馈 - 通过现有聊天系统处理
        /// </summary>
        private async Task GenerateTouchFeedback(TouchInteraction interaction)
        {
            if (_plugin.TalkBox is null || !_plugin.Settings.EnableAction)
            {
                return;
            }

            try
            {
                // 构建触摸上下文提示
                var touchPrompt = BuildTouchPrompt(interaction);

                Logger.Log($"Sending touch feedback through chat system: {touchPrompt}");

                // 通过现有的聊天系统处理触摸交互
                // 这样可以保持对话上下文的连续性
                await VPetLLM.UiDispatcher.InvokeAsync(() =>
                {
                    if (!_disposed) _plugin.TalkBox?.Responded(touchPrompt);
                });
            }
            catch (Exception ex)
            {
                Logger.Log($"Error generating touch feedback: {ex.Message}");
            }
        }

        /// <summary>
        /// 构建触摸提示词
        /// </summary>
        private string BuildTouchPrompt(TouchInteraction interaction)
        {
            // 从JSON文件读取触摸提示词模板
            string templateKey;
            switch (interaction.Type)
            {
                case TouchType.Head:
                    templateKey = "TouchFeedback_Head";
                    break;
                case TouchType.Body:
                    templateKey = "TouchFeedback_Body";
                    break;
                case TouchType.Pinch:
                    templateKey = "TouchFeedback_Pinch";
                    break;
                default:
                    templateKey = "TouchFeedback_General";
                    break;
            }
            var template = PromptHelper.Get(templateKey, _plugin.Settings.PromptLanguage);

            // 如果没有找到特定模板，使用通用触摸模板
            if (string.IsNullOrEmpty(template))
            {
                template = PromptHelper.Get("TouchFeedback_General", _plugin.Settings.PromptLanguage);
            }

            // 如果还是没有找到，返回空字符串
            if (string.IsNullOrEmpty(template))
            {
                Logger.Log("TouchInteractionHandler: No touch prompt template found in JSON");
                return string.Empty;
            }

            // 替换模板中的变量
            var context = new Dictionary<string, string>
            {
                { "TouchArea", GetLocalizedTouchArea(interaction.Type, _plugin.Settings.PromptLanguage) },
                { "ConsecutiveCount", interaction.ConsecutiveCount.ToString() },
                { "PetMood", $"{interaction.PetMood:F0}%" },
                { "PetHealth", $"{interaction.PetHealth:F0}%" },
                { "PetName", _plugin.Settings.AiName },
                { "UserName", _plugin.Settings.UserName }
            };

            var prompt = template;
            foreach (var kvp in context)
            {
                prompt = prompt.Replace($"{{{kvp.Key}}}", kvp.Value);
            }

            // 标记为系统生成，便于与用户消息区分
            prompt = "[System] " + prompt;
            return prompt;
        }

        /// <summary>
        /// 获取本地化的触摸区域描述
        /// </summary>
        private string GetLocalizedTouchArea(TouchType touchType, string language)
        {
            string key;
            string defaultValue;

            switch (touchType)
            {
                case TouchType.Head:
                    key = "TouchArea.TouchArea_Head";
                    defaultValue = "head";
                    break;
                case TouchType.Body:
                    key = "TouchArea.TouchArea_Body";
                    defaultValue = "body";
                    break;
                case TouchType.Pinch:
                    key = "TouchArea.TouchArea_Pinch";
                    defaultValue = "face";
                    break;
                default:
                    return "unknown";
            }

            // 词条嵌在 TouchArea 节点下，必须走完整路径 —— 早先写成顶层的 "TouchArea_Head"，
            // SelectToken 取不到，Get 又回落成非空的 "[TouchArea_Head]"，
            // 于是下面的 IsNullOrEmpty 兜底从来不触发，模型收到的就是那个方括号字面量。
            // 顺手把 defaultValue 真正传进去，缺词条时才会落到 head/body/face 而不是占位串。
            return LanguageHelper.Get(key, language, defaultValue);
        }

        /// <summary>
        /// 获取当前宠物心情值
        /// </summary>
        private double GetPetMood()
        {
            try
            {
                return _mainWindow?.Main?.Core?.Save?.Feeling ?? 50.0;
            }
            catch (Exception ex)
            {
                Logger.Log($"Error getting pet mood: {ex.Message}");
            }
            return 50.0; // 默认值
        }

        /// <summary>
        /// 获取当前宠物健康值
        /// </summary>
        private double GetPetHealth()
        {
            try
            {
                return _mainWindow?.Main?.Core?.Save?.Health ?? 50.0;
            }
            catch (Exception ex)
            {
                Logger.Log($"Error getting pet health: {ex.Message}");
            }
            return 50.0; // 默认值
        }

        internal static bool IsSyntheticTouch(IMainWindow window, TouchType type) =>
            _syntheticTouch.Window is not null && ReferenceEquals(_syntheticTouch.Window, window) && _syntheticTouch.Type == type;

        internal static void DisplayTouch(IMainWindow window, TouchType type, Action display)
        {
            var previous = _syntheticTouch;
            _syntheticTouch = (window, type);
            try { display(); }
            finally { _syntheticTouch = previous; }
        }

        // Avalonia 的 Display 会同步切到 UI 线程，合成动作的标记必须在同一线程设置。
        internal static bool DisplayPinch(IMainWindow window)
        {
#if VPET_AVALONIA
            if (!VPetLLM.UiDispatcher.CheckAccess())
                return VPetLLM.UiDispatcher.Invoke(() => DisplayPinch(window));
#endif
            bool displayed = false;
            DisplayTouch(window, TouchType.Pinch, () => displayed = VPetHostAdapter.TryDisplayPinch(window));
            return displayed;
        }

        /// <summary>
        /// 清理资源
        /// </summary>
        public void Dispose()
        {
            try
            {
                lock (_actionStateLock)
                {
                    if (_disposed) return;
                    _disposed = true;
                    if (_registeredMain is null) return;
                    _registeredMain.Event_TouchHead -= OnTouchHead;
                    _registeredMain.Event_TouchBody -= OnTouchBody;
                    _registeredMain.GraphDisplayHandler -= OnGraphDisplayed;
                    _registeredMain = null;
                    UpdateRaised(null);
                }
                Logger.Log("TouchInteractionHandler disposed successfully.");
            }
            catch (Exception ex)
            {
                Logger.Log($"Error disposing TouchInteractionHandler: {ex.Message}");
            }
        }


    }

    /// <summary>
    /// 触摸交互记录
    /// </summary>
    public class TouchInteraction
    {
        public TouchType Type { get; set; }
        public DateTime Timestamp { get; set; }
        public int ConsecutiveCount { get; set; }
        public double PetMood { get; set; }
        public double PetHealth { get; set; }
    }

    /// <summary>
    /// 触摸类型
    /// </summary>
    public enum TouchType
    {
        Head,   // 摸头
        Body,   // 摸身体
        Pinch   // 捏脸
    }
}
