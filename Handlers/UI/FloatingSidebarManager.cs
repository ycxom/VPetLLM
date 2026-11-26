#if VPET_AVALONIA
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
#else
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
#endif
using VPetLLM.UI.Controls;
using VPetLLM.Utils.Localization;
using VPetLLMPlugin.UI.Controls;

namespace VPetLLM.Handlers.UI
{
    /// <summary>
    /// 悬浮侧边栏管理器 - 采用 DemoClock TimeClock 的实现方式
    /// 使用 UserControl 而非独立 Window，通过 UIGrid 插入到 VPet 主界面
    /// </summary>
    public class FloatingSidebarManager : IDisposable
    {
        private readonly VPetLLM _vpetLLM;
        private FloatingSidebar? _sidebar;
        private DispatcherTimer? _settingsCheckTimer;
        private bool _isDisposed = false;

        // 活动会话计数器，用于跟踪是否有活动的处理
        private int _activeSessionCount = 0;
        private readonly object _sessionLock = new object();

        // 最近一次状态。独立于侧边栏控件存在，侧边栏没开时也有效
        private volatile VPetLLMStatus _lastStatus = VPetLLMStatus.Idle;

        // 动态位置监控 - 防止侧边栏显示到屏幕外部
        private DispatcherTimer? _positionMonitorTimer;
        private SidebarPosition _currentDisplayPosition = SidebarPosition.Right;

#if VPET_AVALONIA
        public bool IsVisible => _sidebar?.IsVisible == true;
#else
        public bool IsVisible => _sidebar?.Visibility == Visibility.Visible;
#endif
        public FloatingSidebar? Sidebar => _sidebar;

        public FloatingSidebarManager(VPetLLM vpetLLM)
        {
            _vpetLLM = vpetLLM ?? throw new ArgumentNullException(nameof(vpetLLM));

            SubscribeToSettingsWindowEvents();
            Logger.Log("FloatingSidebarManager initialized (UserControl mode)");
        }

        /// <summary>
        /// 订阅设置窗口事件
        /// </summary>
        private void SubscribeToSettingsWindowEvents()
        {
            try
            {
                _settingsCheckTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(500)
                };

                bool wasSettingsWindowOpen = false;

                _settingsCheckTimer.Tick += (s, e) =>
                {
                    try
                    {
                        bool isSettingsWindowOpen = _vpetLLM.SettingWindow?.IsVisible == true;

                        if (wasSettingsWindowOpen && !isSettingsWindowOpen)
                        {
                            OnSettingsWindowClosed();
                        }

                        wasSettingsWindowOpen = isSettingsWindowOpen;
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"Error checking settings window state: {ex.Message}");
                    }
                };

                _settingsCheckTimer.Start();
            }
            catch (Exception ex)
            {
                Logger.Log($"Error subscribing to settings window events: {ex.Message}");
            }
        }

        /// <summary>
        /// 设置窗口关闭时的处理
        /// </summary>
        private void OnSettingsWindowClosed()
        {
            try
            {
                var settings = GetFloatingSidebarSettings();
                ApplyConfiguration(settings);

                if (settings.IsEnabled && !IsVisible)
                {
                    Show();
                }
                else if (!settings.IsEnabled && IsVisible)
                {
                    Hide();
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Error handling settings window close: {ex.Message}");
            }
        }

        /// <summary>
        /// 显示侧边栏
        /// </summary>
        public void Show()
        {
            try
            {
                if (_isDisposed)
                {
                    Logger.Log("Cannot show sidebar: manager is disposed");
                    return;
                }

                if (_sidebar is null)
                {
                    CreateSidebar();
                }

                if (_sidebar is not null)
                {
                    _sidebar.Show();
                    RefreshButtons();
                    Logger.Log("Floating sidebar shown");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Error showing sidebar: {ex.Message}");
            }
        }

        /// <summary>
        /// 隐藏侧边栏
        /// </summary>
        public void Hide()
        {
            try
            {
                _sidebar?.Hide();
                Logger.Log("Floating sidebar hidden");
            }
            catch (Exception ex)
            {
                Logger.Log($"Error hiding sidebar: {ex.Message}");
            }
        }

        /// <summary>
        /// 创建侧边栏 UserControl
        /// </summary>
        private void CreateSidebar()
        {
            try
            {
#if VPET_AVALONIA
                if (!Dispatcher.UIThread.CheckAccess())
                {
                    Dispatcher.UIThread.Invoke(CreateSidebar);
#else
                if (!Application.Current.Dispatcher.CheckAccess())
                {
                    Application.Current.Dispatcher.Invoke(CreateSidebar);
#endif
                    return;
                }

                CleanupSidebar();

                _sidebar = new FloatingSidebar();

                // 应用配置
                var settings = GetFloatingSidebarSettings();
                _sidebar.DefaultOpacity = settings.InactiveOpacity;
                _sidebar.ActiveOpacity = settings.DefaultOpacity;
                _sidebar.PlaceAutoBack = settings.AutoHide;
                _sidebar.AutoBackDelay = settings.AutoHideDelay * 1000;

                // 设置位置
                ApplyPositionSettings(settings);

                // 初始化并插入到 VPet UIGrid
                _sidebar.Initialize(_vpetLLM);

                // 记录当前显示位置并启动位置监控
                _currentDisplayPosition = settings.Position;
                StartPositionMonitoring();

                // 订阅事件
                _sidebar.ButtonClicked += OnButtonClicked;
                _sidebar.SidebarClosed += OnSidebarClosed;
                _sidebar.InterruptRequested += OnInterruptRequested;

                Logger.Log("Sidebar UserControl created and inserted into UIGrid");
            }
            catch (Exception ex)
            {
                Logger.Log($"Error creating sidebar: {ex.Message}");
                _sidebar = null;
            }
        }

        /// <summary>
        /// 应用位置设置（从配置）
        /// </summary>
        private void ApplyPositionSettings(FloatingSidebarSettings settings)
        {
            ApplyPosition(settings.Position, settings);
            _currentDisplayPosition = settings.Position;
        }

        /// <summary>
        /// 应用位置（通用方法，供配置和动态调整共用）
        /// </summary>
        private void ApplyPosition(SidebarPosition position, FloatingSidebarSettings settings)
        {
            if (_sidebar is null) return;

            // 使用 VerticalAlignment.Top 配合 Margin 来定位，避免层级切换时的位置跳动
            // 因为 UIGrid 和 UIGrid_Back 都是 VerticalAlignment="Top" 的 Grid
            switch (position)
            {
                case SidebarPosition.Left:
                    _sidebar.HorizontalAlignment = HorizontalAlignment.Left;
                    _sidebar.VerticalAlignment = VerticalAlignment.Top;
                    _sidebar.Margin = new Thickness(10 + settings.CustomOffsetX, 200 + settings.CustomOffsetY, 0, 0);
                    _sidebar.SetOrientation(Orientation.Vertical);
                    break;
                case SidebarPosition.Right:
                    _sidebar.HorizontalAlignment = HorizontalAlignment.Right;
                    _sidebar.VerticalAlignment = VerticalAlignment.Top;
                    _sidebar.Margin = new Thickness(0, 200 + settings.CustomOffsetY, 10 + settings.CustomOffsetX, 0);
                    _sidebar.SetOrientation(Orientation.Vertical);
                    break;
                case SidebarPosition.Top:
                    _sidebar.HorizontalAlignment = HorizontalAlignment.Center;
                    _sidebar.VerticalAlignment = VerticalAlignment.Top;
                    _sidebar.Margin = new Thickness(settings.CustomOffsetX, 10 + settings.CustomOffsetY, 0, 0);
                    _sidebar.SetOrientation(Orientation.Horizontal);
                    break;
                case SidebarPosition.Bottom:
                    _sidebar.HorizontalAlignment = HorizontalAlignment.Center;
                    _sidebar.VerticalAlignment = VerticalAlignment.Top;
                    // 使用 Margin.Top 来定位到底部 (500 - 控件高度约50 - 10边距)
                    _sidebar.Margin = new Thickness(settings.CustomOffsetX, 440 + settings.CustomOffsetY, 0, 0);
                    _sidebar.SetOrientation(Orientation.Horizontal);
                    break;
                default:
                    _sidebar.HorizontalAlignment = HorizontalAlignment.Right;
                    _sidebar.VerticalAlignment = VerticalAlignment.Top;
                    _sidebar.Margin = new Thickness(0, 200 + settings.CustomOffsetY, 10, 0);
                    _sidebar.SetOrientation(Orientation.Vertical);
                    break;
            }
        }

        #region 动态位置监控 - 防止侧边栏显示到屏幕外部

        /// <summary>
        /// 启动位置监控
        /// </summary>
        private void StartPositionMonitoring()
        {
            StopPositionMonitoring();

            _positionMonitorTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(200)
            };
            _positionMonitorTimer.Tick += PositionMonitor_Tick;
            _positionMonitorTimer.Start();

            // 同时订阅窗口 LocationChanged 事件，获得更即时的响应
            try
            {
                if (_vpetLLM.MW is Window window)
                {
#if VPET_AVALONIA
                    window.PositionChanged += Window_LocationChanged;
#else
                    window.LocationChanged += Window_LocationChanged;
#endif
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Could not subscribe to LocationChanged: {ex.Message}");
            }

            Logger.Log("Sidebar position monitoring started");
        }

        /// <summary>
        /// 停止位置监控
        /// </summary>
        private void StopPositionMonitoring()
        {
            _positionMonitorTimer?.Stop();
            _positionMonitorTimer = null;

            try
            {
                if (_vpetLLM.MW is Window window)
                {
#if VPET_AVALONIA
                    window.PositionChanged -= Window_LocationChanged;
#else
                    window.LocationChanged -= Window_LocationChanged;
#endif
                }
            }
            catch { }
        }

        private void Window_LocationChanged(object? sender, EventArgs e)
        {
            CheckAndAdjustSidebarPosition();
        }

        private void PositionMonitor_Tick(object? sender, EventArgs e)
        {
            CheckAndAdjustSidebarPosition();
        }

        /// <summary>
        /// 检查并动态调整侧边栏位置，防止显示到屏幕外部
        /// 参考 VPet 提交 716108c3 的 MoveSideHideCheck 逻辑，
        /// 使用 Controller.GetWindowsDistanceLeft/Right/Up/Down 检测屏幕边界
        /// </summary>
        private void CheckAndAdjustSidebarPosition()
        {
            if (_sidebar is null || !IsVisible || _isDisposed) return;

            try
            {
                var settings = GetFloatingSidebarSettings();
                var controller = _vpetLLM.MW?.Core?.Controller;
                if (controller is null) return;

                var distLeft = controller.GetWindowsDistanceLeft();
                var distRight = controller.GetWindowsDistanceRight();
                var distUp = controller.GetWindowsDistanceUp();
                var distDown = controller.GetWindowsDistanceDown();

                var configPos = settings.Position;

                // 自定义位置不做动态调整
                if (configPos == SidebarPosition.Custom) return;

                var targetPos = configPos;

                // 当窗口边缘超出屏幕时（距离 < 0），将侧边栏移动到可见的一侧
                switch (configPos)
                {
                    case SidebarPosition.Right:
                        if (distRight < 0)
                            targetPos = distLeft >= 0 ? SidebarPosition.Left : SidebarPosition.Top;
                        break;
                    case SidebarPosition.Left:
                        if (distLeft < 0)
                            targetPos = distRight >= 0 ? SidebarPosition.Right : SidebarPosition.Top;
                        break;
                    case SidebarPosition.Top:
                        if (distUp < 0)
                            targetPos = distDown >= 0 ? SidebarPosition.Bottom : SidebarPosition.Right;
                        break;
                    case SidebarPosition.Bottom:
                        if (distDown < 0)
                            targetPos = distUp >= 0 ? SidebarPosition.Top : SidebarPosition.Right;
                        break;
                }

                // 仅当位置发生变化时才更新
                if (targetPos != _currentDisplayPosition)
                {
                    var previousPos = _currentDisplayPosition;
                    ApplyPosition(targetPos, settings);
                    _currentDisplayPosition = targetPos;
                    Logger.Log($"Sidebar dynamically moved: {previousPos} -> {targetPos} (configured: {configPos})");
                }
            }
            catch (Exception ex)
            {
                // GetWindowsDistance 方法可能在某些版本不可用，记录错误并禁用监控
                Logger.Log($"Position monitoring error (disabling): {ex.Message}");
                StopPositionMonitoring();
            }
        }

        #endregion

        /// <summary>
        /// 清理侧边栏资源
        /// </summary>
        private void CleanupSidebar()
        {
            try
            {
                StopPositionMonitoring();

                if (_sidebar is not null)
                {
                    _sidebar.ButtonClicked -= OnButtonClicked;
                    _sidebar.SidebarClosed -= OnSidebarClosed;
                    _sidebar.InterruptRequested -= OnInterruptRequested;
                    _sidebar.Dispose();
                    _sidebar = null;
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Error cleaning up sidebar: {ex.Message}");
            }
        }

        /// <summary>
        /// 刷新按钮
        /// </summary>
        public void RefreshButtons()
        {
            try
            {
                if (_sidebar is null) return;

                var settings = GetFloatingSidebarSettings();
                var enabledButtons = settings.EnabledButtons ?? SidebarButton.GetDefaultButtons().Select(b => b.ButtonId).ToList();

                // 清除现有按钮
                var currentButtons = _sidebar.GetButtonIds();
                foreach (var buttonId in currentButtons)
                {
                    _sidebar.RemoveButton(buttonId);
                }

                // 添加启用的按钮
                var allButtons = SidebarButton.GetDefaultButtons();
                var buttonsToAdd = allButtons
                    .Where(b => enabledButtons.Contains(b.ButtonId))
                    .OrderBy(b => settings.ButtonOrder?.ContainsKey(b.ButtonId) == true ? settings.ButtonOrder[b.ButtonId] : b.Order)
                    .ToList();

                foreach (var button in buttonsToAdd)
                {
                    if (button.ButtonId == "asr")
                    {
                        bool asrAvailable = IsASRAvailable();
                        button.IsEnabled = asrAvailable;
                        if (!asrAvailable)
                        {
                            button.ToolTip = LocalizationService.Instance["FloatingSidebar.VoiceInputDisabled"]
                                ?? "语音输入未启用，请在设置中配置ASR";
                        }
                    }
                    else if (button.ButtonId == "screenshot")
                    {
                        bool screenshotAvailable = IsScreenshotAvailable();
                        button.IsEnabled = screenshotAvailable;
                        if (!screenshotAvailable)
                        {
                            button.ToolTip = LocalizationService.Instance["FloatingSidebar.ScreenshotDisabled"]
                                ?? "截图功能未启用，请在设置中配置截图";
                        }
                    }
                    _sidebar.AddButton(button);
                }

            }
            catch (Exception ex)
            {
                Logger.Log($"Error refreshing buttons: {ex.Message}");
            }
        }
        /// <summary>
        /// 更新VPetLLM状态灯
        /// </summary>
        /// <param name="status">新状态</param>
        public void UpdateStatus(VPetLLMStatus status)
        {
            // 状态记在管理器上，而不是只记在侧边栏控件里：
            // 侧边栏被用户关掉时控件根本不存在，但"当前是否在响应"这个信息
            // 输入框上的中断按钮同样要用
            _lastStatus = status;

            try
            {
                if (_sidebar is not null && !_isDisposed)
                {
                    _sidebar.UpdateStatusLight(status);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Error updating VPetLLM status: {ex.Message}");
            }

            // 状态变化可能意味着中断按钮该出现或该消失
            try { global::VPetLLM.UI.Controls.TalkBoxInterruptButton.Refresh(); }
            catch (Exception ex) { Logger.Log($"Error refreshing bubble interrupt button: {ex.Message}"); }
        }

        /// <summary>
        /// 获取当前状态
        /// </summary>
        /// <returns>当前VPetLLM状态</returns>
        public VPetLLMStatus GetCurrentStatus() => _lastStatus;

        /// <summary>
        /// 当前是否有一轮对话正在进行（可中断）
        /// </summary>
        public bool IsBusy =>
            _lastStatus == VPetLLMStatus.Processing
            || _lastStatus == VPetLLMStatus.Outputting
            || _lastStatus == VPetLLMStatus.PluginExecuting;

        /// <summary>
        /// 示例：设置处理请求状态
        /// 在VPetLLM开始处理用户请求时调用
        /// </summary>
        public void SetProcessingStatus()
        {
            UpdateStatus(VPetLLMStatus.Processing);
        }

        /// <summary>
        /// 示例：设置输出响应状态
        /// 在VPetLLM开始输出响应时调用
        /// </summary>
        public void SetOutputtingStatus()
        {
            UpdateStatus(VPetLLMStatus.Outputting);
        }

        /// <summary>
        /// 示例：设置错误状态
        /// 在VPetLLM遇到错误时调用
        /// </summary>
        public void SetErrorStatus()
        {
            UpdateStatus(VPetLLMStatus.Error);
        }

        /// <summary>
        /// 设置插件执行状态
        /// 在VPetLLM执行插件时调用，显示蓝色状态灯
        /// </summary>
        public void SetPluginExecutingStatus()
        {
            Logger.Log("FloatingSidebarManager: SetPluginExecutingStatus called");
            UpdateStatus(VPetLLMStatus.PluginExecuting);
        }

        /// <summary>
        /// 开始一个活动会话
        /// 在开始处理用户输入或AI回复时调用
        /// </summary>
        /// <param name="source">调用源（可选），用于调试</param>
        public void BeginActiveSession(string source = null)
        {
            lock (_sessionLock)
            {
                _activeSessionCount++;
                var sourceInfo = string.IsNullOrEmpty(source) ? "" : $", source = {source}";
                Logger.Log($"FloatingSidebarManager: BeginActiveSession, count = {_activeSessionCount}{sourceInfo}");
            }
        }

        /// <summary>
        /// 结束一个活动会话
        /// 在处理完成时调用，如果没有其他活动会话则设置Idle状态
        /// </summary>
        /// <param name="source">调用源（可选），用于调试</param>
        public void EndActiveSession(string source = null)
        {
            bool shouldSetIdle = false;
            lock (_sessionLock)
            {
                if (_activeSessionCount > 0)
                {
                    _activeSessionCount--;
                }
                shouldSetIdle = _activeSessionCount == 0;
                var sourceInfo = string.IsNullOrEmpty(source) ? "" : $", source = {source}";
                Logger.Log($"FloatingSidebarManager: EndActiveSession, count = {_activeSessionCount}, shouldSetIdle = {shouldSetIdle}{sourceInfo}");
            }

            if (shouldSetIdle)
            {
                UpdateStatus(VPetLLMStatus.Idle);
            }
        }

        /// <summary>
        /// 获取当前活动会话数
        /// </summary>
        public int ActiveSessionCount
        {
            get
            {
                lock (_sessionLock)
                {
                    return _activeSessionCount;
                }
            }
        }

        /// <summary>
        /// 示例：设置待机状态
        /// 在VPetLLM完成操作或空闲时调用
        /// 注意：优先使用 EndActiveSession() 来管理状态，此方法会强制设置Idle
        /// </summary>
        public void SetIdleStatus()
        {
            // 重置活动会话计数器
            lock (_sessionLock)
            {
                _activeSessionCount = 0;
            }
            UpdateStatus(VPetLLMStatus.Idle);
        }

        /// <summary>
        /// 侧边栏状态按钮请求中断
        /// </summary>
        private void OnInterruptRequested(object? sender, EventArgs e)
        {
            InterruptCurrentSession();
        }

        /// <summary>
        /// 中断当前这一轮对话：取消在途的 LLM 请求，停掉还没播完的语音和还没输出完的气泡，
        /// 并把状态灯直接归位到待机。
        ///
        /// 会话计数器一并清零 —— 被中断的那些 BeginActiveSession 不会再走到自己的
        /// EndActiveSession，计数不清零的话下一轮的状态灯就再也回不到 Idle。
        /// </summary>
        /// <returns>true 表示确实中断了一轮进行中的对话</returns>
        public bool InterruptCurrentSession() => _vpetLLM.InterruptCurrentResponse();

        /// <summary>
        /// 测试状态灯功能 - 循环显示所有状态
        /// </summary>
        public void TestStatusLight()
        {
            try
            {
                Logger.Log("Starting status light test...");

                // 使用定时器循环显示不同状态
                var testTimer = new System.Timers.Timer(2000); // 每2秒切换一次
                var statusIndex = 0;
                var statuses = new[] { VPetLLMStatus.Processing, VPetLLMStatus.Outputting, VPetLLMStatus.Error, VPetLLMStatus.Idle };

                testTimer.Elapsed += (s, e) =>
                {
                    try
                    {
                        var status = statuses[statusIndex % statuses.Length];
                        UpdateStatus(status);
                        Logger.Log($"Test: Status changed to {status}");
                        statusIndex++;

                        // 测试完成后停止
                        if (statusIndex >= statuses.Length * 2)
                        {
                            testTimer.Stop();
                            testTimer.Dispose();
                            Logger.Log("Status light test completed");
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"Error in status light test: {ex.Message}");
                    }
                };

                testTimer.Start();
            }
            catch (Exception ex)
            {
                Logger.Log($"Error starting status light test: {ex.Message}");
            }
        }

        /// <summary>
        /// 应用配置
        /// </summary>
        public void ApplyConfiguration(FloatingSidebarSettings settings)
        {
            try
            {
                if (_sidebar is null) return;

                _sidebar.DefaultOpacity = settings.InactiveOpacity;
                _sidebar.ActiveOpacity = settings.DefaultOpacity;
                _sidebar.PlaceAutoBack = settings.AutoHide;
                _sidebar.AutoBackDelay = settings.AutoHideDelay * 1000;

                ApplyPositionSettings(settings);
                RefreshButtons();

                // 如果禁用了自动隐藏，确保控件在前层并且可点击
                if (!settings.AutoHide)
                {
                    _sidebar.BringToFront();
                }

            }
            catch (Exception ex)
            {
                Logger.Log($"Error applying configuration: {ex.Message}");
            }
        }

        /// <summary>
        /// 检查ASR是否可用
        /// </summary>
        private bool IsASRAvailable()
        {
            try
            {
                return _vpetLLM.Settings?.ASR?.IsEnabled == true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 检查截图功能是否可用
        /// </summary>
        private bool IsScreenshotAvailable()
        {
            try
            {
                return _vpetLLM.Settings?.Screenshot?.IsEnabled == true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 获取悬浮侧边栏设置
        /// </summary>
        private FloatingSidebarSettings GetFloatingSidebarSettings()
        {
            try
            {
                var settings = _vpetLLM.Settings?.FloatingSidebar;

                if (settings is null)
                {
                    Logger.Log("FloatingSidebar settings is null, creating default settings");
                    return new FloatingSidebarSettings();
                }

                if (settings.ValidateAndRepair())
                {
                    Logger.Log("FloatingSidebar settings were repaired");
                    try { _vpetLLM.Settings?.Save(); } catch { }
                }

                return settings;
            }
            catch (Exception ex)
            {
                Logger.Log($"Error getting sidebar settings: {ex.Message}");
                return new FloatingSidebarSettings();
            }
        }

        private void OnButtonClicked(object? sender, SidebarButtonClickedEventArgs e)
        {
            try
            {
                var allButtons = SidebarButton.GetDefaultButtons();
                var button = allButtons.FirstOrDefault(b => b.ButtonId == e.ButtonId);

                if (button is not null)
                {
                    try
                    {
                        button.ExecuteAction(_vpetLLM);
                    }
                    catch (Exception actionEx)
                    {
                        Logger.Log($"Error executing button action '{e.ButtonId}': {actionEx.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Error handling button click: {ex.Message}");
            }
        }

        private void OnSidebarClosed(object? sender, EventArgs e)
        {
            try
            {
                var settings = GetFloatingSidebarSettings();
                settings.IsEnabled = false;
                _vpetLLM.Settings.Save();
                Logger.Log("Sidebar closed by user");
            }
            catch (Exception ex)
            {
                Logger.Log($"Error handling sidebar close: {ex.Message}");
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_isDisposed) return;

            try
            {
                if (disposing)
                {
                    StopPositionMonitoring();
                    _settingsCheckTimer?.Stop();
                    _settingsCheckTimer = null;
                    CleanupSidebar();
                }

                _isDisposed = true;
                Logger.Log("FloatingSidebarManager disposed");
            }
            catch (Exception ex)
            {
                Logger.Log($"Error disposing FloatingSidebarManager: {ex.Message}");
                _isDisposed = true;
            }
        }

        ~FloatingSidebarManager()
        {
            Dispose(false);
        }
    }
}