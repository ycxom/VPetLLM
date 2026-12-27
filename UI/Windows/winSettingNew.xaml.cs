using Newtonsoft.Json.Linq;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.Http;
#if VPET_AVALONIA
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using SettingsElement = Avalonia.Controls.Control;
#else
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using SettingsElement = System.Windows.FrameworkElement;
#endif
using VPetLLM.Services;
using VPetLLM.UI.Controls;
using VPetLLM.Utils.Common;
using VPetLLM.Utils.Data;
using VPetLLM.Utils.Localization;
using VPetLLM.Utils.Plugin;
using VPetLLM.Core.Data.Models;
using VPetLLM.Core.Services;

namespace VPetLLM.UI.Windows
{
    /// <summary>
    /// Display wrapper for Skill items in the DataGrid
    /// </summary>
    public class SkillDisplayItem
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string TriggerHint { get; set; } = "";
        public string ActionTemplate { get; set; } = "";
        public int UseCount { get; set; }
        public bool Enabled { get; set; } = true;
        public DateTime CreatedAt { get; set; }
        public DateTime? LastUsed { get; set; }

        public static List<SkillDisplayItem> FromSkills(List<Skill> skills)
        {
            return skills.Select(s => new SkillDisplayItem
            {
                Id = s.Id,
                Name = s.Name,
                Description = s.Description,
                TriggerHint = s.TriggerHint,
                ActionTemplate = s.ActionTemplate,
                UseCount = s.UseCount,
                Enabled = s.Enabled,
                CreatedAt = s.CreatedAt,
                LastUsed = s.LastUsed
            }).ToList();
        }
    }


    /// <summary>
    /// JSON import model for skills (only user-defined fields, no stats)
    /// </summary>
    public class SkillImportItem
    {
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string TriggerHint { get; set; } = "";
        public string ActionTemplate { get; set; } = "";
        public bool Enabled { get; set; } = true;
    }

    /// <summary>
    /// JSON export model for skills (strips runtime stats)
    /// </summary>
    public class SkillExportItem
    {
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string TriggerHint { get; set; } = "";
        public string ActionTemplate { get; set; } = "";
        public bool Enabled { get; set; } = true;
    }
    public partial class winSettingNew : Window
    {
        /// <summary>
        /// 动态窗口标题支持
        /// 根据VPetLLM是否为默认插件显示不同的标题
        /// </summary>
        public string WindowTitle
        {
            get
            {
                try
                {
                    // 确保语言资源已加载
                    if (string.IsNullOrEmpty(LocalizationService.Instance.LangCode))
                    {
                        LocalizationService.Instance.ChangeLanguage(_plugin?.Settings?.Language ?? "zh-hans");
                    }

                    // 如果 DefaultPluginChecker 存在且插件已初始化，检查是否需要添加横幅
                    if (_plugin is not null)
                    {
                        bool isDefaultPlugin = _plugin.IsVPetLLMDefaultPlugin();
                        if (!isDefaultPlugin)
                        {
                            // 返回带横幅的标题
                            return WindowTitleConstants.GetNonDefaultModeTitle();
                        }
                    }
                }
                catch (Exception ex)
                {
                    // 如果检查默认插件状态时出错，使用默认标题
                    Logger.Log($"获取窗口标题时出错: {ex.Message}");
                }

                // 返回默认标题
                return WindowTitleConstants.GetDefaultModeTitle();
            }
        }

        /// <summary>
        /// 取插件（含禁用插件）的本地化描述。禁用插件绝不会因此被启动——
        /// 具体做法见 <see cref="PluginDescriptionProbe"/>。
        /// </summary>
        private string GetPluginDescription(IVPetLLMPlugin plugin, string langCode)
            => PluginDescriptionProbe.Get(plugin, _plugin, langCode);

        private readonly global::VPetLLM.VPetLLM _plugin;

        // 自动保存相关字段
        private DispatcherTimer? _autoSaveTimer;
        // 密钥输入专用去抖保存计时器（避免每次按键均保存）
        private DispatcherTimer? _secretSaveTimer;

        // 打开一次设置窗口会从两条路径各做一次 TTS 插件检测（反射扫描全部已知插件）。
        // 传批次 ID 即可走 TTSPluginDetector 的 5 秒缓存，第二次直接命中。
        private const string TTSDetectCacheBatch = "settings-window";

        // 挂在单例/静态对象上的事件处理器。
        // 这两个源的生命周期比窗口长，处理器又捕获了 this，不在关窗时摘掉的话
        // 每开一次设置界面就会把一整个窗口（连同它所有控件、插件列表、模型缓存）
        // 永久留在内存里。必须存成字段才能取消订阅——匿名 lambda 是摘不掉的。
        private global::System.ComponentModel.PropertyChangedEventHandler? _localizationChangedHandler;
        private global::System.Collections.Specialized.NotifyCollectionChangedEventHandler? _logsChangedHandler;
        private bool _logCountPending;
        // Gemini 列表刷新去抖计时器（避免每次键入都刷新列表导致重绘卡顿）
        private bool _hasUnsavedChanges = false;
        private bool _aboutTabLoaded = false;
        private readonly object _saveLock = new object();
        // 合并异步保存标记，防止重复排队
        private bool _isSaveScheduled = false;
        // UI 就绪标记：Loaded 后才允许保存，避免初始化阶段触发立即保存导致 NRE
        private bool _isReadyToSave = false;
        private bool _isLoadingSettings = false;
        private bool _isLoadingMultimodalSettings = false;
        private bool _isSaving = false;
        private bool _uiSettingsChanged = false;

        // 插件安装/更新/卸载的串行队列：连点多个「更新」时把它们排成一列依次跑，
        // 批次结束只弹一个汇总框、只刷一次列表。详见 PluginOperationQueue。
        private PluginOperationQueue? _pluginOpQueue;
        private readonly PluginStoreService _pluginStore;

        // 刷新插件列表的重入闸。程序化刷新传进来的 sender 是窗口不是按钮，
        // 原来那句「button.IsEnabled 防重复点击」对它一点用都没有，
        // 于是一次批量更新能把整表重算十几遍——每遍都在 UI 线程上给每个插件算 SHA256。
        private bool _isRefreshingPluginList = false;
        // 刷新在跑的时候又来了请求：不丢，记一笔，跑完补刷一次。
        private bool _pluginListRefreshQueued = false;

        // TTS服务
        private UtilsTTSService? _ttsService;

        // 视觉节点集合（用于多模态提供商配置）
        private System.Collections.ObjectModel.ObservableCollection<Configuration.SelectableVisionNode> _visionNodes = new();

        private static void SetControlVisibility(SettingsElement element, bool isVisible)
        {
#if VPET_AVALONIA
            element.IsVisible = isVisible;
#else
            element.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
#endif
        }

#if VPET_AVALONIA
        private Control? FindName(string name) => this.FindControl<Control>(name);

        private static object? GetControlToolTip(Control control) => ToolTip.GetTip(control);

        private void AboutTab_SelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(sender, e.Source) || Tabs_Settings.SelectedItem != Tab_About || _aboutTabLoaded)
                return;
            _aboutTabLoaded = true;
            LoadAboutTabInfo();
        }

        private void VisionNodeCheckBox_IsCheckedChanged(object sender, RoutedEventArgs e)
        {
            if (sender is CheckBox { IsChecked: true })
                VisionNodeCheckBox_Checked(sender, e);
            else
                VisionNodeCheckBox_Unchecked(sender, e);
        }
#else
        private static object? GetControlToolTip(FrameworkElement control) => control.ToolTip;
#endif

#if VPET_AVALONIA
        public winSettingNew()
            : this(global::VPetLLM.VPetLLM.Instance ?? throw new InvalidOperationException("VPetLLM is not initialized."))
        {
        }
#endif

        public winSettingNew(global::VPetLLM.VPetLLM plugin)
        {
            InitializeComponent();
            _plugin = plugin;
            _pluginStore = new PluginStoreService(plugin);
            _pluginOpQueue = new PluginOperationQueue(OnPluginBatchCompletedAsync);
            Cb_ShowOnboardingOnStartup.IsChecked = plugin.Settings.ShowOnboardingOnStartup;

            // 初始化触摸反馈设置控件
            InitializeTouchFeedbackSettings();
            _plugin.SettingWindow = this;
            Closed += Window_Closed;

            _plugin.TTSServiceAvailabilityChanged += OnTTSServiceAvailabilityChanged;

            Loaded += async (s, e) =>
            {
                _isLoadingSettings = true;

                // 打开设置窗口时立即检查Free配置更新（后台执行，不阻塞UI加载）
                _ = _plugin.CheckFreeConfigUpdateAsync();

                // 顺带让 Free 的工具能力探测重新开始：云端随时可能换模型，
                // 而"不支持"的结论如果一直压着，用户没有任何手段让新模型的能力生效。
                // 打开设置窗口是用户唯一可依赖的重置入口（另一个是重启）。
                global::VPetLLM.Core.Tools.FreeToolCapability.Reset();

                await LoadSettingsAsync();

                LanguageHelper.ReloadLanguages();
                LocalizationService.Instance.ChangeLanguage(_plugin.Settings.Language);
                UpdateUIForLanguage();
                this.Title = WindowTitle;

                // Loaded 可能不止触发一次，重复订阅同样会累积
                if (_localizationChangedHandler is null)
                {
                    _localizationChangedHandler = (sender2, e2) =>
                    {
                        if (e2.PropertyName == "Item[]")
                        {
                            Dispatcher.InvokeAsync(new Action(() =>
                            {
                                UpdateUIForLanguage();
                                this.Title = WindowTitle;
                            }), DispatcherPriority.Background);
                        }
                    };
                    LocalizationService.Instance.PropertyChanged += _localizationChangedHandler;
                }
                Button_RefreshPlugins_Click(this, new RoutedEventArgs());

                PopulatePluginPanels();

                _ = Dispatcher.InvokeAsync(new Action(() =>
                {
                    LoadMultimodalProviderSettings();
                }), DispatcherPriority.ContextIdle);

                _ = Dispatcher.InvokeAsync(new Action(() =>
                {
                    var result = TTSPluginDetector.DetectAllOtherTTSPluginsWithCache(_plugin.MW, TTSDetectCacheBatch);
                    RefreshTTSPluginStatus(result.HasOtherEnabledTTSPlugin, result.EnabledPluginNames);
                }), DispatcherPriority.ContextIdle);

                _ = Dispatcher.InvokeAsync(new Action(() =>
                {
                    _isLoadingSettings = false;
                    _isReadyToSave = true;
                    _uiSettingsChanged = false;
                }), DispatcherPriority.ContextIdle);

#if VPET_AVALONIA
                Tabs_Settings.SelectionChanged += AboutTab_SelectionChanged;
#else
                if (FindName("Tab_About") is TabItem aboutTab)
                {
                    aboutTab.AddHandler(System.Windows.Controls.Primitives.Selector.SelectedEvent, new RoutedEventHandler((s2, e2) =>
                    {
                        if (!_aboutTabLoaded)
                        {
                            _aboutTabLoaded = true;
                            LoadAboutTabInfo();
                        }
                    }));
                }
#endif
            };
            // Ollama/Free/LMStudio/Gemini - 使用统一UI管理，这些Slider控件已不存在
            // TTS相关的Slider
            ((Slider)this.FindName("Slider_TTS_VolumeGain")).ValueChanged += Control_ValueChanged;
            ((Slider)this.FindName("Slider_TTS_Speed")).ValueChanged += Control_ValueChanged;

            // Add event handlers for all other controls
            ((ComboBox)this.FindName("ComboBox_Language")).SelectionChanged += Control_SelectionChanged;
            ((ComboBox)this.FindName("ComboBox_PromptLanguage")).SelectionChanged += Control_SelectionChanged;
            ((TextBox)this.FindName("TextBox_AiName")).TextChanged += Control_TextChanged;
            ((TextBox)this.FindName("TextBox_UserName")).TextChanged += Control_TextChanged;
            ((CheckBox)this.FindName("CheckBox_FollowVPetName")).Click += Control_Click;
            ((TextBox)this.FindName("TextBox_Role")).TextChanged += Control_TextChanged;
            ((CheckBox)this.FindName("CheckBox_EnableAppearance")).Click += Control_Click;
            ((TextBox)this.FindName("TextBox_Emphasis")).TextChanged += Control_TextChanged;
            // Ollama/Free/LMStudio/OpenAI/Gemini - 使用统一UI管理，暂不处理单一配置
            // OpenAI多节点配置 - 事件处理已移至多节点管理界面

            // Gemini/Free/LMStudio - 使用统一UI管理，暂不处理单一配置



            ((CheckBox)this.FindName("CheckBox_KeepContext")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_SeparateChatByProvider")).Click += Control_Click;
            if (this.FindName("CheckBox_RecordThinkingInContext") is CheckBox cbRecordThinkingClick)
                cbRecordThinkingClick.Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_EnableRecords")).Click += Control_Click;
            ((TextBox)this.FindName("TextBox_WeightDecayTurns")).TextChanged += Control_TextChanged;
            ((TextBox)this.FindName("TextBox_MaxRecordsLimit")).TextChanged += Control_TextChanged;
            ((CheckBox)this.FindName("CheckBox_EnableAction")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_EnableBuy")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_EnableState")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_EnableExtendedState")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_ReduceInputTokenUsage")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_EnableActionExecution")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_EnableMove")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_EnableTime")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_EnableLiveMode")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_LimitStateChanges")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_EnableBubbleExclusive")).Click += Control_Click;
            // 上下文模式选择（替代旧的 CheckBox_EnableHistoryCompression）
            if (this.FindName("ComboBox_ContextMode") is ComboBox cmbCtxMode)
            {
                cmbCtxMode.SelectionChanged += Control_SelectionChanged;
                cmbCtxMode.SelectionChanged += ComboBox_ContextMode_SelectionChanged;
            }
            ((CheckBox)this.FindName("CheckBox_EnableVPetSettingsControl")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_EnableMediaPlayback")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_EnableNativeToolCall")).Click += Control_Click;
            ((TextBox)this.FindName("TextBox_ToolCallRepeatLimit")).TextChanged += Control_TextChanged;
            ((TextBox)this.FindName("TextBox_ToolCallRepeatLimit")).TextChanged += ToolCallLimit_TextChanged;
            ((TextBox)this.FindName("TextBox_ToolCallMaxIterations")).TextChanged += Control_TextChanged;
            ((TextBox)this.FindName("TextBox_ToolCallMaxIterations")).TextChanged += ToolCallLimit_TextChanged;
            ((ComboBox)this.FindName("ComboBox_CompressionMode")).SelectionChanged += Control_SelectionChanged;
            ((TextBox)this.FindName("TextBox_HistoryCompressionThreshold")).TextChanged += Control_TextChanged;
            ((TextBox)this.FindName("TextBox_HistoryCompressionTokenThreshold")).TextChanged += Control_TextChanged;
            ((TextBox)this.FindName("TextBox_CompressionRetainCount")).TextChanged += Control_TextChanged;
            ((CheckBox)this.FindName("CheckBox_EnableAIRetainCount")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_EnableCompressionRecords")).Click += Control_Click;
            ((TextBox)this.FindName("TextBox_ExpertMemoryContextLength")).TextChanged += Control_TextChanged;
            // 向量检索（Embedding）控件：任一改动都需重建 ChatCore 才能让新的
            // EmbeddingService 生效，故都接 Control_* 以置 _uiSettingsChanged
            if (this.FindName("CheckBox_EmbeddingEnable") is CheckBox cbEmbEnableBind) cbEmbEnableBind.Click += Control_Click;
            if (this.FindName("ComboBox_EmbeddingSource") is ComboBox cbEmbSrcBind) cbEmbSrcBind.SelectionChanged += Control_SelectionChanged;
            if (this.FindName("ComboBox_EmbeddingProtocol") is ComboBox cbEmbProtoBind) cbEmbProtoBind.SelectionChanged += Control_SelectionChanged;
            if (this.FindName("TextBox_EmbeddingUrl") is TextBox tbEmbUrlBind) tbEmbUrlBind.TextChanged += Control_TextChanged;
            if (this.FindName("TextBox_EmbeddingApiKey") is TextBox tbEmbKeyBind) tbEmbKeyBind.TextChanged += Control_TextChanged;
            if (this.FindName("TextBox_EmbeddingModel") is TextBox tbEmbModelBind) tbEmbModelBind.TextChanged += Control_TextChanged;
            if (this.FindName("TextBox_EmbeddingMaxBatchSize") is TextBox tbEmbBatchBind) tbEmbBatchBind.TextChanged += Control_TextChanged;
            if (this.FindName("TextBox_EmbeddingMaxBackfill") is TextBox tbEmbBackfillBind) tbEmbBackfillBind.TextChanged += Control_TextChanged;
            if (this.FindName("TextBox_EmbeddingTimeout") is TextBox tbEmbTimeoutBind) tbEmbTimeoutBind.TextChanged += Control_TextChanged;
            ((CheckBox)this.FindName("CheckBox_LogAutoScroll")).Click += Control_Click;
            ((TextBox)this.FindName("TextBox_MaxLogCount")).TextChanged += Control_TextChanged;
            // Ollama/Free/LMStudio - 使用统一UI管理，暂不处理单一配置
            // OpenAI多节点配置 - 高级设置事件处理已移至多节点管理界面

            // Proxy settings
            ((CheckBox)this.FindName("CheckBox_Proxy_IsEnabled")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_Proxy_FollowSystemProxy")).Click += Control_Click;
            ((RadioButton)this.FindName("RadioButton_Proxy_Http")).Click += Control_Click;
            ((RadioButton)this.FindName("RadioButton_Proxy_Socks")).Click += Control_Click;
            ((TextBox)this.FindName("TextBox_Proxy_Address")).TextChanged += Control_TextChanged;
            ((CheckBox)this.FindName("CheckBox_Proxy_ForAllAPI")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_Proxy_ForOllama")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_Proxy_ForOpenAI")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_Proxy_ForGemini")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_Proxy_ForFree")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_Proxy_ForTTS")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_Proxy_ForASR")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_Proxy_ForMcp")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_Proxy_ForPlugin")).Click += Control_Click;

            // Plugin Store Proxy settings
            ((CheckBox)this.FindName("CheckBox_PluginStore_UseProxy")).Click += Control_Click;
            ((TextBox)this.FindName("TextBox_PluginStore_ProxyUrl")).TextChanged += Control_TextChanged;

            // TTS settings
            ((CheckBox)this.FindName("CheckBox_TTS_IsEnabled")).Click += Control_Click;
            ((ComboBox)this.FindName("ComboBox_TTS_Provider")).SelectionChanged += Control_SelectionChanged;
            ((CheckBox)this.FindName("CheckBox_TTS_OnlyPlayAIResponse")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_TTS_UseQueueDownload")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_TTS_UseHostPlayer")).Click += Control_Click;
            ((TextBox)this.FindName("TextBox_TTS_URL_BaseUrl")).TextChanged += Control_TextChanged;
            ((TextBox)this.FindName("TextBox_TTS_URL_Voice")).TextChanged += Control_TextChanged;
            ((ComboBox)this.FindName("ComboBox_TTS_URL_RequestMethod")).SelectionChanged += Control_SelectionChanged;
            ((TextBox)this.FindName("TextBox_TTS_OpenAI_BaseUrl")).TextChanged += Control_TextChanged;
            ((TextBox)this.FindName("TextBox_TTS_OpenAI_ApiKey")).TextChanged += Control_TextChanged;
            ((ComboBox)this.FindName("ComboBox_TTS_OpenAI_Model")).SelectionChanged += Control_SelectionChanged;
            ((ComboBox)this.FindName("ComboBox_TTS_OpenAI_Voice")).SelectionChanged += Control_SelectionChanged;
            ((ComboBox)this.FindName("ComboBox_TTS_OpenAI_Format")).SelectionChanged += Control_SelectionChanged;

            // DIY TTS 按钮事件绑定 - 已在 XAML 中绑定，无需重复绑定

            // GPT-SoVITS TTS settings
            ((TextBox)this.FindName("TextBox_TTS_GPTSoVITS_BaseUrl")).TextChanged += Control_TextChanged;
            ((ComboBox)this.FindName("ComboBox_TTS_GPTSoVITS_TextLanguage")).SelectionChanged += Control_SelectionChanged;
            ((TextBox)this.FindName("TextBox_TTS_GPTSoVITS_CutPunc")).TextChanged += Control_TextChanged;
            ((TextBox)this.FindName("TextBox_TTS_GPTSoVITS_TopK")).TextChanged += Control_TextChanged;
            ((TextBox)this.FindName("TextBox_TTS_GPTSoVITS_TopP")).TextChanged += Control_TextChanged;
            ((TextBox)this.FindName("TextBox_TTS_GPTSoVITS_Temperature")).TextChanged += Control_TextChanged;
            ((TextBox)this.FindName("TextBox_TTS_GPTSoVITS_Speed")).TextChanged += Control_TextChanged;
            ((ComboBox)this.FindName("ComboBox_TTS_GPTSoVITS_SplitMethod")).SelectionChanged += Control_SelectionChanged;

            // ASR settings
            ((CheckBox)this.FindName("CheckBox_ASR_IsEnabled")).Click += Control_Click;
            ((ComboBox)this.FindName("ComboBox_ASR_Provider")).SelectionChanged += Control_SelectionChanged;
            // 快捷键现在通过捕获功能设置，不需要绑定TextChanged事件
            ((ComboBox)this.FindName("ComboBox_ASR_RecordingDevice")).SelectionChanged += Control_SelectionChanged;
            ((CheckBox)this.FindName("CheckBox_ASR_AutoSend")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_ASR_ShowTranscriptionWindow")).Click += Control_Click;

            // OpenAI ASR settings
            ((TextBox)this.FindName("TextBox_ASR_OpenAI_ApiKey")).TextChanged += Control_TextChanged;
            ((TextBox)this.FindName("TextBox_ASR_OpenAI_BaseUrl")).TextChanged += Control_TextChanged;
            var comboBoxASROpenAIModel = (ComboBox)this.FindName("ComboBox_ASR_OpenAI_Model");
            comboBoxASROpenAIModel.SelectionChanged += Control_SelectionChanged;
#if VPET_AVALONIA
            comboBoxASROpenAIModel.AddHandler(TextBox.TextChangedEvent, Control_TextChanged, RoutingStrategies.Bubble, handledEventsToo: true);
#else
            comboBoxASROpenAIModel.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler(Control_TextChanged), true);
#endif

            // Soniox ASR settings
            ((TextBox)this.FindName("TextBox_ASR_Soniox_ApiKey")).TextChanged += Control_TextChanged;
            ((TextBox)this.FindName("TextBox_ASR_Soniox_BaseUrl")).TextChanged += Control_TextChanged;
            var comboBoxASRSonioxModel = (ComboBox)this.FindName("ComboBox_ASR_Soniox_Model");
            comboBoxASRSonioxModel.SelectionChanged += ComboBox_ASR_Soniox_Model_SelectionChanged;
#if VPET_AVALONIA
            comboBoxASRSonioxModel.AddHandler(TextBox.TextChangedEvent, Control_TextChanged, RoutingStrategies.Bubble, handledEventsToo: true);
#else
            comboBoxASRSonioxModel.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler(Control_TextChanged), true);
#endif
            ((CheckBox)this.FindName("CheckBox_ASR_Soniox_EnablePunctuation")).Click += Control_Click;
            ((CheckBox)this.FindName("CheckBox_ASR_Soniox_EnableProfanityFilter")).Click += Control_Click;
            ((ComboBox)this.FindName("ComboBox_ASR_OpenAI_Model")).SelectionChanged += Control_SelectionChanged;

            ((Button)this.FindName("Button_RefreshPlugins")).Click += Button_RefreshPlugins_Click;
            ((Button)this.FindName("Button_SkillsRefresh")).Click += Button_SkillsRefresh_Click;
            ((Button)this.FindName("Button_SkillsImport")).Click += Button_SkillsImport_Click;

            // 初始化自动保存定时器
            InitializeAutoSaveTimer();
            // 初始化密钥输入去抖保存定时器
            InitializeSecretSaveTimer();
            // 初始化 Gemini 列表刷新去抖定时器


            // 悬浮侧边栏设置事件绑定
            if (this.FindName("CheckBox_EnableFloatingSidebar") is CheckBox cbEnableSidebar) cbEnableSidebar.Click += Control_Click;
            if (this.FindName("CheckBox_FloatingSidebar_AutoHide") is CheckBox cbSidebarAutoHide) cbSidebarAutoHide.Click += Control_Click;
            if (this.FindName("ComboBox_FloatingSidebar_Position") is ComboBox cbSidebarPosition) cbSidebarPosition.SelectionChanged += Control_SelectionChanged;
            if (this.FindName("Slider_FloatingSidebar_DefaultOpacity") is Slider slSidebarDefaultOpacity) slSidebarDefaultOpacity.ValueChanged += Control_ValueChanged;
            if (this.FindName("Slider_FloatingSidebar_InactiveOpacity") is Slider slSidebarInactiveOpacity) slSidebarInactiveOpacity.ValueChanged += Control_ValueChanged;
        }

        // 移除所有弹窗相关方法，避免不必要的弹窗干扰用户体验
        // 提示功能已转移到DefaultPluginChecker的窗口标题横幅显示

#if VPET_AVALONIA
        private void Control_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
#else
        private void Control_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
#endif
        {
            if (_isLoadingSettings) return;
            _uiSettingsChanged = true;
            // 实时更新温度值显示
            if (sender is Slider slider)
            {
                if (slider.Name == "Slider_Ollama_Temperature")
                {
                    ((TextBlock)this.FindName("TextBlock_Ollama_TemperatureValue")).Text = slider.Value.ToString("F2");
                }
                else if (slider.Name == "Slider_OpenAI_Temperature")
                {
                    ((TextBlock)this.FindName("TextBlock_OpenAI_TemperatureValue")).Text = slider.Value.ToString("F2");
                }
                else if (slider.Name == "Slider_Gemini_Temperature")
                {
                    if (this.FindName("TextBlock_Gemini_TemperatureValue") is TextBlock tvGem)
                        tvGem.Text = slider.Value.ToString("F2");
                }
                else if (slider.Name == "Slider_Free_Temperature")
                {
                    ((TextBlock)this.FindName("TextBlock_Free_TemperatureValue")).Text = slider.Value.ToString("F2");
                }
                else if (slider.Name == "Slider_TTS_Volume")
                {
                    ((TextBlock)this.FindName("TextBlock_TTS_VolumeValue")).Text = slider.Value.ToString("F0") + "%";

                    // 立即更新所有TTS服务实例的音量设置
                    var volumeGainSlider = (Slider)this.FindName("Slider_TTS_VolumeGain");
                    _ttsService?.UpdateVolumeSettings(slider.Value, volumeGainSlider.Value);
                    _plugin.TTSService?.UpdateVolumeSettings(slider.Value, volumeGainSlider.Value);
                }
                else if (slider.Name == "Slider_TTS_VolumeGain")
                {
                    ((TextBlock)this.FindName("TextBlock_TTS_VolumeGainValue")).Text = slider.Value.ToString("F1");

                    // 立即更新所有TTS服务实例的音量设置
                    var volumeSlider = (Slider)this.FindName("Slider_TTS_Volume");
                    _ttsService?.UpdateVolumeSettings(volumeSlider.Value, slider.Value);
                    _plugin.TTSService?.UpdateVolumeSettings(volumeSlider.Value, slider.Value);
                }
                else if (slider.Name == "Slider_TTS_Speed")
                {
                    ((TextBlock)this.FindName("TextBlock_TTS_SpeedValue")).Text = slider.Value.ToString("F2");
                }
            }

            // 立即保存重要配置
            ScheduleSecretSave();
        }

        private void Control_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoadingSettings) return;
            _uiSettingsChanged = true;
            // 先处理特殊逻辑
            if (sender == FindName("ComboBox_Language"))
            {
                // 保存到设置（更新 _plugin.Settings.Language）
                SaveSettings();
                // 重新加载语言资源
                LanguageHelper.ReloadLanguages();

                // 立刻广播一次，XAML 中 {utils:Localize} 立即更新
                LocalizationService.Instance.ChangeLanguage(_plugin.Settings.Language);
                // 同时刷新代码后台赋值的控件
                UpdateUIForLanguage();

                // 更新窗口标题（根据新语言）
                this.Title = WindowTitle;

                // 在下一帧（空闲时）再强制刷新一次，确保语言资源完全就位后所有文本都更新
                Dispatcher.InvokeAsync(new Action(() =>
                {
                    LocalizationService.Instance.Refresh();
                    UpdateUIForLanguage();
                    // 再次更新窗口标题，确保语言资源完全加载后标题正确
                    this.Title = WindowTitle;
                }), DispatcherPriority.ContextIdle);

                // 重新初始化部分非绑定或复杂逻辑的控件
                InitializeTouchFeedbackSettings();
                // 刷新插件列表以更新动态生成的描述等文本
                Button_RefreshPlugins_Click(this, new RoutedEventArgs());
            }
            if (sender == FindName("ComboBox_PromptLanguage"))
            {
                // 立即保存提示词语言设置
                SaveSettings();
                PromptHelper.ReloadPrompts();
            }

            // 对于关键配置项，使用Dispatcher确保UI更新完成后再保存
            if (sender is ComboBox comboBox)
            {
                string name = comboBox.Name ?? "";
                bool isImportantConfig = name.Contains("Provider") || name.Contains("Model");

                if (isImportantConfig)
                {
                    // 使用Dispatcher.BeginInvoke确保在UI更新完成后保存
                    Dispatcher.InvokeAsync(new Action(() =>
                    {
                        SaveSettings();
                    }), DispatcherPriority.Background);
                }
                else
                {
                    ScheduleSecretSave();
                }
            }
            else
            {
                ScheduleSecretSave();
            }
        }

        /// <summary>
        /// 更新溢出计数显示
        /// </summary>
        private void UpdateOverflowCounts()
        {
            try
            {
                var overflowMgr = (_plugin.ChatCore as ChatCoreBase)?.OverflowManager;
                if (this.FindName("TextBlock_OverflowMessageCount") is TextBlock tbMsg)
                    tbMsg.Text = overflowMgr?.AccumulatedOverflowMessageCount.ToString() ?? "0";
                if (this.FindName("TextBlock_OverflowTokenCount") is TextBlock tbToken)
                    tbToken.Text = overflowMgr?.AccumulatedOverflowTokens.ToString() ?? "0";
            }
            catch (Exception ex)
            {
                Logger.Log($"UpdateOverflowCounts failed: {ex.Message}");
            }
        }
        /// <summary>按 Tag 选中 ComboBox 项；找不到则选第一项。</summary>
        private static void SelectComboByTag(ComboBox combo, string tag)
        {
            foreach (var obj in combo.Items)
            {
                if (obj is ComboBoxItem item && item.Tag?.ToString() == tag)
                {
                    combo.SelectedItem = item;
                    return;
                }
            }
            if (combo.Items.Count > 0)
                combo.SelectedIndex = 0;
        }

        /// <summary>把 ComboBox 各项的 Content 刷成 "{keyPrefix}{Tag}" 对应的本地化文本。</summary>
        private static void RefreshComboItemsByTag(ComboBox? combo, string keyPrefix, string langCode)
        {
            if (combo is null) return;
            foreach (var obj in combo.Items)
            {
                if (obj is ComboBoxItem item && item.Tag?.ToString() is string tag)
                    item.Content = LanguageHelper.Get($"{keyPrefix}{tag}", langCode);
            }
        }

        /// <summary>免费来源隐藏协议/端点等自定义字段，只留说明；自定义来源相反。</summary>
        private void UpdateEmbeddingSourceVisibility(Setting.EmbeddingSourceMode source)
        {
            var isFree = source == Setting.EmbeddingSourceMode.Free;
            if (FindName("Panel_EmbeddingCustom") is StackPanel panelCustom)
                SetControlVisibility(panelCustom, !(isFree));
            if (FindName("TextBlock_EmbeddingFreeHint") is TextBlock tbFreeHint)
                SetControlVisibility(tbFreeHint, isFree);
        }

        private void ComboBox_EmbeddingSource_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoadingSettings) return;
            if (sender is not ComboBox cmb || cmb.SelectedItem is not ComboBoxItem item) return;
            if (Enum.TryParse<Setting.EmbeddingSourceMode>(item.Tag?.ToString(), out var mode))
                UpdateEmbeddingSourceVisibility(mode);
        }

        private void ComboBox_ContextMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoadingSettings) return;
            if (sender is not ComboBox cmb || cmb.SelectedItem is not ComboBoxItem item) return;

            var isOverflow = item.Tag?.ToString() == "Overflow";
            var lang = _plugin.Settings.PromptLanguage;

            if (FindName("Panel_CompressionRetainCount") is StackPanel panelRetain)
                SetControlVisibility(panelRetain, !(isOverflow));

            if (FindName("Panel_ExpertMemoryContextLength") is StackPanel panelExpertCtx)
                SetControlVisibility(panelExpertCtx, isOverflow);

            // 切换消息阈值标签：压缩→消息阈值，长上下文→溢出消息阈值
            if (FindName("TextBlock_HistoryCompressionThreshold") is TextBlock tbMsgThresh)
                tbMsgThresh.Text = isOverflow
                    ? LanguageHelper.Get("Advanced_Options.OverflowMsgThreshold", lang)
                    : LanguageHelper.Get("Advanced_Options.HistoryCompressionThreshold", lang);

            // 切换Token阈值标签：压缩→Token阈值，长上下文→溢出Token阈值
            if (FindName("TextBlock_HistoryCompressionTokenThreshold") is TextBlock tbTokThresh)
                tbTokThresh.Text = isOverflow
                    ? LanguageHelper.Get("Advanced_Options.OverflowTokenThresholdLabel", lang)
                    : LanguageHelper.Get("Advanced_Options.HistoryCompressionTokenThreshold", lang);

            // 溢出计数仅长上下文模式显示
            if (FindName("TextBlock_OverflowMessageCount") is TextBlock tbOvMsg)
                SetControlVisibility(tbOvMsg, isOverflow);
            if (FindName("TextBlock_OverflowTokenCount") is TextBlock tbOvTok)
                SetControlVisibility(tbOvTok, isOverflow);

            UpdateOverflowCounts();
        }

        private void ToolCallLimit_TextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateToolCallLimitHint();
        }

        /// <summary>
        /// 单轮上限必须大于重复上限，否则预算会先耗尽，打转检测永远轮不到 ——
        /// 症状和"按轮数硬掐"一模一样，很难看出是配置写反了。
        /// 运行时会自动上调（见 NativeToolSession.MaxIterations），这里把这件事说给用户听，
        /// 免得他填了 3 却看到实际按 6 执行，以为设置没生效。
        /// </summary>
        private void UpdateToolCallLimitHint()
        {
            if (this.FindName("TextBlock_ToolCallLimitHint") is not TextBlock hint) return;

            var repeatOk = int.TryParse(((TextBox?)this.FindName("TextBox_ToolCallRepeatLimit"))?.Text, out var repeat);
            var budgetOk = int.TryParse(((TextBox?)this.FindName("TextBox_ToolCallMaxIterations"))?.Text, out var budget);

            if (!repeatOk || !budgetOk || budget > repeat)
            {
                hint.Text = "";
                return;
            }

            var lang = _plugin?.Settings?.Language ?? "zh-hans";
            var template = LanguageHelper.Get("Advanced_Options.ToolCallLimitAdjusted", lang,
                lang.StartsWith("zh") ? "将按 {0} 执行（必须大于重复上限）" : "will run as {0} (must exceed the repeat limit)");
            hint.Text = string.Format(template, repeat + 1);
        }

        private void Control_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isLoadingSettings) return;
            _uiSettingsChanged = true;
            // 对于关键配置字段，立即保存
            if (sender is TextBox textBox)
            {
                string[] criticalFields = {
                    "TextBox_OpenAIApiKey", "TextBox_GeminiApiKey",
                    "TextBox_OllamaUrl", "TextBox_OpenAIUrl"
                };

                if (criticalFields.Contains(textBox.Name))
                {
                    // 关键字段使用Dispatcher确保UI更新完成后保存
                    Dispatcher.InvokeAsync(new Action(() =>
                    {
                        SaveSettings();
                    }), DispatcherPriority.Background);
                }
                else
                {
                    // 其他字段延迟保存
                    ScheduleSecretSave();
                }
            }
        }

        private void Control_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoadingSettings) return;
            _uiSettingsChanged = true;
            if (sender is CheckBox cb && cb.Name == "CheckBox_AutoMigrateChatHistory")
                return;

            // 立即保存重要配置
            ScheduleSecretSave();
        }

        /// <summary>
        /// 初始化触摸反馈设置控件
        /// </summary>
        private void InitializeTouchFeedbackSettings()
        {
            try
            {
                var touchFeedbackControl = new TouchFeedbackSettingsControl(_plugin);
                TouchFeedbackSettingsContainer.Content = touchFeedbackControl;

            }
            catch (Exception ex)
            {
                Logger.Log($"Error initializing TouchFeedbackSettingsControl: {ex.Message}");
            }
        }

        private async Task LoadSettingsAsync()
        {
            ((CheckBox)this.FindName("CheckBox_EnableAutoDiagnostic")).IsChecked = _plugin.Settings.EnableAutoDiagnostic;
            if (this.FindName("CheckBox_EnableStartupProxyOptimization") is CheckBox cbStartupProxyOpt)
                cbStartupProxyOpt.IsChecked = _plugin.Settings.EnableStartupProxyOptimization;
            var languageComboBox = (ComboBox)this.FindName("ComboBox_Language");
            languageComboBox.ItemsSource = LanguageHelper.LanguageDisplayMap.Values;
            languageComboBox.SelectedItem = LanguageHelper.LanguageDisplayMap.FirstOrDefault(x => x.Key == _plugin.Settings.Language).Value;
            var promptlanguageComboBox = (ComboBox)this.FindName("ComboBox_PromptLanguage");
            promptlanguageComboBox.ItemsSource = new List<string> { "English", "简体中文" };
            promptlanguageComboBox.SelectedItem = _plugin.Settings.PromptLanguage == "en" ? "English" : "简体中文";
            ((TextBox)this.FindName("TextBox_AiName")).Text = _plugin.Settings.AiName;
            ((TextBox)this.FindName("TextBox_UserName")).Text = _plugin.Settings.UserName;
            ((CheckBox)this.FindName("CheckBox_FollowVPetName")).IsChecked = _plugin.Settings.FollowVPetName;
            ((TextBox)this.FindName("TextBox_Role")).Text = _plugin.Settings.Role;
            // 换过皮肤的话先让样貌开关按新皮肤重置，再显示给用户，避免勾选状态和实际注入行为不一致
            if (AppearancePolicy.SyncWithPetGraph(_plugin.Settings, _plugin.MW))
            {
                _plugin.Settings.Save();
            }
            ((CheckBox)this.FindName("CheckBox_EnableAppearance")).IsChecked = _plugin.Settings.EnableAppearance;
            var emphasisValue = _plugin.Settings.Emphasis switch
            {
                null => "",  // 用户主动停用
                "" => PromptHelper.Get("Emphasis", _plugin.Settings.PromptLanguage),  // 跟随默认
                var v => v   // 用户自定义
            };
            ((TextBox)this.FindName("TextBox_Emphasis")).Text = emphasisValue;

            await Task.Yield();

            // 渠道管理：所有类型的渠道在一张表里，编辑走二级页面，改动经去抖保存落盘
            ChannelManager?.Attach(
                _plugin.Settings,
                () => _plugin.ChatCore as RoutedChatCore,
                ScheduleSecretSave);

            await Task.Yield();

            ((CheckBox)this.FindName("CheckBox_KeepContext")).IsChecked = _plugin.Settings.KeepContext;
            ((CheckBox)this.FindName("CheckBox_SeparateChatByProvider")).IsChecked = _plugin.Settings.SeparateChatByProvider;
            if (this.FindName("CheckBox_RecordThinkingInContext") is CheckBox cbRecordThinking)
                cbRecordThinking.IsChecked = _plugin.Settings.RecordThinkingInContext;
            ((CheckBox)this.FindName("CheckBox_EnableRecords")).IsChecked = _plugin.Settings.Records?.EnableRecords ?? true;
            ((TextBox)this.FindName("TextBox_LLM_RequestTimeout")).Text = _plugin.Settings.LLMRequestTimeoutSeconds.ToString();

            // 加载记录器高级设置
            ((TextBox)this.FindName("TextBox_WeightDecayTurns")).Text = (_plugin.Settings.Records?.WeightDecayTurns ?? 1).ToString();
            ((TextBox)this.FindName("TextBox_MaxRecordsLimit")).Text = (_plugin.Settings.Records?.MaxRecordsLimit ?? 10).ToString();

            ((CheckBox)this.FindName("CheckBox_EnableAction")).IsChecked = _plugin.Settings.EnableAction;
            ((CheckBox)this.FindName("CheckBox_EnableBuy")).IsChecked = _plugin.Settings.EnableBuy;
            ((CheckBox)this.FindName("CheckBox_EnableState")).IsChecked = _plugin.Settings.EnableState;
            ((CheckBox)this.FindName("CheckBox_EnableExtendedState")).IsChecked = _plugin.Settings.EnableExtendedState;
            ((CheckBox)this.FindName("CheckBox_ReduceInputTokenUsage")).IsChecked = _plugin.Settings.ReduceInputTokenUsage;
            ((CheckBox)this.FindName("CheckBox_EnableActionExecution")).IsChecked = _plugin.Settings.EnableActionExecution;
            ((CheckBox)this.FindName("CheckBox_EnableMove")).IsChecked = _plugin.Settings.EnableMove;
            ((CheckBox)this.FindName("CheckBox_EnableTime")).IsChecked = _plugin.Settings.EnableTime;
            ((CheckBox)this.FindName("CheckBox_EnableBuyFeedback")).IsChecked = _plugin.Settings.EnableBuyFeedback;
            ((CheckBox)this.FindName("CheckBox_EnableLiveMode")).IsChecked = _plugin.Settings.EnableLiveMode;
            ((CheckBox)this.FindName("CheckBox_LimitStateChanges")).IsChecked = _plugin.Settings.LimitStateChanges;
            ((CheckBox)this.FindName("CheckBox_EnableBubbleExclusive")).IsChecked = _plugin.Settings.EnableBubbleExclusive;

            // 加载上下文模式（替代旧的 CheckBox_EnableHistoryCompression 和 CheckBox_EnableOverflowMode）
            var contextModeComboBox = (ComboBox)this.FindName("ComboBox_ContextMode");
            foreach (ComboBoxItem item in contextModeComboBox.Items)
            {
                if (item.Tag.ToString() == _plugin.Settings.OverflowMode.ToString())
                {
                    contextModeComboBox.SelectedItem = item;
                    break;
                }
            }

            ((CheckBox)this.FindName("CheckBox_EnableVPetSettingsControl")).IsChecked = _plugin.Settings.EnableVPetSettingsControl;
            ((CheckBox)this.FindName("CheckBox_EnableMediaPlayback")).IsChecked = _plugin.Settings.EnableMediaPlayback;

            // 加载压缩模式
            var compressionModeComboBox = (ComboBox)this.FindName("ComboBox_CompressionMode");
            foreach (ComboBoxItem item in compressionModeComboBox.Items)
            {
                if (item.Tag.ToString() == _plugin.Settings.CompressionMode.ToString())
                {
                    compressionModeComboBox.SelectedItem = item;
                    break;
                }
            }

            ((CheckBox)this.FindName("CheckBox_EnableNativeToolCall")).IsChecked = _plugin.Settings.EnableNativeToolCall;
            ((TextBox)this.FindName("TextBox_ToolCallRepeatLimit")).Text = _plugin.Settings.ToolCallRepeatLimit.ToString();
            ((TextBox)this.FindName("TextBox_ToolCallMaxIterations")).Text = _plugin.Settings.ToolCallMaxIterations.ToString();
            UpdateToolCallLimitHint();

            ((TextBox)this.FindName("TextBox_HistoryCompressionThreshold")).Text = _plugin.Settings.HistoryCompressionThreshold.ToString();
            ((TextBox)this.FindName("TextBox_HistoryCompressionTokenThreshold")).Text = _plugin.Settings.HistoryCompressionTokenThreshold.ToString();
            ((TextBox)this.FindName("TextBox_CompressionRetainCount")).Text = _plugin.Settings.CompressionRetainCount.ToString();
            ((CheckBox)this.FindName("CheckBox_EnableAIRetainCount")).IsChecked = _plugin.Settings.EnableAIRetainCount;
            ((CheckBox)this.FindName("CheckBox_EnableCompressionRecords")).IsChecked = _plugin.Settings.EnableCompressionRecords;

            ((TextBox)this.FindName("TextBox_ExpertMemoryContextLength")).Text = _plugin.Settings.ExpertMemoryContextLength.ToString();

            // 加载溢出计数
            UpdateOverflowCounts();

            // 长上下文模式下隐藏"总结后保留对话消息数"（仅压缩模式有效），压缩模式下隐藏溢出阈值
            if (this.FindName("Panel_CompressionRetainCount") is StackPanel panelRetain)
                SetControlVisibility(panelRetain, !(_plugin.Settings.OverflowMode == Setting.ContextOverflowMode.Overflow));

            if (this.FindName("Panel_ExpertMemoryContextLength") is StackPanel panelExpertCtx)
                SetControlVisibility(panelExpertCtx, _plugin.Settings.OverflowMode == Setting.ContextOverflowMode.Overflow);

            // 向量检索（Embedding）设置
            var embedding = _plugin.Settings.Embedding ?? new Setting.EmbeddingSetting();
            if (this.FindName("CheckBox_EmbeddingEnable") is CheckBox cbEmbEnable)
                cbEmbEnable.IsChecked = embedding.Enable;
            if (this.FindName("ComboBox_EmbeddingSource") is ComboBox cbEmbSource)
                SelectComboByTag(cbEmbSource, embedding.Source.ToString());
            if (this.FindName("ComboBox_EmbeddingProtocol") is ComboBox cbEmbProto)
                SelectComboByTag(cbEmbProto, embedding.Protocol.ToString());
            UpdateEmbeddingSourceVisibility(embedding.Source);
            if (this.FindName("TextBox_EmbeddingUrl") is TextBox tbEmbUrl)
                tbEmbUrl.Text = embedding.Url;
            if (this.FindName("TextBox_EmbeddingApiKey") is TextBox tbEmbKey)
                tbEmbKey.Text = embedding.ApiKey ?? "";
            if (this.FindName("TextBox_EmbeddingModel") is TextBox tbEmbModel)
                tbEmbModel.Text = embedding.Model;
            if (this.FindName("TextBox_EmbeddingMaxBatchSize") is TextBox tbEmbBatch)
                tbEmbBatch.Text = embedding.MaxBatchSize.ToString();
            if (this.FindName("TextBox_EmbeddingMaxBackfill") is TextBox tbEmbBackfill)
                tbEmbBackfill.Text = embedding.MaxBackfillPerRound.ToString();
            if (this.FindName("TextBox_EmbeddingTimeout") is TextBox tbEmbTimeout)
                tbEmbTimeout.Text = embedding.TimeoutSeconds.ToString();

            // 加载时的标签切换与溢出计数显隐
            var isOverflowOnLoad = _plugin.Settings.OverflowMode == Setting.ContextOverflowMode.Overflow;
            var lang = _plugin.Settings.PromptLanguage;

            if (this.FindName("TextBlock_HistoryCompressionThreshold") is TextBlock tbMsgThresh)
                tbMsgThresh.Text = isOverflowOnLoad
                    ? LanguageHelper.Get("Advanced_Options.OverflowMsgThreshold", lang)
                    : LanguageHelper.Get("Advanced_Options.HistoryCompressionThreshold", lang);

            if (this.FindName("TextBlock_HistoryCompressionTokenThreshold") is TextBlock tbTokThresh)
                tbTokThresh.Text = isOverflowOnLoad
                    ? LanguageHelper.Get("Advanced_Options.OverflowTokenThresholdLabel", lang)
                    : LanguageHelper.Get("Advanced_Options.HistoryCompressionTokenThreshold", lang);

            if (this.FindName("TextBlock_OverflowMessageCount") is TextBlock tbOvMsg)
                SetControlVisibility(tbOvMsg, isOverflowOnLoad);
            if (this.FindName("TextBlock_OverflowTokenCount") is TextBlock tbOvTok)
                SetControlVisibility(tbOvTok, isOverflowOnLoad);

            ((CheckBox)this.FindName("CheckBox_LogAutoScroll")).IsChecked = _plugin.Settings.LogAutoScroll;
            ((TextBox)this.FindName("TextBox_MaxLogCount")).Text = _plugin.Settings.MaxLogCount.ToString();
            ((DataGrid)this.FindName("DataGrid_Tools")).ItemsSource = _plugin.Settings.Tools;

            await LoadFreeProviderInfoAsync();

            if (_plugin.ChatCore != null)
            {
                try
                {
                    ((TextBlock)this.FindName("TextBlock_CurrentContextLength")).Text = _plugin.ChatCore.GetChatHistory().Count.ToString();
                }
                catch (Exception ex)
                {
                    Logger.Log($"Error loading context length: {ex.Message}");
                    ((TextBlock)this.FindName("TextBlock_CurrentContextLength")).Text = "0";
                }
            }
            else
            {
                ((TextBlock)this.FindName("TextBlock_CurrentContextLength")).Text = "0";
                Logger.Log("ChatCore is null when loading settings, context length set to 0");
            }

            LoadLogsAsync();
            LoadSkillsData();

            await Task.Yield();

            if (_plugin.Settings.Proxy is null)
            {
                _plugin.Settings.Proxy = new Setting.ProxySetting();
            }
            ((CheckBox)this.FindName("CheckBox_Proxy_IsEnabled")).IsChecked = _plugin.Settings.Proxy.IsEnabled;
            ((CheckBox)this.FindName("CheckBox_Proxy_FollowSystemProxy")).IsChecked = _plugin.Settings.Proxy.FollowSystemProxy;
            if (_plugin.Settings.Proxy.Protocol == "http")
            {
                ((RadioButton)this.FindName("RadioButton_Proxy_Http")).IsChecked = true;
            }
            else
            {
                ((RadioButton)this.FindName("RadioButton_Proxy_Socks")).IsChecked = true;
            }
            ((TextBox)this.FindName("TextBox_Proxy_Address")).Text = _plugin.Settings.Proxy.Address;
            ((CheckBox)this.FindName("CheckBox_Proxy_ForAllAPI")).IsChecked = _plugin.Settings.Proxy.ForAllAPI;
            ((CheckBox)this.FindName("CheckBox_Proxy_ForOllama")).IsChecked = _plugin.Settings.Proxy.ForOllama;
            ((CheckBox)this.FindName("CheckBox_Proxy_ForOpenAI")).IsChecked = _plugin.Settings.Proxy.ForOpenAI;
            ((CheckBox)this.FindName("CheckBox_Proxy_ForGemini")).IsChecked = _plugin.Settings.Proxy.ForGemini;
            ((CheckBox)this.FindName("CheckBox_Proxy_ForFree")).IsChecked = _plugin.Settings.Proxy.ForFree;
            ((CheckBox)this.FindName("CheckBox_Proxy_ForTTS")).IsChecked = _plugin.Settings.Proxy.ForTTS;
            ((CheckBox)this.FindName("CheckBox_Proxy_ForASR")).IsChecked = _plugin.Settings.Proxy.ForASR;
            ((CheckBox)this.FindName("CheckBox_Proxy_ForMcp")).IsChecked = _plugin.Settings.Proxy.ForMcp;
            ((CheckBox)this.FindName("CheckBox_Proxy_ForPlugin")).IsChecked = _plugin.Settings.Proxy.ForPlugin;

            // Plugin Store Proxy settings
            if (_plugin.Settings.PluginStore is null)
            {
                _plugin.Settings.PluginStore = new Setting.PluginStoreSetting();
            }
            ((CheckBox)this.FindName("CheckBox_PluginStore_UseProxy")).IsChecked = _plugin.Settings.PluginStore.UseProxy;
            ((TextBox)this.FindName("TextBox_PluginStore_ProxyUrl")).Text = _plugin.Settings.PluginStore.ProxyUrl;

            await Task.Yield();

            if (_plugin.Settings.TTS is null)
            {
                _plugin.Settings.TTS = new Setting.TTSSetting();
            }

            // 基本TTS设置
            ((CheckBox)this.FindName("CheckBox_TTS_IsEnabled")).IsChecked = _plugin.Settings.TTS.IsEnabled;
            ((CheckBox)this.FindName("CheckBox_TTS_OnlyPlayAIResponse")).IsChecked = _plugin.Settings.TTS.OnlyPlayAIResponse;
            ((CheckBox)this.FindName("CheckBox_TTS_UseQueueDownload")).IsChecked = _plugin.Settings.TTS.UseQueueDownload;
            ((CheckBox)this.FindName("CheckBox_TTS_UseHostPlayer")).IsChecked = _plugin.Settings.TTS.UseHostPlayer;
            ((TextBox)this.FindName("TextBox_TTS_RequestTimeout")).Text = _plugin.Settings.TTS.RequestTimeoutSeconds.ToString();
            ((Slider)this.FindName("Slider_TTS_Volume")).Value = _plugin.Settings.TTS.Volume;
            ((TextBlock)this.FindName("TextBlock_TTS_VolumeValue")).Text = _plugin.Settings.TTS.Volume.ToString("F0") + "%";
            ((Slider)this.FindName("Slider_TTS_VolumeGain")).Value = _plugin.Settings.TTS.VolumeGain;
            ((TextBlock)this.FindName("TextBlock_TTS_VolumeGainValue")).Text = _plugin.Settings.TTS.VolumeGain.ToString("F1");
            ((Slider)this.FindName("Slider_TTS_Speed")).Value = _plugin.Settings.TTS.Speed;
            ((TextBlock)this.FindName("TextBlock_TTS_SpeedValue")).Text = _plugin.Settings.TTS.Speed.ToString("F2");

            // TTS提供商设置
            var providerComboBox = (ComboBox)this.FindName("ComboBox_TTS_Provider");
            foreach (ComboBoxItem item in providerComboBox.Items)
            {
                if (item.Tag?.ToString() == _plugin.Settings.TTS.Provider)
                {
                    providerComboBox.SelectedItem = item;
                    break;
                }
            }

            // URL TTS设置
            ((TextBox)this.FindName("TextBox_TTS_URL_BaseUrl")).Text = _plugin.Settings.TTS.URL.BaseUrl;
            ((TextBox)this.FindName("TextBox_TTS_URL_Voice")).Text = _plugin.Settings.TTS.URL.Voice;

            // 加载请求方法设置
            var URLMethodComboBox = (ComboBox)this.FindName("ComboBox_TTS_URL_RequestMethod");
            foreach (ComboBoxItem item in URLMethodComboBox.Items)
            {
                if (item.Tag?.ToString() == _plugin.Settings.TTS.URL.Method)
                {
                    URLMethodComboBox.SelectedItem = item;
                    break;
                }
            }

            // OpenAI TTS设置
            ((TextBox)this.FindName("TextBox_TTS_OpenAI_BaseUrl")).Text = _plugin.Settings.TTS.OpenAI.BaseUrl;
            ((TextBox)this.FindName("TextBox_TTS_OpenAI_ApiKey")).Text = _plugin.Settings.TTS.OpenAI.ApiKey;
            ((ComboBox)this.FindName("ComboBox_TTS_OpenAI_Model")).Text = _plugin.Settings.TTS.OpenAI.Model;

            var openAIVoiceComboBox = (ComboBox)this.FindName("ComboBox_TTS_OpenAI_Voice");
            foreach (ComboBoxItem item in openAIVoiceComboBox.Items)
            {
                if (item.Tag?.ToString() == _plugin.Settings.TTS.OpenAI.Voice)
                {
                    openAIVoiceComboBox.SelectedItem = item;
                    break;
                }
            }

            var formatComboBox = (ComboBox)this.FindName("ComboBox_TTS_OpenAI_Format");
            foreach (ComboBoxItem item in formatComboBox.Items)
            {
                if (item.Tag?.ToString() == _plugin.Settings.TTS.OpenAI.Format)
                {
                    formatComboBox.SelectedItem = item;
                    break;
                }
            }

            // 加载 DIY TTS 配置
            LoadDIYTTSSettings();

            // 触发提供商切换事件来显示正确的面板
            ComboBox_TTS_Provider_SelectionChanged(providerComboBox, null);

            // 加载 GPT-SoVITS 设置
            LoadGPTSoVITSSettings();

#if !VPET_AVALONIA
            _ttsService = new UtilsTTSService(_plugin.Settings.TTS, _plugin.Settings.Proxy);
#endif
            UpdateTTSServiceUnavailableUI(_plugin.IsTTSServiceUnavailable);

            await Task.Yield();

            if (_plugin.Settings.ASR is null)
            {
                _plugin.Settings.ASR = new Setting.ASRSetting();
            }

            ((CheckBox)this.FindName("CheckBox_ASR_IsEnabled")).IsChecked = _plugin.Settings.ASR.IsEnabled;
            // 显示当前快捷键
            UpdateHotkeyDisplay();
            ((CheckBox)this.FindName("CheckBox_ASR_AutoSend")).IsChecked = _plugin.Settings.ASR.AutoSend;
            ((CheckBox)this.FindName("CheckBox_ASR_ShowTranscriptionWindow")).IsChecked = _plugin.Settings.ASR.ShowTranscriptionWindow;

            // ASR Provider 设置
            var asrProviderComboBox = (ComboBox)this.FindName("ComboBox_ASR_Provider");
            foreach (ComboBoxItem item in asrProviderComboBox.Items)
            {
                if (item.Tag?.ToString() == _plugin.Settings.ASR.Provider)
                {
                    asrProviderComboBox.SelectedItem = item;
                    break;
                }
            }

            await LoadRecordingDevicesAsync();

            // OpenAI ASR 设置
            ((TextBox)this.FindName("TextBox_ASR_OpenAI_ApiKey")).Text = _plugin.Settings.ASR.OpenAI.ApiKey;
            ((TextBox)this.FindName("TextBox_ASR_OpenAI_BaseUrl")).Text = _plugin.Settings.ASR.OpenAI.BaseUrl;
            ((ComboBox)this.FindName("ComboBox_ASR_OpenAI_Model")).Text = _plugin.Settings.ASR.OpenAI.Model;

            // Soniox ASR 设置
            ((TextBox)this.FindName("TextBox_ASR_Soniox_ApiKey")).Text = _plugin.Settings.ASR.Soniox.ApiKey;
            ((TextBox)this.FindName("TextBox_ASR_Soniox_BaseUrl")).Text = _plugin.Settings.ASR.Soniox.BaseUrl;
            ((ComboBox)this.FindName("ComboBox_ASR_Soniox_Model")).Text = _plugin.Settings.ASR.Soniox.Model;

            // 初始化 Soniox 语言列表（如果有 API Key，尝试自动加载）
            InitializeSonioxLanguages();

            ((CheckBox)this.FindName("CheckBox_ASR_Soniox_EnablePunctuation")).IsChecked = _plugin.Settings.ASR.Soniox.EnablePunctuation;
            ((CheckBox)this.FindName("CheckBox_ASR_Soniox_EnableProfanityFilter")).IsChecked = _plugin.Settings.ASR.Soniox.EnableProfanityFilter;

            // Free ASR 无需配置

            UpdateASRProviderPanel();

            await Task.Yield();

            LoadFloatingSidebarSettings();

            LoadScreenshotSettings();

            UpdateTTSPluginStatusUI();
        }

        /// <summary>
        /// 加载悬浮侧边栏设置
        /// </summary>
        private void LoadFloatingSidebarSettings()
        {
            try
            {
                var settings = _plugin.Settings.FloatingSidebar;

                if (this.FindName("CheckBox_EnableFloatingSidebar") is CheckBox cbEnable)
                    cbEnable.IsChecked = settings.IsEnabled;

                if (this.FindName("CheckBox_FloatingSidebar_AutoHide") is CheckBox cbAutoHide)
                    cbAutoHide.IsChecked = settings.AutoHide;

                // 位置设置
                if (this.FindName("ComboBox_FloatingSidebar_Position") is ComboBox cbPosition)
                {
                    foreach (ComboBoxItem item in cbPosition.Items)
                    {
                        if (item.Tag?.ToString() == settings.Position.ToString())
                        {
                            cbPosition.SelectedItem = item;
                            break;
                        }
                    }
                }

                // 透明度设置
                if (this.FindName("Slider_FloatingSidebar_DefaultOpacity") is Slider slDefaultOpacity)
                {
                    slDefaultOpacity.Value = settings.DefaultOpacity;
                    slDefaultOpacity.ValueChanged += (s, e) =>
                    {
                        if (this.FindName("TextBlock_FloatingSidebar_DefaultOpacityValue") is TextBlock tb)
                            tb.Text = slDefaultOpacity.Value.ToString("F2");
                    };
                    if (this.FindName("TextBlock_FloatingSidebar_DefaultOpacityValue") is TextBlock tbDefault)
                        tbDefault.Text = settings.DefaultOpacity.ToString("F2");
                }

                if (this.FindName("Slider_FloatingSidebar_InactiveOpacity") is Slider slInactiveOpacity)
                {
                    slInactiveOpacity.Value = settings.InactiveOpacity;
                    slInactiveOpacity.ValueChanged += (s, e) =>
                    {
                        if (this.FindName("TextBlock_FloatingSidebar_InactiveOpacityValue") is TextBlock tb)
                            tb.Text = slInactiveOpacity.Value.ToString("F2");
                    };
                    if (this.FindName("TextBlock_FloatingSidebar_InactiveOpacityValue") is TextBlock tbInactive)
                        tbInactive.Text = settings.InactiveOpacity.ToString("F2");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Error loading floating sidebar settings: {ex.Message}");
            }
        }

        /// <summary>
        /// 保存悬浮侧边栏设置
        /// </summary>
        private void SaveFloatingSidebarSettings()
        {
            try
            {
                var settings = _plugin.Settings.FloatingSidebar;
                var wasEnabled = settings.IsEnabled;

                if (this.FindName("CheckBox_EnableFloatingSidebar") is CheckBox cbEnable)
                    settings.IsEnabled = cbEnable.IsChecked ?? false;

                if (this.FindName("CheckBox_FloatingSidebar_AutoHide") is CheckBox cbAutoHide)
                    settings.AutoHide = cbAutoHide.IsChecked ?? true;

                // 位置设置
                if (this.FindName("ComboBox_FloatingSidebar_Position") is ComboBox cbPosition)
                {
                    if (cbPosition.SelectedItem is ComboBoxItem selectedItem)
                    {
                        if (Enum.TryParse<Configuration.SidebarPosition>(selectedItem.Tag?.ToString(), out var position))
                        {
                            settings.Position = position;
                        }
                    }
                }

                // 透明度设置
                if (this.FindName("Slider_FloatingSidebar_DefaultOpacity") is Slider slDefaultOpacity)
                    settings.DefaultOpacity = slDefaultOpacity.Value;

                if (this.FindName("Slider_FloatingSidebar_InactiveOpacity") is Slider slInactiveOpacity)
                    settings.InactiveOpacity = slInactiveOpacity.Value;

                // 标记有未保存的更改，确保设置会被保存到文件
                _hasUnsavedChanges = true;

                // 根据启用状态显示或隐藏侧边栏
                if (settings.IsEnabled != wasEnabled)
                {
                    if (settings.IsEnabled)
                    {
                        _plugin.ShowFloatingSidebar();
                    }
                    else
                    {
                        _plugin.HideFloatingSidebar();
                    }
                }
                else if (settings.IsEnabled)
                {
                    // 如果已启用，刷新配置
                    _plugin.RefreshFloatingSidebar();
                }

                Logger.Log($"FloatingSidebar settings updated: IsEnabled={settings.IsEnabled}, AutoHide={settings.AutoHide}, Position={settings.Position}");
            }
            catch (Exception ex)
            {
                Logger.Log($"Error saving floating sidebar settings: {ex.Message}");
            }
        }

        private void SaveSettings()
        {
            if (!_isReadyToSave || _isLoadingSettings || _isSaving) return;
            _isSaving = true;
            try
            {
            var languageComboBox = (ComboBox)this.FindName("ComboBox_Language");
            var promptlanguageComboBox = (ComboBox)this.FindName("ComboBox_PromptLanguage");
            var aiNameTextBox = (TextBox)this.FindName("TextBox_AiName");
            var userNameTextBox = (TextBox)this.FindName("TextBox_UserName");
            var followVPetNameCheckBox = (CheckBox)this.FindName("CheckBox_FollowVPetName");
            var roleTextBox = (TextBox)this.FindName("TextBox_Role");
            // Ollama/Free/LMStudio/OpenAI/Gemini - 使用统一UI管理，暂不处理单一配置


            var keepContextCheckBox = (CheckBox)this.FindName("CheckBox_KeepContext");
            var separateChatByProviderCheckBox = (CheckBox)this.FindName("CheckBox_SeparateChatByProvider");
            var enableRecordsCheckBox = (CheckBox)this.FindName("CheckBox_EnableRecords");
            var enableActionCheckBox = (CheckBox)this.FindName("CheckBox_EnableAction");
            var enableBuyCheckBox = (CheckBox)this.FindName("CheckBox_EnableBuy");
            var enableStateCheckBox = (CheckBox)this.FindName("CheckBox_EnableState");
            var enableActionExecutionCheckBox = (CheckBox)this.FindName("CheckBox_EnableActionExecution");
            var enableMoveCheckBox = (CheckBox)this.FindName("CheckBox_EnableMove");
            var enableTimeCheckBox = (CheckBox)this.FindName("CheckBox_EnableTime");
            var enableBuyFeedbackCheckBox = (CheckBox)this.FindName("CheckBox_EnableBuyFeedback");
            var enableLiveModeCheckBox = (CheckBox)this.FindName("CheckBox_EnableLiveMode");
            var logAutoScrollCheckBox = (CheckBox)this.FindName("CheckBox_LogAutoScroll");
            var maxLogCountTextBox = (TextBox)this.FindName("TextBox_MaxLogCount");
            // Ollama/Free/LMStudio/OpenAI/Gemini - 使用统一UI管理，暂不处理单一配置
            var toolsDataGrid = (DataGrid)this.FindName("DataGrid_Tools");

            // "提供商"不再由用户直接选：它跟着优先级最高的启用渠道走（只影响按提供商分开的聊天历史）
            var oldProvider = _plugin.Settings.Provider;
            _plugin.Settings.SyncPrimaryProvider();
            var newProvider = _plugin.Settings.Provider;
            var selectedLanguageDisplay = (string)languageComboBox.SelectedItem;
            var selectedLangCode = LanguageHelper.LanguageDisplayMap.FirstOrDefault(x => x.Value == selectedLanguageDisplay).Key;
            if (selectedLangCode is not null)
            {
                _plugin.Settings.Language = selectedLangCode;
            }
            _plugin.Settings.PromptLanguage = (string)promptlanguageComboBox.SelectedItem == "English" ? "en" : "zh";
            _plugin.Settings.FollowVPetName = followVPetNameCheckBox.IsChecked ?? true;
            // 始终保存AI名称和用户名，让程序逻辑决定是否使用
            _plugin.Settings.AiName = aiNameTextBox.Text;
            _plugin.Settings.UserName = userNameTextBox.Text;
            _plugin.Settings.Role = roleTextBox.Text;
            var enableAppearanceCheckBox = (CheckBox)this.FindName("CheckBox_EnableAppearance");
            _plugin.Settings.EnableAppearance = enableAppearanceCheckBox.IsChecked ?? true;
            var emphasisTextBox = (TextBox)this.FindName("TextBox_Emphasis");
            var emphasisText = emphasisTextBox.Text.Trim();
            var emphasisDefaultZh = PromptHelper.Get("Emphasis", "zh");
            var emphasisDefaultEn = PromptHelper.Get("Emphasis", "en");
            _plugin.Settings.Emphasis = emphasisText switch
            {
                "" => null,                                                        // 用户清空 → 停用
                var t when t == emphasisDefaultZh || t == emphasisDefaultEn => "", // 匹配默认 → 跟随语言
                var t => t                                                         // 自定义文本
            };
            // Ollama/Free/LMStudio/OpenAI/Gemini - 使用统一UI管理，暂不处理单一配置
            // OpenAI多节点配置 - 不再使用单一配置
            // 这些控件现在用于多节点管理界面
            // OpenAI配置通过多节点列表管理


            _plugin.Settings.KeepContext = keepContextCheckBox.IsChecked ?? true;
            _plugin.Settings.SeparateChatByProvider = separateChatByProviderCheckBox.IsChecked ?? true;
            if (this.FindName("CheckBox_RecordThinkingInContext") is CheckBox recordThinkingCheckBox)
                _plugin.Settings.RecordThinkingInContext = recordThinkingCheckBox.IsChecked ?? true;
            if (_plugin.Settings.Records is null) _plugin.Settings.Records = new Setting.RecordSettings();
            _plugin.Settings.Records.EnableRecords = enableRecordsCheckBox.IsChecked ?? true;

            // 保存 LLM 请求超时
            if (int.TryParse(((TextBox)this.FindName("TextBox_LLM_RequestTimeout")).Text, out int llmTimeout))
                _plugin.Settings.LLMRequestTimeoutSeconds = Math.Max(0, llmTimeout);

            // 保存记录器高级设置
            var weightDecayTurnsTextBox = (TextBox)this.FindName("TextBox_WeightDecayTurns");
            var maxRecordsLimitTextBox = (TextBox)this.FindName("TextBox_MaxRecordsLimit");

            if (int.TryParse(weightDecayTurnsTextBox.Text, out int decayTurns))
            {
                _plugin.Settings.Records.WeightDecayTurns = Math.Max(1, Math.Min(10, decayTurns)); // 限制在1-10之间
            }
            if (int.TryParse(maxRecordsLimitTextBox.Text, out int maxLimit))
            {
                _plugin.Settings.Records.MaxRecordsLimit = Math.Max(1, Math.Min(100, maxLimit)); // 限制在1-100之间
            }

            _plugin.Settings.EnableAction = enableActionCheckBox.IsChecked ?? true;
            _plugin.Settings.EnableBuy = enableBuyCheckBox.IsChecked ?? true;
            _plugin.Settings.EnableState = enableStateCheckBox.IsChecked ?? true;
            _plugin.Settings.EnableExtendedState = ((CheckBox)this.FindName("CheckBox_EnableExtendedState")).IsChecked ?? false;
            _plugin.Settings.ReduceInputTokenUsage = ((CheckBox)this.FindName("CheckBox_ReduceInputTokenUsage")).IsChecked ?? false;
            _plugin.Settings.EnableActionExecution = enableActionExecutionCheckBox.IsChecked ?? true;
            _plugin.Settings.EnableMove = enableMoveCheckBox.IsChecked ?? true;
            _plugin.Settings.EnableTime = enableTimeCheckBox.IsChecked ?? true;
            _plugin.Settings.EnableBuyFeedback = enableBuyFeedbackCheckBox.IsChecked ?? true;
            _plugin.Settings.EnableLiveMode = enableLiveModeCheckBox.IsChecked ?? false;
            _plugin.Settings.LimitStateChanges = ((CheckBox)this.FindName("CheckBox_LimitStateChanges")).IsChecked ?? false;
            // 默认开启：读不到勾选状态时也按开启处理，与 BubbleGuard.IsEnabled 的兜底一致
            _plugin.Settings.EnableBubbleExclusive = ((CheckBox)this.FindName("CheckBox_EnableBubbleExclusive")).IsChecked ?? true;

            // 保存上下文模式（ComboBox_ContextMode 替代旧的 CheckBox_EnableHistoryCompression + CheckBox_EnableOverflowMode）
            // EnableHistoryCompression 在 Overflow 模式下也需要为 true（兼容旧逻辑）
            var contextModeComboBoxSave = (ComboBox)this.FindName("ComboBox_ContextMode");
            if (contextModeComboBoxSave.SelectedItem is ComboBoxItem selectedContextItem)
            {
                if (Enum.TryParse<Setting.ContextOverflowMode>(selectedContextItem.Tag.ToString(), out var ctxMode))
                {
                    _plugin.Settings.OverflowMode = ctxMode;
                    // 压缩模式下启用 EnableHistoryCompression，溢出模式下禁用
                    _plugin.Settings.EnableHistoryCompression = ctxMode == Setting.ContextOverflowMode.Compression;
                    // 长上下文模式下自动启用专家模型记忆检索
                    _plugin.Settings.EnableExpertMemoryRetrieval = ctxMode == Setting.ContextOverflowMode.Overflow;
                }
            }

            _plugin.Settings.EnableVPetSettingsControl = ((CheckBox)this.FindName("CheckBox_EnableVPetSettingsControl")).IsChecked ?? false;
            _plugin.Settings.EnableMediaPlayback = ((CheckBox)this.FindName("CheckBox_EnableMediaPlayback")).IsChecked ?? true;

            // 保存压缩模式
            var compressionModeComboBox = (ComboBox)this.FindName("ComboBox_CompressionMode");
            if (compressionModeComboBox.SelectedItem is ComboBoxItem selectedItem)
            {
                if (Enum.TryParse<Setting.CompressionTriggerMode>(selectedItem.Tag.ToString(), out var mode))
                {
                    _plugin.Settings.CompressionMode = mode;
                }
            }

            if (this.FindName("CheckBox_EnableNativeToolCall") is CheckBox cbNativeTool)
                _plugin.Settings.EnableNativeToolCall = cbNativeTool.IsChecked ?? true;

            if (int.TryParse(((TextBox)this.FindName("TextBox_ToolCallRepeatLimit")).Text, out int toolCallRepeatLimit))
                _plugin.Settings.ToolCallRepeatLimit = toolCallRepeatLimit;

            if (int.TryParse(((TextBox)this.FindName("TextBox_ToolCallMaxIterations")).Text, out int toolCallMaxIterations))
                _plugin.Settings.ToolCallMaxIterations = toolCallMaxIterations;

            if (int.TryParse(((TextBox)this.FindName("TextBox_HistoryCompressionThreshold")).Text, out int historyCompressionThreshold))
                _plugin.Settings.HistoryCompressionThreshold = historyCompressionThreshold;

            if (int.TryParse(((TextBox)this.FindName("TextBox_HistoryCompressionTokenThreshold")).Text, out int historyCompressionTokenThreshold))
                _plugin.Settings.HistoryCompressionTokenThreshold = historyCompressionTokenThreshold;

            if (int.TryParse(((TextBox)this.FindName("TextBox_CompressionRetainCount")).Text, out int compressionRetainCount))
                _plugin.Settings.CompressionRetainCount = compressionRetainCount;

            if (this.FindName("CheckBox_EnableAIRetainCount") is CheckBox cbAIRetain)
                _plugin.Settings.EnableAIRetainCount = cbAIRetain.IsChecked ?? false;

            if (this.FindName("CheckBox_EnableCompressionRecords") is CheckBox cbCompRecords)
                _plugin.Settings.EnableCompressionRecords = cbCompRecords.IsChecked ?? false;

            if (int.TryParse(((TextBox)this.FindName("TextBox_ExpertMemoryContextLength")).Text, out int expertMemCtxLen))
                _plugin.Settings.ExpertMemoryContextLength = expertMemCtxLen;

            // 向量检索（Embedding）设置
            _plugin.Settings.Embedding ??= new Setting.EmbeddingSetting();
            var embeddingSave = _plugin.Settings.Embedding;
            if (this.FindName("CheckBox_EmbeddingEnable") is CheckBox cbEmbEnableSave)
                embeddingSave.Enable = cbEmbEnableSave.IsChecked ?? false;
            if (this.FindName("ComboBox_EmbeddingSource") is ComboBox cbEmbSourceSave
                && cbEmbSourceSave.SelectedItem is ComboBoxItem embSrcItem
                && Enum.TryParse<Setting.EmbeddingSourceMode>(embSrcItem.Tag?.ToString(), out var embSrc))
                embeddingSave.Source = embSrc;
            if (this.FindName("ComboBox_EmbeddingProtocol") is ComboBox cbEmbProtoSave
                && cbEmbProtoSave.SelectedItem is ComboBoxItem embProtoItem
                && Enum.TryParse<Setting.EmbeddingProtocol>(embProtoItem.Tag?.ToString(), out var embProto))
                embeddingSave.Protocol = embProto;
            if (this.FindName("TextBox_EmbeddingUrl") is TextBox tbEmbUrlSave)
                embeddingSave.Url = tbEmbUrlSave.Text.Trim();
            if (this.FindName("TextBox_EmbeddingApiKey") is TextBox tbEmbKeySave)
            {
                var key = tbEmbKeySave.Text.Trim();
                embeddingSave.ApiKey = string.IsNullOrEmpty(key) ? null : key;
            }
            if (this.FindName("TextBox_EmbeddingModel") is TextBox tbEmbModelSave && !string.IsNullOrWhiteSpace(tbEmbModelSave.Text))
                embeddingSave.Model = tbEmbModelSave.Text.Trim();
            if (this.FindName("TextBox_EmbeddingMaxBatchSize") is TextBox tbEmbBatchSave
                && int.TryParse(tbEmbBatchSave.Text, out int embBatch) && embBatch > 0)
                embeddingSave.MaxBatchSize = embBatch;
            if (this.FindName("TextBox_EmbeddingMaxBackfill") is TextBox tbEmbBackfillSave
                && int.TryParse(tbEmbBackfillSave.Text, out int embBackfill) && embBackfill >= 0)
                embeddingSave.MaxBackfillPerRound = embBackfill;
            if (this.FindName("TextBox_EmbeddingTimeout") is TextBox tbEmbTimeoutSave
                && int.TryParse(tbEmbTimeoutSave.Text, out int embTimeout) && embTimeout > 0)
                embeddingSave.TimeoutSeconds = embTimeout;

            _plugin.Settings.LogAutoScroll = logAutoScrollCheckBox.IsChecked ?? true;
            if (int.TryParse(maxLogCountTextBox.Text, out int maxLogCount))
                _plugin.Settings.MaxLogCount = maxLogCount;
            // Ollama/Free/LMStudio/OpenAI/Gemini - 使用统一UI管理，暂不处理单一配置
            // OpenAI多节点配置 - 高级设置通过多节点管理界面处理
            // 温度和最大令牌数现在由各个节点独立配置


            _plugin.Settings.Tools = new List<Setting.ToolSetting>((IEnumerable<Setting.ToolSetting>)toolsDataGrid.ItemsSource);

            // Proxy settings
            _plugin.Settings.Proxy.IsEnabled = ((CheckBox)this.FindName("CheckBox_Proxy_IsEnabled")).IsChecked ?? false;
            _plugin.Settings.Proxy.FollowSystemProxy = ((CheckBox)this.FindName("CheckBox_Proxy_FollowSystemProxy")).IsChecked ?? true;
            if (((RadioButton)this.FindName("RadioButton_Proxy_Http")).IsChecked == true)
            {
                _plugin.Settings.Proxy.Protocol = "http";
            }
            else
            {
                _plugin.Settings.Proxy.Protocol = "socks";
            }
            _plugin.Settings.Proxy.Address = ((TextBox)this.FindName("TextBox_Proxy_Address")).Text;
            _plugin.Settings.Proxy.ForAllAPI = ((CheckBox)this.FindName("CheckBox_Proxy_ForAllAPI")).IsChecked ?? true;
            _plugin.Settings.Proxy.ForOllama = ((CheckBox)this.FindName("CheckBox_Proxy_ForOllama")).IsChecked ?? true;
            _plugin.Settings.Proxy.ForOpenAI = ((CheckBox)this.FindName("CheckBox_Proxy_ForOpenAI")).IsChecked ?? true;
            _plugin.Settings.Proxy.ForGemini = ((CheckBox)this.FindName("CheckBox_Proxy_ForGemini")).IsChecked ?? true;
            _plugin.Settings.Proxy.ForFree = ((CheckBox)this.FindName("CheckBox_Proxy_ForFree")).IsChecked ?? true;
            _plugin.Settings.Proxy.ForTTS = ((CheckBox)this.FindName("CheckBox_Proxy_ForTTS")).IsChecked ?? true;
            _plugin.Settings.Proxy.ForASR = ((CheckBox)this.FindName("CheckBox_Proxy_ForASR")).IsChecked ?? true;
            _plugin.Settings.Proxy.ForMcp = ((CheckBox)this.FindName("CheckBox_Proxy_ForMcp")).IsChecked ?? true;
            _plugin.Settings.Proxy.ForPlugin = ((CheckBox)this.FindName("CheckBox_Proxy_ForPlugin")).IsChecked ?? true;

            // Plugin Store Proxy settings
            var pluginStoreUseProxy = ((CheckBox)this.FindName("CheckBox_PluginStore_UseProxy")).IsChecked ?? true;
            // 用户在设置中手动关闭插件商店代理时，记录为显式覆盖，启动优化将不再自动建议开启
            // （"用户主动关闭即不启动"）
            if (!pluginStoreUseProxy)
                _plugin.Settings.PluginStore.UserProxyOverride = true;
            _plugin.Settings.PluginStore.UseProxy = pluginStoreUseProxy;
            _plugin.Settings.PluginStore.ProxyUrl = ((TextBox)this.FindName("TextBox_PluginStore_ProxyUrl")).Text;

            // TTS settings
            _plugin.Settings.TTS.IsEnabled = ((CheckBox)this.FindName("CheckBox_TTS_IsEnabled")).IsChecked ?? false;
            _plugin.Settings.TTS.OnlyPlayAIResponse = ((CheckBox)this.FindName("CheckBox_TTS_OnlyPlayAIResponse")).IsChecked ?? true;
            _plugin.Settings.TTS.UseQueueDownload = ((CheckBox)this.FindName("CheckBox_TTS_UseQueueDownload")).IsChecked ?? false;
            _plugin.Settings.TTS.UseHostPlayer = ((CheckBox)this.FindName("CheckBox_TTS_UseHostPlayer")).IsChecked ?? false;

            // 保存 TTS 请求超时
            if (int.TryParse(((TextBox)this.FindName("TextBox_TTS_RequestTimeout")).Text, out int ttsTimeout))
                _plugin.Settings.TTS.RequestTimeoutSeconds = Math.Max(0, ttsTimeout);

            _plugin.Settings.TTS.Volume = ((Slider)this.FindName("Slider_TTS_Volume")).Value;
            _plugin.Settings.TTS.VolumeGain = ((Slider)this.FindName("Slider_TTS_VolumeGain")).Value;
            _plugin.Settings.TTS.Speed = ((Slider)this.FindName("Slider_TTS_Speed")).Value;

            // TTS提供商设置
            var selectedProviderItem = ((ComboBox)this.FindName("ComboBox_TTS_Provider")).SelectedItem as ComboBoxItem;
            if (selectedProviderItem is not null)
            {
                _plugin.Settings.TTS.Provider = selectedProviderItem.Tag?.ToString() ?? "URL";
            }

            // URL TTS设置
            _plugin.Settings.TTS.URL.BaseUrl = ((TextBox)this.FindName("TextBox_TTS_URL_BaseUrl")).Text;
            _plugin.Settings.TTS.URL.Voice = ((TextBox)this.FindName("TextBox_TTS_URL_Voice")).Text;

            // 保存请求方法设置
            var selectedURLMethodItem = ((ComboBox)this.FindName("ComboBox_TTS_URL_RequestMethod")).SelectedItem as ComboBoxItem;
            if (selectedURLMethodItem is not null)
            {
                _plugin.Settings.TTS.URL.Method = selectedURLMethodItem.Tag?.ToString() ?? "GET";
            }

            // OpenAI TTS设置
            _plugin.Settings.TTS.OpenAI.BaseUrl = ((TextBox)this.FindName("TextBox_TTS_OpenAI_BaseUrl")).Text;
            _plugin.Settings.TTS.OpenAI.ApiKey = ((TextBox)this.FindName("TextBox_TTS_OpenAI_ApiKey")).Text;
            _plugin.Settings.TTS.OpenAI.Model = ((ComboBox)this.FindName("ComboBox_TTS_OpenAI_Model")).Text;

            var selectedOpenAIVoiceItem = ((ComboBox)this.FindName("ComboBox_TTS_OpenAI_Voice")).SelectedItem as ComboBoxItem;
            if (selectedOpenAIVoiceItem is not null)
            {
                _plugin.Settings.TTS.OpenAI.Voice = selectedOpenAIVoiceItem.Tag?.ToString() ?? "alloy";
            }

            var selectedFormatItem = ((ComboBox)this.FindName("ComboBox_TTS_OpenAI_Format")).SelectedItem as ComboBoxItem;
            if (selectedFormatItem is not null)
            {
                _plugin.Settings.TTS.OpenAI.Format = selectedFormatItem.Tag?.ToString() ?? "mp3";
            }

            // 保存 DIY TTS 配置
            SaveDIYTTSSettings();

            // 保存 GPT-SoVITS 设置
            SaveGPTSoVITSSettings();

            // 更新TTS服务设置
            _ttsService?.UpdateSettings(_plugin.Settings.TTS, _plugin.Settings.Proxy);
            _plugin.UpdateTTSService();

            // ASR settings
            _plugin.Settings.ASR.IsEnabled = ((CheckBox)this.FindName("CheckBox_ASR_IsEnabled")).IsChecked ?? false;
            // 快捷键已通过捕获功能直接保存到设置中
            _plugin.Settings.ASR.AutoSend = ((CheckBox)this.FindName("CheckBox_ASR_AutoSend")).IsChecked ?? true;
            _plugin.Settings.ASR.ShowTranscriptionWindow = ((CheckBox)this.FindName("CheckBox_ASR_ShowTranscriptionWindow")).IsChecked ?? true;

            // ASR Provider 设置
            var selectedASRProviderItem = ((ComboBox)this.FindName("ComboBox_ASR_Provider")).SelectedItem as ComboBoxItem;
            if (selectedASRProviderItem is not null)
            {
                _plugin.Settings.ASR.Provider = selectedASRProviderItem.Tag?.ToString() ?? "OpenAI";
            }

            // ASR 录音设备设置
            var selectedDeviceItem = ((ComboBox)this.FindName("ComboBox_ASR_RecordingDevice")).SelectedItem as ComboBoxItem;
            if (selectedDeviceItem is not null && selectedDeviceItem.Tag is not null)
            {
                _plugin.Settings.ASR.RecordingDeviceNumber = int.Parse(selectedDeviceItem.Tag.ToString());
            }

            // ASR 语言设置 - 根据 Provider 选择对应的语言设置
            if (_plugin.Settings.ASR.Provider == "Soniox")
            {
                // Soniox 使用独立的语言选择
                var selectedSonioxLanguageItem = ((ComboBox)this.FindName("ComboBox_ASR_Soniox_Language")).SelectedItem as ComboBoxItem;
                if (selectedSonioxLanguageItem is not null)
                {
                    _plugin.Settings.ASR.Language = selectedSonioxLanguageItem.Tag?.ToString() ?? "en";
                }
            }

            // OpenAI ASR 设置
            _plugin.Settings.ASR.OpenAI.ApiKey = ((TextBox)this.FindName("TextBox_ASR_OpenAI_ApiKey")).Text;
            _plugin.Settings.ASR.OpenAI.BaseUrl = ((TextBox)this.FindName("TextBox_ASR_OpenAI_BaseUrl")).Text;
            _plugin.Settings.ASR.OpenAI.Model = ((ComboBox)this.FindName("ComboBox_ASR_OpenAI_Model")).Text;

            // Soniox ASR 设置
            _plugin.Settings.ASR.Soniox.ApiKey = ((TextBox)this.FindName("TextBox_ASR_Soniox_ApiKey")).Text;
            _plugin.Settings.ASR.Soniox.BaseUrl = ((TextBox)this.FindName("TextBox_ASR_Soniox_BaseUrl")).Text;

            // 获取 Soniox 模型 ID（从 Tag 获取，而不是显示文本）
            var sonioxModelComboBox = (ComboBox)this.FindName("ComboBox_ASR_Soniox_Model");
            if (sonioxModelComboBox.SelectedItem is ComboBoxItem selectedModelItem)
            {
                _plugin.Settings.ASR.Soniox.Model = selectedModelItem.Tag?.ToString() ?? sonioxModelComboBox.Text;
            }
            else
            {
                _plugin.Settings.ASR.Soniox.Model = sonioxModelComboBox.Text;
            }

            _plugin.Settings.ASR.Soniox.EnablePunctuation = ((CheckBox)this.FindName("CheckBox_ASR_Soniox_EnablePunctuation")).IsChecked ?? true;
            _plugin.Settings.ASR.Soniox.EnableProfanityFilter = ((CheckBox)this.FindName("CheckBox_ASR_Soniox_EnableProfanityFilter")).IsChecked ?? false;

            // Free ASR 无需保存配置

            // 悬浮侧边栏设置
            SaveFloatingSidebarSettings();

            // 截图设置
            SaveScreenshotSettings();

            // 更新语音输入快捷键
            _plugin.UpdateVoiceInputHotkey();

            // 只在没有发生实际更改时才保存设置，避免循环保存
            lock (_saveLock)
            {
                if (_hasUnsavedChanges)
                {
                    _plugin.Settings.Save();
                    _hasUnsavedChanges = false;
                    Logger.Log("设置已保存到文件");
                }
            }

            // 渠道的增删改由路由在每次请求时实时读取，不需要重建 core；
            // 只有主渠道换了提供商（按提供商分开保存历史时要换库）或其它设置要求重建时才重建。
            if (oldProvider != newProvider || _uiSettingsChanged)
            {
                if (oldProvider != newProvider)
                    Logger.Log($"主渠道提供商从 {oldProvider} 变为 {newProvider}");

                _plugin.ChatCore?.SaveHistory();

                // 新 core 构造时由 HistoryManager 按 SeparateChatByProvider 自动加载历史
                _plugin.UpdateChatCore(new RoutedChatCore(_plugin.Settings, _plugin.MW, _plugin.ActionProcessor));
            }
            _uiSettingsChanged = false;
            _plugin.UpdateActionProcessor();

            // 重置未保存更改标志
            lock (_saveLock)
            {
                _hasUnsavedChanges = false;
            }
            }
            finally
            {
                _isSaving = false;
            }
        }
        /// <summary>
        /// 渠道管理控件。不在 XAML 里起名：生成的字段类型名以 VPetLLM. 开头，
        /// 会被解析成同名的插件主类 VPetLLM.VPetLLM 而编译失败。
        /// </summary>
        private global::VPetLLM.UI.Controls.ChannelManagerView? ChannelManager
            => Panel_LLMChannels?.Child as global::VPetLLM.UI.Controls.ChannelManagerView;

        private void CheckBox_EnableAutoDiagnostic_Changed(object sender, RoutedEventArgs e)
        {
            if (_plugin == null) return;
            var cb = sender as CheckBox;
            _plugin.Settings.EnableAutoDiagnostic = cb?.IsChecked == true;
            MarkUnsavedChanges();
        }

        private void CheckBox_EnableStartupProxyOptimization_Changed(object sender, RoutedEventArgs e)
        {
            if (_plugin == null) return;
            var cb = sender as CheckBox;
            _plugin.Settings.EnableStartupProxyOptimization = cb?.IsChecked == true;
            MarkUnsavedChanges();
        }

        private static void RefreshGridItems(DataGrid grid)
        {
#if VPET_AVALONIA
            var source = grid.ItemsSource;
            var selectedItem = grid.SelectedItem;
            grid.ItemsSource = null;
            grid.ItemsSource = source;
            grid.SelectedItem = selectedItem;
#else
            grid.Items.Refresh();
#endif
        }

#if !VPET_AVALONIA
        private static T FindChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T result)
                    return result;
                var descendant = FindChild<T>(child);
                if (descendant != null)
                    return descendant;
            }
            return null;
        }

        private static T FindAncestor<T>(DependencyObject current) where T : DependencyObject
        {
            while (current != null)
            {
                if (current is T ancestor)
                    return ancestor;
                current = VisualTreeHelper.GetParent(current);
            }
            return null;
        }
#endif

#if VPET_AVALONIA
        private async void Button_ClearContext_Click(object sender, RoutedEventArgs e)
#else
        private void Button_ClearContext_Click(object sender, RoutedEventArgs e)
#endif
        {
#if VPET_AVALONIA
            var result = await NativeSettingsConfirm.ShowAsync(this,
                LanguageHelper.Get("LLM_Settings.ClearContextConfirm", _plugin.Settings.Language) ?? "确认清空聊天上下文？这将同时清空所有聊天历史和溢出总结记忆。",
                LanguageHelper.Get("LLM_Settings.ClearContext", _plugin.Settings.Language) ?? "清空上下文");

            if (!result) return;
#else
            var result = MessageBox.Show(
                LanguageHelper.Get("LLM_Settings.ClearContextConfirm", _plugin.Settings.Language) ?? "确认清空聊天上下文？这将同时清空所有聊天历史和溢出总结记忆。",
                LanguageHelper.Get("LLM_Settings.ClearContext", _plugin.Settings.Language) ?? "清空上下文",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result != MessageBoxResult.Yes) return;
#endif

            _plugin.ChatCore?.ClearContext();

            // Long context mode: also clear overflow summaries and records
            if (_plugin.Settings.OverflowMode == Setting.ContextOverflowMode.Overflow)
            {
                (_plugin.ChatCore as ChatCoreBase)?.OverflowManager?.ClearAll();
                _plugin.ChatCore?.RecordManager?.ClearAllRecords();
                UpdateOverflowCounts();
            }

            if (_plugin.ChatCore != null)
            {
                try
                {
                    ((TextBlock)this.FindName("TextBlock_CurrentContextLength")).Text = _plugin.ChatCore.GetChatHistory().Count.ToString();
                }
                catch (Exception ex)
                {
                    Logger.Log($"Error updating context length after clear: {ex.Message}");
                    ((TextBlock)this.FindName("TextBlock_CurrentContextLength")).Text = "0";
                }
            }
            else
            {
                ((TextBlock)this.FindName("TextBlock_CurrentContextLength")).Text = "0";
            }
        }
        private void Button_EditContext_Click(object sender, RoutedEventArgs e)
        {
            if (_plugin.ChatCore == null)
            {
#if VPET_AVALONIA
                _plugin.Host.ShowMessage(
                    LanguageHelper.Get("Error.ChatCoreNotInitialized", _plugin.Settings.Language) ?? "Chat core is not initialized. Please restart the application.",
                    LanguageHelper.Get("Error", _plugin.Settings.Language, "Error"));
#else
                MessageBox.Show(
                    LanguageHelper.Get("Error.ChatCoreNotInitialized", _plugin.Settings.Language) ?? "Chat core is not initialized. Please restart the application.",
                    LanguageHelper.Get("Error", _plugin.Settings.Language, "Error"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
#endif
                Logger.Log("Cannot open context editor: ChatCore is null");
                return;
            }

            try
            {
                var contextEditor = new winContextEditor(_plugin);
                contextEditor.Show();
            }
            catch (Exception ex)
            {
                Logger.Log($"Error opening context editor: {ex.Message}");
#if VPET_AVALONIA
                _plugin.Host.ShowMessage(
                    $"Failed to open context editor: {ex.Message}",
                    LanguageHelper.Get("Error", _plugin.Settings.Language, "Error"));
#else
                MessageBox.Show(
                    $"Failed to open context editor: {ex.Message}",
                    LanguageHelper.Get("Error", _plugin.Settings.Language, "Error"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
#endif
            }
        }

#if VPET_AVALONIA
        private async void Button_ClearRecords_Click(object sender, RoutedEventArgs e)
#else
        private void Button_ClearRecords_Click(object sender, RoutedEventArgs e)
#endif
        {
#if VPET_AVALONIA
            var result = await NativeSettingsConfirm.ShowAsync(this,
                LanguageHelper.Get("LLM_Settings.ClearRecordsConfirm", _plugin.Settings.Language),
                LanguageHelper.Get("LLM_Settings.ClearRecords", _plugin.Settings.Language));

            if (result)
#else
            var result = MessageBox.Show(
                LanguageHelper.Get("LLM_Settings.ClearRecordsConfirm", _plugin.Settings.Language),
                LanguageHelper.Get("LLM_Settings.ClearRecords", _plugin.Settings.Language),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result == MessageBoxResult.Yes)
#endif
            {
                _plugin.ChatCore?.RecordManager?.ClearAllRecords();
                // Long context mode: also clear overflow summaries
                (_plugin.ChatCore as ChatCoreBase)?.OverflowManager?.ClearAll();
                UpdateOverflowCounts();
#if VPET_AVALONIA
                _plugin.Host.ShowMessage(
                    LanguageHelper.Get("LLM_Settings.ClearRecordsSuccess", _plugin.Settings.Language),
                    LanguageHelper.Get("LLM_Settings.ClearRecords", _plugin.Settings.Language));
#else
                MessageBox.Show(
                    LanguageHelper.Get("LLM_Settings.ClearRecordsSuccess", _plugin.Settings.Language),
                    LanguageHelper.Get("LLM_Settings.ClearRecords", _plugin.Settings.Language),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
#endif
            }
        }

        private void Button_EditRecords_Click(object sender, RoutedEventArgs e)
        {
            var recordEditor = new winRecordEditor(_plugin);
            recordEditor.Show();
        }

#if VPET_AVALONIA
        private async void Button_ClearEmbeddingCache_Click(object sender, RoutedEventArgs e)
#else
        private void Button_ClearEmbeddingCache_Click(object sender, RoutedEventArgs e)
#endif
        {
#if VPET_AVALONIA
            var result = await NativeSettingsConfirm.ShowAsync(this,
                LanguageHelper.Get("Embedding.ClearCacheConfirm", _plugin.Settings.Language),
                LanguageHelper.Get("Embedding.ClearCache", _plugin.Settings.Language));

            if (!result)
#else
            var result = MessageBox.Show(
                LanguageHelper.Get("Embedding.ClearCacheConfirm", _plugin.Settings.Language),
                LanguageHelper.Get("Embedding.ClearCache", _plugin.Settings.Language),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result != MessageBoxResult.Yes)
#endif
                return;

            try
            {
                // 向量缓存与聊天历史同库；清空所有 model_key 的缓存以强制重建
                var store = new EmbeddingStore(HistoryManager.GetDatabasePath());
                var cleared = store.Clear();
#if VPET_AVALONIA
                _plugin.Host.ShowMessage(
                    string.Format(LanguageHelper.Get("Embedding.ClearCacheSuccess", _plugin.Settings.Language), cleared),
                    LanguageHelper.Get("Embedding.ClearCache", _plugin.Settings.Language));
#else
                MessageBox.Show(
                    string.Format(LanguageHelper.Get("Embedding.ClearCacheSuccess", _plugin.Settings.Language), cleared),
                    LanguageHelper.Get("Embedding.ClearCache", _plugin.Settings.Language),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
#endif
            }
            catch (Exception ex)
            {
#if VPET_AVALONIA
                _plugin.Host.ShowMessage($"{ex.Message}",
                    ErrorMessageHelper.GetLocalizedTitle("Error", _plugin.Settings.Language, "错误"));
#else
                MessageBox.Show($"{ex.Message}",
                    ErrorMessageHelper.GetLocalizedTitle("Error", _plugin.Settings.Language, "错误"),
                    MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            }
        }
        private async void Button_CopyLog_Click(object sender, RoutedEventArgs e)
        {
            var logBox = (ListBox)this.FindName("LogBox");
            var items = logBox.Items.Cast<object>().ToList();

            var textToCopy = await Task.Run(() =>
            {
                var sb = new System.Text.StringBuilder();
                foreach (var item in items)
                {
                    sb.AppendLine(item.ToString());
                }
                return sb.ToString();
            });

            try
            {
#if VPET_AVALONIA
                if (Clipboard is { } clipboard)
                    await clipboard.SetTextAsync(textToCopy);
#else
                Clipboard.SetText(textToCopy);
#endif
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // 即使SetText成功，也可能抛出异常，我们直接忽略它
            }
        }
        private void Button_ClearLog_Click(object sender, RoutedEventArgs e)
        {
            Logger.Clear();
        }

        /// <summary>
        /// 异步加载日志到 LogBox，避免日志过多时阻塞 UI
        /// </summary>
        private async void LoadLogsAsync()
        {
            var logBox = (ListBox)this.FindName("LogBox");
            if (logBox is null) return;

            logBox.ItemsSource = null;

            await Dispatcher.InvokeAsync(() =>
            {
                logBox.ItemsSource = Logger.Logs;
                UpdateLogCount();
            }, DispatcherPriority.Background);

            if (_logsChangedHandler is null && ReferenceEquals(_plugin.SettingWindow, this))
            {
                _logsChangedHandler = (s, args) =>
                {
                    if (_logCountPending) return;
                    _logCountPending = true;
                    Dispatcher.InvokeAsync(new Action(() =>
                    {
                        _logCountPending = false;
                        if (_logsChangedHandler is not null) UpdateLogCount();
                    }), DispatcherPriority.Background);
                };
                Logger.Logs.CollectionChanged += _logsChangedHandler;
            }
        }

        private void UpdateLogCount()
        {
            if (this.FindName("TextBlock_LogCount") is TextBlock logCountBlock)
            {
                var langCode = _plugin?.Settings?.Language;
                var total = Logger.Logs.Count;
                var maxLogCount = _plugin?.Settings?.MaxLogCount ?? 500;
                var countText = LanguageHelper.Get("Log.CountFormat", langCode);
                logCountBlock.Text = !string.IsNullOrEmpty(countText)
                    ? string.Format(countText, total, maxLogCount)
                    : $"{total} / {maxLogCount}";
            }
        }

        private void TextBox_LogSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            var logBox = (ListBox)this.FindName("LogBox");
            var searchBox = sender as TextBox;
            if (logBox is null || searchBox is null) return;

            var keyword = searchBox.Text?.Trim() ?? "";

            if (string.IsNullOrEmpty(keyword))
            {
                logBox.ItemsSource = Logger.Logs;
                return;
            }

            var filtered = new System.Collections.ObjectModel.ObservableCollection<string>(
                Logger.Logs.Where(log =>
                    log.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0));

            logBox.ItemsSource = filtered;
        }

        private async void Button_AddTool_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            StartButtonLoadingAnimation(button);

            try
            {
                await Task.Run(() =>
                {
                    var newTool = new Setting.ToolSetting();
                    _plugin.Settings.Tools.Add(newTool);
                });

                var dataGrid = (DataGrid)this.FindName("DataGrid_Tools");
                Dispatcher.Invoke(() =>
                {
                    dataGrid.ItemsSource = null;
                    dataGrid.ItemsSource = _plugin.Settings.Tools;
                });
            }
            finally
            {
                StopButtonLoadingAnimation(button);
            }
        }

        private async void Button_DeleteTool_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            StartButtonLoadingAnimation(button);

            try
            {
                var dataGrid = (DataGrid)this.FindName("DataGrid_Tools");
                var selectedTool = dataGrid.SelectedItem as Setting.ToolSetting;

                if (selectedTool is not null)
                {
                    await Task.Run(() =>
                    {
                        _plugin.Settings.Tools.Remove(selectedTool);
                    });

                    Dispatcher.Invoke(() =>
                    {
                        dataGrid.ItemsSource = null;
                        dataGrid.ItemsSource = _plugin.Settings.Tools;
                    });
                }
            }
            finally
            {
                StopButtonLoadingAnimation(button);
            }
        }

        private void DataGrid_Plugins_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // 插件选择变化时的处理逻辑
            // 这里可以添加需要的逻辑，目前保持空实现以避免编译错误
        }

        private async void Button_ImportPlugin_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
#if VPET_AVALONIA
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                FileTypeFilter = new[] { new FilePickerFileType("插件文件 (*.dll)") { Patterns = new[] { "*.dll" } } }
            });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } fileName)
#else
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "插件文件 (*.dll)|*.dll"
            };
            if (dialog.ShowDialog() == true && dialog.FileName is { } fileName)
#endif
            {
                StartButtonLoadingAnimation(button);
                try
                {
                    await Task.Run(() => _plugin.ImportPlugin(fileName));
                    Button_RefreshPlugins_Click(this, new RoutedEventArgs());
                }
                finally
                {
                    StopButtonLoadingAnimation(button);
                }
            }
        }

#if !VPET_AVALONIA
        private void Hyperlink_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = e.Uri.AbsoluteUri,
                UseShellExecute = true
            };
            System.Diagnostics.Process.Start(psi);
            e.Handled = true;
        }
#endif

        public void RefreshPluginList()
        {
            Button_RefreshPlugins_Click(this, new RoutedEventArgs());
        }

        /// <summary>
        /// 枚举实现 IPluginTab 的已启用插件，把各自的 UserControl 挂进「插件面板」Tab 下的子 Tab。
        /// 每个面板 try/catch 包裹，单个插件出错只影响它自己的子 Tab，不拖垮整窗。
        /// </summary>
        private void PopulatePluginPanels()
        {
            try
            {
                if (PluginPanelTabs is null) return;
                PluginPanelTabs.Items.Clear();

                var tabPlugins = PluginManager.Plugins
                    .Where(p => p.Enabled)
                    .OfType<IPluginTab>()
                    .ToList();

                foreach (var p in tabPlugins)
                {
                    TabItem item;
                    try
                    {
                        var panel = p.CreatePanel();
                        item = new TabItem { Header = p.TabTitle, Content = panel };
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"PopulatePluginPanels: 插件 {p.Name} 面板创建失败: {ex}");
                        item = new TabItem
                        {
                            Header = p.TabTitle,
                            Content = new TextBlock
                            {
                                Margin = new Thickness(16),
                                TextWrapping = TextWrapping.Wrap,
                                Text = $"面板加载失败：{ex.Message}"
                            }
                        };
                    }
                    PluginPanelTabs.Items.Add(item);
                }

                if (PluginPanelTabs.Items.Count > 0)
                {
                    PluginPanelTabs.SelectedIndex = 0;
                    SetControlVisibility(PluginPanelTabs, true);
                    if (PluginPanelsEmptyHint is not null) SetControlVisibility(PluginPanelsEmptyHint, false);
                }
                else
                {
                    SetControlVisibility(PluginPanelTabs, false);
                    if (PluginPanelsEmptyHint is not null) SetControlVisibility(PluginPanelsEmptyHint, true);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"PopulatePluginPanels 失败: {ex.Message}");
                // 出错时也不能让上一轮的面板留在页面上：那可能是已禁用插件的旧界面。
                // 退到"暂无面板"的空提示，和没有任何面板插件时一致。
                if (PluginPanelTabs.Items.Count == 0)
                {
                    SetControlVisibility(PluginPanelTabs, false);
                    if (PluginPanelsEmptyHint is not null) SetControlVisibility(PluginPanelsEmptyHint, true);
                }
            }
        }

        /// <summary>
        /// 刷新TTS插件状态显示
        /// </summary>
        /// <param name="hasEnabledPlugin">是否检测到已启用的TTS插件</param>
        /// <param name="enabledPluginNames">已启用的插件名称列表</param>
        public void RefreshTTSPluginStatus(bool hasEnabledPlugin, string enabledPluginNames)
        {
            try
            {
                // 确保在UI线程上执行
                if (!Dispatcher.CheckAccess())
                {
                    Dispatcher.Invoke(() => RefreshTTSPluginStatus(hasEnabledPlugin, enabledPluginNames));
                    return;
                }

                // 查找TTS状态提示文本
                var ttsStatusText = this.FindName("TextBlock_TTS_PluginStatus") as TextBlock;
                if (ttsStatusText is null)
                    return;

                if (hasEnabledPlugin)
                {
                    // 检测到其他TTS插件已启用 - 显示提示信息
                    Logger.Log($"设置窗口: 检测到其他TTS插件已启用 ({enabledPluginNames})，显示软禁用提示");

                    // 使用本地化字符串（如果可用）
                    var localizedText = LocalizationService.Instance["TTS.PluginDetectedWarning"];
                    if (!string.IsNullOrEmpty(localizedText))
                    {
                        ttsStatusText.Text = string.Format(localizedText, enabledPluginNames);
                    }
                    else
                    {
                        // 回退到硬编码文本
                        ttsStatusText.Text = $"⚠ 检测到 {enabledPluginNames} 插件已启用，内置TTS将被自动跳过";
                    }
                    SetControlVisibility(ttsStatusText, true);
                }
                else
                {
                    // 未检测到其他TTS插件 - 隐藏提示
                    Logger.Log("设置窗口: 未检测到其他TTS插件，隐藏软禁用提示");
                    SetControlVisibility(ttsStatusText, false);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"刷新TTS插件状态时发生错误: {ex.Message}");
            }
        }

        private void PluginEnabled_Click(object sender, RoutedEventArgs e)
        {
            if (sender is CheckBox checkBox && checkBox.DataContext is UnifiedPluginItem item && item.LocalPlugin is not null)
            {
                var langCode = _plugin.Settings.Language;

                try
                {
                    bool isEnabled = checkBox.IsChecked ?? false;
                    item.IsEnabled = isEnabled;
                    item.LocalPlugin.Enabled = isEnabled;

                    if (isEnabled)
                    {
                        try
                        {
                            if (!PluginLifecycleGuard.SafeInitialize(item.LocalPlugin, _plugin))
                                throw new TimeoutException(LanguageHelper.Get("Plugin.InitializeTimeout", langCode) ?? "插件初始化超时或失败，已跳过。");
                            // Convert new-style plugin to legacy interface for ChatCore
                            var legacyPlugin = global::VPetLLM.Core.PluginCompatibility.ToLegacy(item.LocalPlugin);
                            _plugin.ChatCore?.AddPlugin(legacyPlugin);
                            Logger.Log($"Plugin '{item.LocalPlugin.Name}' has been enabled and initialized.");
                        }
                        catch (Exception ex)
                        {
                            // 如果初始化失败，回滚状态
                            item.IsEnabled = false;
                            item.LocalPlugin.Enabled = false;
                            checkBox.IsChecked = false;

                            var errorMsg = $"{LanguageHelper.Get("Plugin.InitializeFailed", langCode) ?? "插件初始化失败"}: {ex.Message}";
#if VPET_AVALONIA
                            _plugin.Host.ShowMessage(errorMsg, LanguageHelper.Get("Error", langCode) ?? "错误");
#else
                            MessageBox.Show(errorMsg, LanguageHelper.Get("Error", langCode) ?? "错误", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
                            Logger.Log($"Plugin '{item.LocalPlugin.Name}' initialization failed: {ex.Message}");
                            return;
                        }
                    }
                    else
                    {
                        try
                        {
                            PluginLifecycleGuard.SafeUnload(item.LocalPlugin);
                            // Convert new-style plugin to legacy interface for ChatCore
                            var legacyPlugin = global::VPetLLM.Core.PluginCompatibility.ToLegacy(item.LocalPlugin);
                            _plugin.ChatCore?.RemovePlugin(legacyPlugin);
                            Logger.Log($"Plugin '{item.LocalPlugin.Name}' has been disabled and unloaded.");
                        }
                        catch (Exception ex)
                        {
                            Logger.Log($"Warning: Plugin '{item.LocalPlugin.Name}' unload failed: {ex.Message}");
                            // 卸载失败不回滚状态，因为插件可能已经部分卸载
                        }
                    }

                    // 更新状态文本
                    item.StatusText = isEnabled ?
                        LanguageHelper.Get("Plugin.StatusRunning", langCode) ?? "运行中" :
                        LanguageHelper.Get("Plugin.StatusDisabled", langCode) ?? "已禁用";

                    // 更新描述（因为启用/禁用状态可能影响多语言描述的获取）
                    try
                    {
                        // 启停后插件持有的宿主引用变了，之前探测到的文案可能过期。
                        PluginDescriptionProbe.Invalidate(item.LocalPlugin.Name);
                        var updatedDescription = GetPluginDescription(item.LocalPlugin, langCode);
                        item.Description = updatedDescription;
                        item.OriginalDescription = updatedDescription;
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"Warning: Failed to update plugin description for '{item.LocalPlugin.Name}': {ex.Message}");
                    }

                    // 刷新DataGrid显示
                    try
                    {
                        if (FindName("DataGrid_Plugins") is DataGrid dataGrid)
                        {
                            RefreshGridItems(dataGrid);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"Warning: Failed to refresh plugin grid: {ex.Message}");
                    }

                    // 保存插件状态
                    try
                    {
                        _plugin.SavePluginStates();
                        Logger.Log("Plugin states have been saved.");
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"Warning: Failed to save plugin states: {ex.Message}");
                    }

                    // 启停会改变插件注册的渠道用途，通知渠道管理等订阅方刷新
                    PluginManager.RaisePluginsChanged();
                }
                catch (Exception ex)
                {
                    var errorMsg = $"{LanguageHelper.Get("Plugin.OperationFailed", langCode) ?? "插件操作失败"}: {ex.Message}";
#if VPET_AVALONIA
                    _plugin.Host.ShowMessage(errorMsg, LanguageHelper.Get("Error", langCode) ?? "错误");
#else
                    MessageBox.Show(errorMsg, LanguageHelper.Get("Error", langCode) ?? "错误", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
                    Logger.Log($"Plugin operation failed for '{item.LocalPlugin?.Name}': {ex}");

                    // 尝试重置复选框状态
                    try
                    {
                        checkBox.IsChecked = item.LocalPlugin?.Enabled ?? false;
                    }
                    catch
                    {
                        // 忽略重置失败
                    }
                }
            }
        }


        private void LoadSkillsData()
        {
            try
            {
                var skillManager = _plugin.ChatCore?.SkillManager;
                if (skillManager is not null)
                {
                    var skills = skillManager.GetAllSkills();
                    var displayItems = SkillDisplayItem.FromSkills(skills);
                    if (FindName("DataGrid_Skills") is DataGrid dataGrid)
                    {
                        dataGrid.ItemsSource = displayItems;
                    }
                }
                else
                {
                    if (FindName("DataGrid_Skills") is DataGrid dataGrid)
                    {
                        dataGrid.ItemsSource = new List<SkillDisplayItem>();
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Error loading skills: {ex.Message}");
            }
        }

        private void Button_SkillsRefresh_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button is not null && !button.IsEnabled) return;
            StartButtonLoadingAnimation(button);
            try
            {
                LoadSkillsData();
            }
            finally
            {
                StopButtonLoadingAnimation(button);
            }
        }

#if VPET_AVALONIA
        private async void Button_SkillRowDelete_Click(object sender, RoutedEventArgs e)
#else
        private void Button_SkillRowDelete_Click(object sender, RoutedEventArgs e)
#endif
        {
            var button = sender as Button;
            var langCode = _plugin.Settings.Language;
            var skill = (button?.DataContext as SkillDisplayItem);
            if (skill is null) return;

            var confirmMsg = string.Format(
                LanguageHelper.Get("Skills.ConfirmDelete", langCode) ?? "Are you sure you want to delete skill \"{0}\"?",
                skill.Name);

#if VPET_AVALONIA
            var result = await NativeSettingsConfirm.ShowAsync(this, confirmMsg,
                LanguageHelper.Get("Warning", langCode) ?? "Warning");

            if (!result) return;
#else
            var result = MessageBox.Show(confirmMsg,
                LanguageHelper.Get("Warning", langCode) ?? "Warning",
                MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (result != MessageBoxResult.Yes) return;
#endif

            StartButtonLoadingAnimation(button);
            try
            {
                var skillManager = _plugin.ChatCore?.SkillManager;
                if (skillManager is not null)
                {
                    skillManager.DeleteSkill(skill.Name);
                }
                LoadSkillsData();
            }
            catch (Exception ex)
            {
                Logger.Log($"Error deleting skill: {ex.Message}");
#if VPET_AVALONIA
                _plugin.Host.ShowMessage(
                    $"{LanguageHelper.Get("Error", langCode) ?? "Error"}: {ex.Message}",
                    LanguageHelper.Get("Error", langCode) ?? "Error");
#else
                MessageBox.Show(
                    $"{LanguageHelper.Get("Error", langCode) ?? "Error"}: {ex.Message}",
                    LanguageHelper.Get("Error", langCode) ?? "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            }
            finally
            {
                StopButtonLoadingAnimation(button);
            }
        }

#if VPET_AVALONIA
        private async void Button_SkillRowExport_Click(object sender, RoutedEventArgs e)
#else
        private void Button_SkillRowExport_Click(object sender, RoutedEventArgs e)
#endif
        {
            var button = sender as Button;
            var langCode = _plugin.Settings.Language;
            var skill = (button?.DataContext as SkillDisplayItem);
            if (skill is null) return;

#if VPET_AVALONIA
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = LanguageHelper.Get("Skills.Export", langCode) ?? "Export Skill",
                SuggestedFileName = $"VPetLLM_Skill_{skill.Name}.json",
                DefaultExtension = "json",
                FileTypeChoices = new[] { new FilePickerFileType("JSON files (*.json)") { Patterns = new[] { "*.json" } } }
            });
            if (file is null) return;
#else
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "JSON files (*.json)|*.json",
                Title = LanguageHelper.Get("Skills.Export", langCode) ?? "Export Skill",
                FileName = $"VPetLLM_Skill_{skill.Name}.json"
            };

            if (dialog.ShowDialog() != true) return;
#endif

            try
            {
                var item = new SkillExportItem
                {
                    Name = skill.Name,
                    Description = skill.Description,
                    TriggerHint = skill.TriggerHint,
                    ActionTemplate = skill.ActionTemplate,
                    Enabled = skill.Enabled
                };

                var json = JsonConvert.SerializeObject(new[] { item }, Formatting.Indented);
#if VPET_AVALONIA
                await using var output = await file.OpenWriteAsync();
                using var writer = new StreamWriter(output);
                await writer.WriteAsync(json);
#else
                File.WriteAllText(dialog.FileName, json);
#endif

#if VPET_AVALONIA
                _plugin.Host.ShowMessage(
                    LanguageHelper.Get("Skills.ExportResult", langCode)?.Replace("{0}", "1") ?? "Exported 1 skill.",
                    LanguageHelper.Get("Skills.Export", langCode) ?? "Export");
#else
                MessageBox.Show(
                    LanguageHelper.Get("Skills.ExportResult", langCode)?.Replace("{0}", "1") ?? "Exported 1 skill.",
                    LanguageHelper.Get("Skills.Export", langCode) ?? "Export",
                    MessageBoxButton.OK, MessageBoxImage.Information);
#endif
            }
            catch (Exception ex)
            {
                Logger.Log($"Skill export error: {ex.Message}");
#if VPET_AVALONIA
                _plugin.Host.ShowMessage($"Export failed: {ex.Message}",
                    LanguageHelper.Get("Error", langCode) ?? "Error");
#else
                MessageBox.Show($"Export failed: {ex.Message}",
                    LanguageHelper.Get("Error", langCode) ?? "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            }
        }

        private void Button_SkillRowView_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var langCode = _plugin.Settings.Language;
            var skill = (button?.DataContext as SkillDisplayItem);
            if (skill is null) return;

            var sb = new StringBuilder();
            sb.AppendLine($"Name: {skill.Name}");
            sb.AppendLine($"Description: {skill.Description}");
            sb.AppendLine($"Trigger: {skill.TriggerHint}");
            sb.AppendLine($"Used: {skill.UseCount} times");
            sb.AppendLine($"Last Used: {(skill.LastUsed?.ToString("yyyy-MM-dd HH:mm") ?? "Never")}");
            sb.AppendLine(new string('-', 40));
            sb.AppendLine("Action Template:");
            sb.AppendLine(skill.ActionTemplate);

#if VPET_AVALONIA
            _plugin.Host.ShowMessage(sb.ToString(),
                LanguageHelper.Get("Skills.View", langCode) ?? "Skill Details");
#else
            MessageBox.Show(sb.ToString(),
                LanguageHelper.Get("Skills.View", langCode) ?? "Skill Details",
                MessageBoxButton.OK, MessageBoxImage.Information);
#endif
        }

#if VPET_AVALONIA
        private async void Button_SkillsImport_Click(object sender, RoutedEventArgs e)
#else
        private void Button_SkillsImport_Click(object sender, RoutedEventArgs e)
#endif
        {
            var button = sender as Button;
            var langCode = _plugin.Settings.Language;

#if VPET_AVALONIA
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = LanguageHelper.Get("Skills.Import", langCode) ?? "Import Skills",
                FileTypeFilter = new[] { new FilePickerFileType("JSON files (*.json)") { Patterns = new[] { "*.json" } } }
            });
            if (files.FirstOrDefault() is not { } file) return;
#else
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "JSON files (*.json)|*.json",
                Title = LanguageHelper.Get("Skills.Import", langCode) ?? "Import Skills"
            };

            if (dialog.ShowDialog() != true) return;
#endif

            StartButtonLoadingAnimation(button);
            try
            {
#if VPET_AVALONIA
                await using var input = await file.OpenReadAsync();
                using var reader = new StreamReader(input);
                var json = await reader.ReadToEndAsync();
#else
                var json = File.ReadAllText(dialog.FileName);
#endif
                var items = JsonConvert.DeserializeObject<List<SkillImportItem>>(json);

                if (items is null || items.Count == 0)
                {
#if VPET_AVALONIA
                    _plugin.Host.ShowMessage(
                        LanguageHelper.Get("Skills.ImportEmpty", langCode) ?? "File contains no valid skills.",
                        LanguageHelper.Get("Warning", langCode) ?? "Warning");
#else
                    MessageBox.Show(
                        LanguageHelper.Get("Skills.ImportEmpty", langCode) ?? "File contains no valid skills.",
                        LanguageHelper.Get("Warning", langCode) ?? "Warning",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
#endif
                    return;
                }

                var skillManager = _plugin.ChatCore?.SkillManager;
                if (skillManager is null)
                {
#if VPET_AVALONIA
                    _plugin.Host.ShowMessage("SkillManager not available.", "Error");
#else
                    MessageBox.Show("SkillManager not available.", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
                    return;
                }

                int imported = 0, skipped = 0;
                foreach (var item in items)
                {
                    if (string.IsNullOrWhiteSpace(item.Name))
                    {
                        skipped++;
                        continue;
                    }

                    var existing = skillManager.GetSkill(item.Name);
                    if (existing is not null)
                    {
                        skipped++;
                        continue;
                    }

                    var created = skillManager.CreateSkill(
                        item.Name,
                        item.Description ?? "",
                        item.TriggerHint ?? "",
                        item.ActionTemplate ?? "");

                    if (created is not null)
                    {
                        if (!item.Enabled)
                            skillManager.ModifySkill(item.Name, null, null, null, false);
                        imported++;
                    }
                    else
                    {
                        skipped++;
                    }
                }

                LoadSkillsData();

                var resultMsg = string.Format(
                    LanguageHelper.Get("Skills.ImportResult", langCode) ?? "Import complete. {0} imported, {1} skipped.",
                    imported, skipped);
#if VPET_AVALONIA
                _plugin.Host.ShowMessage(resultMsg,
                    LanguageHelper.Get("Skills.Import", langCode) ?? "Import");
#else
                MessageBox.Show(resultMsg,
                    LanguageHelper.Get("Skills.Import", langCode) ?? "Import",
                    MessageBoxButton.OK, imported > 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
#endif
            }
            catch (Exception ex)
            {
                Logger.Log($"Skills Import error: {ex.Message}");
#if VPET_AVALONIA
                _plugin.Host.ShowMessage($"Import failed: {ex.Message}",
                    LanguageHelper.Get("Error", langCode) ?? "Error");
#else
                MessageBox.Show($"Import failed: {ex.Message}",
                    LanguageHelper.Get("Error", langCode) ?? "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            }
            finally
            {
                StopButtonLoadingAnimation(button);
            }
        }

        private void Window_Closed(object? sender, EventArgs e)
        {
            _plugin.TTSServiceAvailabilityChanged -= OnTTSServiceAvailabilityChanged;

            // 摘掉挂在单例/静态对象上的处理器，否则它们会把整个窗口一直钉在内存里
            if (_localizationChangedHandler is not null)
            {
                LocalizationService.Instance.PropertyChanged -= _localizationChangedHandler;
                _localizationChangedHandler = null;
            }

            if (_logsChangedHandler is not null)
            {
                Logger.Logs.CollectionChanged -= _logsChangedHandler;
                _logsChangedHandler = null;
            }

            // 日志列表直接绑的是静态集合，不解绑同样会留一条引用链
            if (this.FindName("LogBox") is ListBox logBox)
            {
                logBox.ItemsSource = null;
            }

            // 停止并清理定时器
            _autoSaveTimer?.Stop();
            _autoSaveTimer = null;

            // 这个去抖计时器原先没有清理：仍在运行的 DispatcherTimer 由 Dispatcher 持有，
            // 既会漏掉窗口，也可能在窗口关闭后再触发一次 SaveSettings
            _secretSaveTimer?.Stop();
            _secretSaveTimer = null;

            // 释放TTS资源
            _ttsService?.Dispose();
            _ttsService = null;

            _plugin.SettingWindow = null;
            _plugin.FloatingSidebarManager?.OnSettingsWindowClosed();
        }

        #region 自动保存逻辑

        /// <summary>
        /// 初始化自动保存定时器
        /// </summary>
        private void InitializeAutoSaveTimer()
        {
            _autoSaveTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(500) // 500ms延迟
            };
            _autoSaveTimer.Tick += AutoSaveTimer_Tick;
        }

        // 密钥输入去抖保存（避免每次按键均触发保存）
        private void InitializeSecretSaveTimer()
        {
            _secretSaveTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(800)
            };
            _secretSaveTimer.Tick += (s, e) =>
            {
                _secretSaveTimer?.Stop();
                if (_isReadyToSave)
                {
                    SaveSettings();
                }
            };
        }

        private void ScheduleSecretSave()
        {
            if (!_isReadyToSave || _isLoadingSettings || _isSaving) return;
            // 标记有未保存变更，但不立即保存，延迟到用户停止输入片刻
            _hasUnsavedChanges = true;
            _secretSaveTimer?.Stop();
            _secretSaveTimer?.Start();
        }

        /// <summary>
        /// 调度自动保存（异步合并，避免UI线程阻塞/重入）
        /// </summary>
        /// <param name="immediate">保留参数，维持兼容</param>
        private void ScheduleAutoSave(bool immediate = false)
        {
            if (!_isReadyToSave || _isLoadingSettings || _isSaving) return;

            lock (_saveLock)
            {
                _hasUnsavedChanges = true;
                if (_isSaveScheduled) return;
                _isSaveScheduled = true;
            }

            // 异步合并到一次保存，使用后台优先级，不阻塞事件回调/布局周期
            Dispatcher.InvokeAsync(new Action(() =>
            {
                bool doSave = false;
                lock (_saveLock)
                {
                    if (_hasUnsavedChanges)
                    {
                        _hasUnsavedChanges = false;
                        doSave = true;
                    }
                    _isSaveScheduled = false;
                }
                if (doSave)
                {
                    SaveSettings();
                }
            }), DispatcherPriority.Background);
        }

        /// <summary>
        /// 自动保存定时器事件
        /// </summary>
        private void AutoSaveTimer_Tick(object sender, EventArgs e)
        {
            _autoSaveTimer?.Stop();

            if (_hasUnsavedChanges)
            {
                SaveSettings();
            }
        }

        private void SwitchToSimple_Click(object sender, RoutedEventArgs e)
        {
            AutoSaveTimer_Tick(sender, e);
            Close();
            _plugin.SwitchSettingsMode(simple: true);
        }

        private void OpenOnboarding_Click(object sender, RoutedEventArgs e)
        {
            AutoSaveTimer_Tick(sender, e);
            Close();
            _plugin.ShowOnboarding(firstRun: false);
        }

        private void ShowOnboardingOnStartup_Click(object sender, RoutedEventArgs e)
        {
            _plugin.Settings.ShowOnboardingOnStartup = Cb_ShowOnboardingOnStartup.IsChecked == true;
            _plugin.Settings.Save();
        }

        #endregion

#if VPET_AVALONIA
        private readonly Dictionary<Button, CancellationTokenSource> _buttonAnimations = new();
#endif

        // 旋转动画辅助方法
        private void StartButtonLoadingAnimation(Button button)
        {
            if (button is null) return;

            // 保存原始内容
            button.Tag = button.Content;

            // 创建旋转图标
            var rotateIcon = new TextBlock
            {
                Text = "⟳",
                FontSize = 14,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
#if VPET_AVALONIA
                RenderTransformOrigin = RelativePoint.Center
#else
                RenderTransformOrigin = new Point(0.5, 0.5)
#endif
            };

            // 创建旋转变换
            var rotateTransform = new RotateTransform();
            rotateIcon.RenderTransform = rotateTransform;

#if VPET_AVALONIA
            button.Content = rotateIcon;
            button.IsEnabled = false;

            var cancellation = new CancellationTokenSource();
            _buttonAnimations[button] = cancellation;
            var animation = new Animation
            {
                Duration = TimeSpan.FromSeconds(1),
                IterationCount = IterationCount.Infinite,
                Children =
                {
                    new KeyFrame { Cue = new Cue(0), Setters = { new Setter(RotateTransform.AngleProperty, 0d) } },
                    new KeyFrame { Cue = new Cue(1), Setters = { new Setter(RotateTransform.AngleProperty, 360d) } }
                }
            };
            _ = animation.RunAsync(rotateIcon, cancellation.Token);
#else
            // 创建旋转动画
            var rotateAnimation = new DoubleAnimation
            {
                From = 0,
                To = 360,
                Duration = TimeSpan.FromSeconds(1),
                RepeatBehavior = RepeatBehavior.Forever
            };

            // 设置按钮内容为旋转图标
            button.Content = rotateIcon;
            button.IsEnabled = false;

            // 开始动画
            rotateTransform.BeginAnimation(RotateTransform.AngleProperty, rotateAnimation);
#endif
        }

        private void StopButtonLoadingAnimation(Button button)
        {
            if (button is null) return;

            // 停止动画
#if VPET_AVALONIA
            if (_buttonAnimations.Remove(button, out var cancellation))
            {
                cancellation.Cancel();
                cancellation.Dispose();
            }
#else
            if (button.Content is TextBlock rotateIcon && rotateIcon.RenderTransform is RotateTransform transform)
            {
                transform.BeginAnimation(RotateTransform.AngleProperty, null);
            }
#endif

            // 恢复原始内容
            if (button.Tag is not null)
            {
                button.Content = button.Tag;
                button.Tag = null;
            }

            // 确保按钮重新启用
            button.IsEnabled = true;

            // 强制更新按钮状态
            button.UpdateLayout();
        }

        private void UpdateUIForLanguage()
        {
            var langCode = _plugin.Settings.Language;

            if (FindName("Tab_LLM") is TabItem tabLLM) tabLLM.Header = LanguageHelper.Get("LLM_Settings.Tab", langCode);
            if (FindName("Tab_Language") is TabItem tabLanguage) tabLanguage.Header = LanguageHelper.Get("Language.Tab", langCode);
            if (FindName("Tab_Advanced") is TabItem tabAdvanced) tabAdvanced.Header = LanguageHelper.Get("Advanced_Options.Tab", langCode);
            if (FindName("Tab_Tools") is TabItem tabTools) tabTools.Header = LanguageHelper.Get("Tools.Tab", langCode);
            if (FindName("Tab_Log") is TabItem tabLog) tabLog.Header = LanguageHelper.Get("Log.Tab", langCode);
            if (FindName("Tab_Plugin") is TabItem tabPlugin) tabPlugin.Header = LanguageHelper.Get("Plugin.Tab", langCode);
            if (FindName("Tab_Skills") is TabItem tabSkills) tabSkills.Header = LanguageHelper.Get("Skills.Tab", langCode);
            if (FindName("Tab_Proxy") is TabItem tabProxy) tabProxy.Header = LanguageHelper.Get("Proxy.Tab", langCode);
            if (FindName("Tab_TTS") is TabItem tabTTS) tabTTS.Header = LanguageHelper.Get("TTS.Tab", langCode);

            if (FindName("Label_Language") is Label labelLanguage) labelLanguage.Content = LanguageHelper.Get("Language.Select", langCode);
            if (FindName("Label_PromptLanguage") is Label labelPromptLanguage) labelPromptLanguage.Content = LanguageHelper.Get("Language.PromptLanguage", langCode);
            if (FindName("TextBlock_PromptLanguageTooltip") is TextBlock textBlockPromptLanguageTooltip) textBlockPromptLanguageTooltip.Text = LanguageHelper.Get("Language.PromptLanguageTooltip", langCode);
            if (FindName("Label_AiName") is Label labelAiName) labelAiName.Content = LanguageHelper.Get("LLM_Settings.AiName", langCode);
            if (FindName("Label_UserName") is Label labelUserName) labelUserName.Content = LanguageHelper.Get("LLM_Settings.UserName", langCode);
            if (FindName("CheckBox_FollowVPetName") is CheckBox checkBoxFollowVPetName) checkBoxFollowVPetName.Content = LanguageHelper.Get("LLM_Settings.FollowVPetName", langCode);
            if (FindName("Label_Role") is Label labelRole) labelRole.Content = LanguageHelper.Get("LLM_Settings.Role", langCode);
            if (FindName("CheckBox_EnableAppearance") is CheckBox checkBoxEnableAppearance) checkBoxEnableAppearance.Content = LanguageHelper.Get("LLM_Settings.EnableAppearance", langCode);
            if (FindName("Label_Emphasis") is Label labelEmphasis) labelEmphasis.Content = LanguageHelper.Get("LLM_Settings.Emphasis", langCode);
            if (FindName("Label_ContextControl") is Label labelContextControl) labelContextControl.Content = LanguageHelper.Get("LLM_Settings.ContextControl", langCode);
            if (FindName("CheckBox_KeepContext") is CheckBox checkBoxKeepContext) checkBoxKeepContext.Content = LanguageHelper.Get("LLM_Settings.KeepContext", langCode);
            if (FindName("CheckBox_SeparateChatByProvider") is CheckBox checkBoxSeparateChatByProvider) checkBoxSeparateChatByProvider.Content = LanguageHelper.Get("LLM_Settings.SeparateChatByProvider", langCode);
            if (FindName("CheckBox_EnableRecords") is CheckBox checkBoxEnableRecords) checkBoxEnableRecords.Content = LanguageHelper.Get("LLM_Settings.EnableRecords", langCode);
            if (FindName("Button_ClearContext") is Button buttonClearContext) buttonClearContext.Content = LanguageHelper.Get("LLM_Settings.ClearContext", langCode);
            if (FindName("Button_EditContext") is Button buttonEditContext) buttonEditContext.Content = LanguageHelper.Get("LLM_Settings.EditContext", langCode);
            if (FindName("Button_ClearRecords") is Button buttonClearRecords) buttonClearRecords.Content = LanguageHelper.Get("LLM_Settings.ClearRecords", langCode);
            if (FindName("Button_EditRecords") is Button buttonEditRecords) buttonEditRecords.Content = LanguageHelper.Get("LLM_Settings.EditRecords", langCode);

            ChannelManager?.RefreshLanguage();

            if (FindName("CheckBox_EnableAction") is CheckBox checkBoxEnableAction)
            {
                checkBoxEnableAction.Content = LanguageHelper.Get("Advanced_Options.EnableAction", langCode);
                if (GetControlToolTip(checkBoxEnableAction) is ToolTip toolTip)
                {
                    toolTip.Content = LanguageHelper.Get("Advanced_Options.EnableActionToolTip", langCode);
                }
            }
            if (FindName("CheckBox_EnableBuy") is CheckBox checkBoxEnableBuy) checkBoxEnableBuy.Content = LanguageHelper.Get("Advanced_Options.EnableBuy", langCode);
            if (FindName("CheckBox_EnableState") is CheckBox checkBoxEnableState) checkBoxEnableState.Content = LanguageHelper.Get("Advanced_Options.EnableState", langCode);
            if (FindName("CheckBox_EnableExtendedState") is CheckBox checkBoxEnableExtendedState)
            {
                checkBoxEnableExtendedState.Content = LanguageHelper.Get("Advanced_Options.EnableExtendedState", langCode);
                if (GetControlToolTip(checkBoxEnableExtendedState) is ToolTip toolTipExtState)
                {
                    toolTipExtState.Content = LanguageHelper.Get("Advanced_Options.EnableExtendedStateToolTip", langCode);
                }
            }
            if (FindName("CheckBox_EnableActionExecution") is CheckBox checkBoxEnableActionExecution) checkBoxEnableActionExecution.Content = LanguageHelper.Get("Advanced_Options.EnableActionExecution", langCode);
            if (FindName("CheckBox_EnableMove") is CheckBox checkBoxEnableMove) checkBoxEnableMove.Content = LanguageHelper.Get("Advanced_Options.EnableMove", langCode);
            if (FindName("CheckBox_EnableTime") is CheckBox checkBoxEnableTime) checkBoxEnableTime.Content = LanguageHelper.Get("Advanced_Options.EnableTime", langCode);
            if (FindName("CheckBox_EnableBuyFeedback") is CheckBox checkBoxEnableBuyFeedback)
            {
                checkBoxEnableBuyFeedback.Content = LanguageHelper.Get("BuyInteraction.Enable", langCode);
                if (GetControlToolTip(checkBoxEnableBuyFeedback) is ToolTip toolTip && toolTip.Content is TextBlock textBlock)
                {
                    textBlock.Text = LanguageHelper.Get("BuyInteraction.EnableTooltip", langCode);
                }
            }
            if (FindName("CheckBox_EnableLiveMode") is CheckBox checkBoxEnableLiveMode)
            {
                checkBoxEnableLiveMode.Content = LanguageHelper.Get("Advanced_Options.EnableLiveMode", langCode);
                if (GetControlToolTip(checkBoxEnableLiveMode) is ToolTip toolTip && toolTip.Content is TextBlock textBlock)
                {
                    textBlock.Text = LanguageHelper.Get("Advanced_Options.EnableLiveModeToolTip", langCode);
                }
            }
            if (FindName("CheckBox_EnableBubbleExclusive") is CheckBox checkBoxEnableBubbleExclusive)
            {
                checkBoxEnableBubbleExclusive.Content = LanguageHelper.Get("Advanced_Options.EnableBubbleExclusive", langCode);
                if (GetControlToolTip(checkBoxEnableBubbleExclusive) is ToolTip bubbleExclusiveToolTip
                    && bubbleExclusiveToolTip.Content is TextBlock bubbleExclusiveTip)
                {
                    bubbleExclusiveTip.Text = LanguageHelper.Get("Advanced_Options.EnableBubbleExclusiveToolTip", langCode);
                }
            }
            if (FindName("CheckBox_EnableHistoryCompression") is CheckBox checkBoxEnableHistoryCompression) checkBoxEnableHistoryCompression.Content = LanguageHelper.Get("Advanced_Options.EnableHistoryCompression", langCode);

            // 压缩模式
            if (FindName("TextBlock_CompressionMode") is TextBlock textBlockCompressionMode) textBlockCompressionMode.Text = LanguageHelper.Get("Advanced_Options.CompressionMode", langCode);
            if (FindName("ComboBox_CompressionMode") is ComboBox comboBoxCompressionMode)
            {
                foreach (ComboBoxItem item in comboBoxCompressionMode.Items)
                {
                    var tag = item.Tag.ToString();
                    item.Content = LanguageHelper.Get($"Advanced_Options.CompressionMode_{tag}", langCode);
                }
            }

            // 消息数量阈值
            if (FindName("TextBlock_HistoryCompressionThreshold") is TextBlock textBlockHistoryCompressionThreshold) textBlockHistoryCompressionThreshold.Text = LanguageHelper.Get("Advanced_Options.HistoryCompressionThreshold", langCode);
            if (FindName("TextBlock_CurrentContextLengthLabel") is TextBlock textBlockCurrentContextLengthLabel) textBlockCurrentContextLengthLabel.Text = LanguageHelper.Get("Advanced_Options.CurrentContextLength", langCode);
            if (FindName("TextBlock_CurrentContextLength") is TextBlock textBlockCurrentContextLength)
            {
                if (_plugin.ChatCore != null)
                {
                    try
                    {
                        textBlockCurrentContextLength.Text = _plugin.ChatCore.GetChatHistory().Count.ToString();
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"Error getting chat history count: {ex.Message}");
                        textBlockCurrentContextLength.Text = "0";
                    }
                }
                else
                {
                    textBlockCurrentContextLength.Text = "0";
                }
            }

            // Token数量阈值
            if (FindName("TextBlock_HistoryCompressionTokenThreshold") is TextBlock textBlockHistoryCompressionTokenThreshold) textBlockHistoryCompressionTokenThreshold.Text = LanguageHelper.Get("Advanced_Options.HistoryCompressionTokenThreshold", langCode);
            if (FindName("TextBlock_CurrentTokenCountLabel") is TextBlock textBlockCurrentTokenCountLabel) textBlockCurrentTokenCountLabel.Text = LanguageHelper.Get("Advanced_Options.CurrentTokenCount", langCode);
            if (FindName("TextBlock_CurrentTokenCount") is TextBlock textBlockCurrentTokenCount)
            {
                if (_plugin.ChatCore != null)
                {
                    try
                    {
                        textBlockCurrentTokenCount.Text = _plugin.ChatCore.GetCurrentTokenCount().ToString();
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"Error getting current token count: {ex.Message}");
                        textBlockCurrentTokenCount.Text = "0";
                    }
                }
                else
                {
                    textBlockCurrentTokenCount.Text = "0";
                }
            }

            // 总结后保留对话消息数
            if (FindName("TextBlock_CompressionRetainCount") is TextBlock textBlockCompressionRetainCount) textBlockCompressionRetainCount.Text = LanguageHelper.Get("Advanced_Options.CompressionRetainCount", langCode);

            // 上下文模式选择本地化
            if (FindName("TextBlock_ContextMode") is TextBlock tbCtxMode)
                tbCtxMode.Text = LanguageHelper.Get("Advanced_Options.ContextMode", langCode);
            if (FindName("ComboBox_ContextMode") is ComboBox cmbCtxMode)
            {
                foreach (ComboBoxItem item in cmbCtxMode.Items)
                {
                    var tag = item.Tag?.ToString() ?? "";
                    item.Content = LanguageHelper.Get($"Advanced_Options.ContextMode_{tag}", langCode);
                }
            }

            // 溢出模式本地化
            if (FindName("TextBlock_OverflowTriggerMode") is TextBlock tbOverflowTrigMode)
                tbOverflowTrigMode.Text = LanguageHelper.Get("Advanced_Options.OverflowTriggerMode", langCode);
            if (FindName("ComboBox_OverflowTriggerMode") is ComboBox cmbOverflowTrig)
            {
                foreach (ComboBoxItem item in cmbOverflowTrig.Items)
                {
                    var tag = item.Tag?.ToString() ?? "";
                    item.Content = LanguageHelper.Get($"Advanced_Options.OverflowTriggerMode_{tag}", langCode);
                }
            }
            if (FindName("TextBlock_ExpertMemoryContextLength") is TextBlock tbExpertCtxLen)
                tbExpertCtxLen.Text = LanguageHelper.Get("Advanced_Options.ExpertMemoryContextLength", langCode);
            if (FindName("TextBlock_OverflowMessageCountLabel") is TextBlock tbOvMsgLabel)
                tbOvMsgLabel.Text = LanguageHelper.Get("Advanced_Options.OverflowCount", langCode);
            if (FindName("TextBlock_OverflowTokenCountLabel") is TextBlock tbOvTokLabel)
                tbOvTokLabel.Text = LanguageHelper.Get("Advanced_Options.OverflowTokenCount", langCode);

            // 向量检索（Embedding）标签本地化
            if (FindName("Tab_Embedding") is TabItem tabEmbedding) tabEmbedding.Header = LanguageHelper.Get("Embedding.Tab", langCode);
            if (FindName("Label_Embedding") is Label lblEmbedding) lblEmbedding.Content = LanguageHelper.Get("Embedding.Tab", langCode);
            if (FindName("TextBlock_EmbeddingHint") is TextBlock tbEmbHint) tbEmbHint.Text = LanguageHelper.Get("Embedding.Hint", langCode);
            if (FindName("CheckBox_EmbeddingEnable") is CheckBox cbEmbEnableL) cbEmbEnableL.Content = LanguageHelper.Get("Embedding.Enable", langCode);
            if (FindName("TextBlock_EmbeddingSource") is TextBlock tbEmbSrcL) tbEmbSrcL.Text = LanguageHelper.Get("Embedding.Source", langCode);
            if (FindName("TextBlock_EmbeddingFreeHint") is TextBlock tbEmbFreeHintL) tbEmbFreeHintL.Text = LanguageHelper.Get("Embedding.FreeHint", langCode);
            if (FindName("TextBlock_EmbeddingProtocol") is TextBlock tbEmbProtoL) tbEmbProtoL.Text = LanguageHelper.Get("Embedding.Protocol", langCode);
            RefreshComboItemsByTag(FindName("ComboBox_EmbeddingSource") as ComboBox, "Embedding.Source_", langCode);
            RefreshComboItemsByTag(FindName("ComboBox_EmbeddingProtocol") as ComboBox, "Embedding.Protocol_", langCode);
            if (FindName("TextBlock_EmbeddingUrl") is TextBlock tbEmbUrlL) tbEmbUrlL.Text = LanguageHelper.Get("Embedding.Url", langCode);
            if (FindName("TextBlock_EmbeddingUrlHint") is TextBlock tbEmbUrlHintL) tbEmbUrlHintL.Text = LanguageHelper.Get("Embedding.UrlHint", langCode);
            if (FindName("TextBlock_EmbeddingApiKey") is TextBlock tbEmbKeyL) tbEmbKeyL.Text = LanguageHelper.Get("Embedding.ApiKey", langCode);
            if (FindName("TextBlock_EmbeddingModel") is TextBlock tbEmbModelL) tbEmbModelL.Text = LanguageHelper.Get("Embedding.Model", langCode);
            if (FindName("TextBlock_EmbeddingMaxBatchSize") is TextBlock tbEmbBatchL) tbEmbBatchL.Text = LanguageHelper.Get("Embedding.MaxBatchSize", langCode);
            if (FindName("TextBlock_EmbeddingMaxBackfill") is TextBlock tbEmbBackfillL) tbEmbBackfillL.Text = LanguageHelper.Get("Embedding.MaxBackfill", langCode);
            if (FindName("TextBlock_EmbeddingMaxBackfillHint") is TextBlock tbEmbBackfillHintL) tbEmbBackfillHintL.Text = LanguageHelper.Get("Embedding.MaxBackfillHint", langCode);
            if (FindName("TextBlock_EmbeddingTimeout") is TextBlock tbEmbTimeoutL) tbEmbTimeoutL.Text = LanguageHelper.Get("Embedding.Timeout", langCode);
            if (FindName("Button_ClearEmbeddingCache") is Button btnEmbClear) btnEmbClear.Content = LanguageHelper.Get("Embedding.ClearCache", langCode);
            if (FindName("TextBlock_EmbeddingClearHint") is TextBlock tbEmbClearHintL) tbEmbClearHintL.Text = LanguageHelper.Get("Embedding.ClearCacheHint", langCode);

            // 高级选项分节标题本地化
            if (FindName("TextBlock_ActionSectionTitle") is TextBlock textBlockActionSectionTitle) textBlockActionSectionTitle.Text = LanguageHelper.Get("Advanced_Options.ActionSectionTitle", langCode);
            if (FindName("TextBlock_ContextSectionTitle") is TextBlock textBlockContextSectionTitle) textBlockContextSectionTitle.Text = LanguageHelper.Get("Advanced_Options.ContextSectionTitle", langCode);

            // 记录器高级设置本地化
            if (FindName("TextBlock_RecordsAdvancedTitle") is TextBlock textBlockRecordsAdvancedTitle) textBlockRecordsAdvancedTitle.Text = LanguageHelper.Get("Advanced_Options.RecordsAdvancedTitle", langCode);
            if (FindName("TextBlock_WeightDecayTurns") is TextBlock textBlockWeightDecayTurns) textBlockWeightDecayTurns.Text = LanguageHelper.Get("Advanced_Options.WeightDecayTurns", langCode);
            if (FindName("TextBlock_MaxRecordsLimit") is TextBlock textBlockMaxRecordsLimit) textBlockMaxRecordsLimit.Text = LanguageHelper.Get("Advanced_Options.MaxRecordsLimit", langCode);

            // 更新工具管理头部区域的多语言文本
            if (FindName("TextBlock_ToolsManagement") is TextBlock textBlockToolsManagement)
                textBlockToolsManagement.Text = LanguageHelper.Get("Tools.Management", langCode);

            if (FindName("TextBlock_ToolsManagementDescription") is TextBlock textBlockToolsManagementDescription)
                textBlockToolsManagementDescription.Text = LanguageHelper.Get("Tools.ManagementDescription", langCode);

            if (FindName("TextBlock_MCPToolsConfig") is TextBlock textBlockMCPToolsConfig)
                textBlockMCPToolsConfig.Text = LanguageHelper.Get("Tools.MCPConfig", langCode);

            if (FindName("TextBlock_ToolsDescription") is TextBlock textBlockToolsDescription) textBlockToolsDescription.Text = LanguageHelper.Get("Tools.ToolsDescription", langCode);
            if (FindName("Button_AddTool") is Button buttonAddTool) buttonAddTool.Content = LanguageHelper.Get("Tools.Add", langCode);
            if (FindName("Button_DeleteTool") is Button buttonDeleteTool) buttonDeleteTool.Content = LanguageHelper.Get("Tools.Delete", langCode);
            if (FindName("DataGrid_Tools") is DataGrid dataGridTools)
            {
                if (dataGridTools.Columns.Count >= 5)
                {
                    dataGridTools.Columns[0].Header = LanguageHelper.Get("Tools.Enabled", langCode) ?? "启用";
                    dataGridTools.Columns[1].Header = LanguageHelper.Get("Tools.Name", langCode) ?? "名称";
                    dataGridTools.Columns[2].Header = LanguageHelper.Get("Tools.URL", langCode) ?? "URL";
                    dataGridTools.Columns[3].Header = LanguageHelper.Get("Tools.Description", langCode) ?? "描述";
                    dataGridTools.Columns[4].Header = LanguageHelper.Get("Tools.ApiKey", langCode) ?? "API Key";
                }
            }

            if (FindName("CheckBox_LogAutoScroll") is CheckBox checkBoxLogAutoScroll) checkBoxLogAutoScroll.Content = LanguageHelper.Get("Log.AutoScroll", langCode);
            if (FindName("TextBlock_MaxLogCount") is TextBlock textBlockMaxLogCount) textBlockMaxLogCount.Text = LanguageHelper.Get("Log.MaxLogCount", langCode);
            if (FindName("Button_CopyLog") is Button buttonCopyLog) buttonCopyLog.Content = LanguageHelper.Get("Log.Copy", langCode);
            if (FindName("Button_ClearLog") is Button buttonClearLog) buttonClearLog.Content = LanguageHelper.Get("Log.Clear", langCode);
            if (FindName("TextBlock_LogManagement") is TextBlock textBlockLogManagement) textBlockLogManagement.Text = LanguageHelper.Get("Log.Tab", langCode);
#if VPET_AVALONIA
            if (FindName("TextBox_LogSearch") is TextBox textBoxLogSearch) ToolTip.SetTip(textBoxLogSearch, LanguageHelper.Get("Log.SearchPlaceholder", langCode));
#else
            if (FindName("TextBox_LogSearch") is TextBox textBoxLogSearch) textBoxLogSearch.ToolTip = LanguageHelper.Get("Log.SearchPlaceholder", langCode);
#endif
            UpdateLogCount();

            // 更新插件管理头部区域的多语言文本
            if (FindName("TextBlock_PluginManagementCenter") is TextBlock textBlockPluginManagementCenter)
                textBlockPluginManagementCenter.Text = LanguageHelper.Get("Plugin.ManagementCenter", langCode);

            // 动态构建插件描述文本（包含超链接）
            if (FindName("TextBlock_HowToUse") is TextBlock howToUseTextBlock)
            {
#if VPET_AVALONIA
                howToUseTextBlock.Inlines!.Clear();
                howToUseTextBlock.Inlines.Add(new Run { Text = LanguageHelper.Get("Plugin.ManagementDescription", langCode) });
                howToUseTextBlock.Inlines.Add(new LineBreak());
                howToUseTextBlock.Inlines.Add(new Run { Text = LanguageHelper.Get("Plugin.NeedHelp", langCode) });
                var docsLink = new Button
                {
                    Content = LanguageHelper.Get("Plugin.PluginDocs", langCode),
                    Padding = new Thickness(2, 0),
                    Background = Brushes.Transparent,
                    Foreground = SolidColorBrush.Parse("#667EEA")
                };
                docsLink.Click += (_, _) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "https://github.com/ycxom/VPetLLM_Plugin",
                    UseShellExecute = true
                });
                howToUseTextBlock.Inlines.Add(new InlineUIContainer { Child = docsLink });
                howToUseTextBlock.Inlines.Add(new Run { Text = LanguageHelper.Get("Plugin.LearnMore", langCode) });
#else
                howToUseTextBlock.Inlines.Clear();
                howToUseTextBlock.Inlines.Add(new Run(LanguageHelper.Get("Plugin.ManagementDescription", langCode)));
                howToUseTextBlock.Inlines.Add(new LineBreak());
                howToUseTextBlock.Inlines.Add(new Run(LanguageHelper.Get("Plugin.NeedHelp", langCode)));
                var hyperlink = new Hyperlink(new Run(LanguageHelper.Get("Plugin.PluginDocs", langCode)));
                hyperlink.NavigateUri = new Uri("https://github.com/ycxom/VPetLLM_Plugin");
                hyperlink.RequestNavigate += Hyperlink_RequestNavigate;
                hyperlink.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#667EEA"));
                hyperlink.TextDecorations = null;
                howToUseTextBlock.Inlines.Add(hyperlink);
                howToUseTextBlock.Inlines.Add(new Run(LanguageHelper.Get("Plugin.LearnMore", langCode)));
#endif
            }

            if (FindName("TextBlock_RefreshButton") is TextBlock textBlockRefreshButton)
                textBlockRefreshButton.Text = LanguageHelper.Get("Plugin.Refresh", langCode);

            if (FindName("TextBlock_ImportButton") is TextBlock textBlockImportButton)
                textBlockImportButton.Text = LanguageHelper.Get("Plugin.ImportPlugin", langCode);

            if (FindName("Button_RefreshPlugins") is Button buttonRefreshPlugins) buttonRefreshPlugins.Content = LanguageHelper.Get("Plugin.Refresh", langCode);
            if (FindName("Button_ImportPlugin") is Button buttonImportPlugin) buttonImportPlugin.Content = LanguageHelper.Get("Plugin.ImportPlugin", langCode);

            // TTS 多语言支持
            if (FindName("CheckBox_TTS_IsEnabled") is CheckBox checkBoxTTSIsEnabled) checkBoxTTSIsEnabled.Content = LanguageHelper.Get("TTS.Enable", langCode);
            if (FindName("CheckBox_TTS_OnlyPlayAIResponse") is CheckBox checkBoxTTSOnlyPlayAIResponse) checkBoxTTSOnlyPlayAIResponse.Content = LanguageHelper.Get("TTS.OnlyPlayAIResponse", langCode);
            if (FindName("Label_TTS_Voice") is Label labelTTSVoice) labelTTSVoice.Content = LanguageHelper.Get("TTS.Voice", langCode);
            if (FindName("Label_TTS_Speed") is Label labelTTSSpeed) labelTTSSpeed.Content = LanguageHelper.Get("TTS.Speed", langCode);
            if (FindName("Label_TTS_Volume") is Label labelTTSVolume) labelTTSVolume.Content = LanguageHelper.Get("TTS.Volume", langCode);
            if (FindName("TextBlock_TTS_VolumeGain") is TextBlock textBlockTTSVolumeGain) textBlockTTSVolumeGain.Text = (LanguageHelper.Get("TTS.VolumeGain", langCode) ?? "音量增益") + ":";
            if (FindName("Button_TTS_Test") is Button buttonTTSTest) buttonTTSTest.Content = LanguageHelper.Get("TTS.TestTTS", langCode) ?? "测试TTS";
            if (FindName("TextBlock_TTS_Description") is TextBlock textBlockTTSDescription) textBlockTTSDescription.Text = LanguageHelper.Get("TTS.Description", langCode);

            // DIY TTS 多语言支持
            if (FindName("TextBlock_TTS_DIY_Config") is TextBlock textBlockTTSDIYConfig) textBlockTTSDIYConfig.Text = LanguageHelper.Get("TTS.DIYTTSConfig", langCode) ?? "DIY TTS 配置";
            if (FindName("TextBlock_TTS_DIY_Description") is TextBlock textBlockTTSDIYDescription) textBlockTTSDIYDescription.Text = LanguageHelper.Get("TTS.DIYTTSDescription", langCode) ?? "DIY TTS 使用 JSON 配置文件进行配置，支持强大的自定义功能。";
            if (FindName("Button_TTS_DIY_OpenConfig") is Button buttonTTSDIYOpenConfig) buttonTTSDIYOpenConfig.Content = LanguageHelper.Get("TTS.OpenConfigFolder", langCode) ?? "打开配置文件夹";
            if (FindName("TextBlock_TTS_DIY_ConfigLocation") is TextBlock textBlockTTSDIYConfigLocation) textBlockTTSDIYConfigLocation.Text = LanguageHelper.Get("TTS.ConfigFileLocation", langCode) ?? "配置文件位置: 文档\\VPetLLM\\DiyTTS\\Config.json";
            if (FindName("TextBlock_TTS_DIY_Features") is TextBlock textBlockTTSDIYFeatures) textBlockTTSDIYFeatures.Text = LanguageHelper.Get("TTS.DIYTTSFeatures", langCode) ?? "支持自定义请求头、请求体、请求方法等参数。User-Agent 将自动限制为 VPetLLM。";
            // 更新插件 DataGrid 的列标题
            if (FindName("DataGrid_Plugins") is DataGrid dataGridPlugins)
            {
                if (dataGridPlugins.Columns.Count > 0)
                    dataGridPlugins.Columns[0].Header = LanguageHelper.Get("Plugin.Enabled", langCode) ?? "启用";
                if (dataGridPlugins.Columns.Count > 1)
                    dataGridPlugins.Columns[1].Header = LanguageHelper.Get("Plugin.Status", langCode) ?? "状态";
                if (dataGridPlugins.Columns.Count > 2)
                    dataGridPlugins.Columns[2].Header = LanguageHelper.Get("Plugin.Name", langCode) ?? "插件信息";
                if (dataGridPlugins.Columns.Count > 3)
                    dataGridPlugins.Columns[3].Header = LanguageHelper.Get("Plugin.Description", langCode) ?? "描述";
                if (dataGridPlugins.Columns.Count > 4)
                    dataGridPlugins.Columns[4].Header = LanguageHelper.Get("Plugin.Action", langCode) ?? "操作";
                RefreshGridItems(dataGridPlugins);

            // 更新 Skills DataGrid 列标题
            if (FindName("DataGrid_Skills") is DataGrid dataGridSkills)
            {
                if (dataGridSkills.Columns.Count > 0)
                    dataGridSkills.Columns[0].Header = LanguageHelper.Get("Skills.Enabled", langCode) ?? "On";
                if (dataGridSkills.Columns.Count > 1)
                    dataGridSkills.Columns[1].Header = LanguageHelper.Get("Skills.Name", langCode) ?? "Name";
                if (dataGridSkills.Columns.Count > 2)
                    dataGridSkills.Columns[2].Header = LanguageHelper.Get("Skills.Description", langCode) ?? "Description";
                if (dataGridSkills.Columns.Count > 3)
                    dataGridSkills.Columns[3].Header = LanguageHelper.Get("Skills.Trigger", langCode) ?? "Trigger";
                if (dataGridSkills.Columns.Count > 4)
                    dataGridSkills.Columns[4].Header = LanguageHelper.Get("Skills.UseCount", langCode) ?? "Used";
                if (dataGridSkills.Columns.Count > 5)
                    dataGridSkills.Columns[5].Header = LanguageHelper.Get("Skills.LastUsed", langCode) ?? "Last Used";
                if (dataGridSkills.Columns.Count > 6)
                    dataGridSkills.Columns[6].Header = LanguageHelper.Get("Plugin.Action", langCode) ?? "Action";
                RefreshGridItems(dataGridSkills);
            }
            }

#if !VPET_AVALONIA
            // OpenAI 多节点 ListView 列头（GridViewColumn.Header 非依赖属性，需手动刷新）
            if (FindName("ListView_OpenAINodes") is ListView lvOpenAI && lvOpenAI.View is GridView gvOpenAI)
            {
                if (gvOpenAI.Columns.Count > 0) gvOpenAI.Columns[0].Header = LanguageHelper.Get("OpenAI.Enabled", langCode) ?? "启用";
                if (gvOpenAI.Columns.Count > 1) gvOpenAI.Columns[1].Header = LanguageHelper.Get("OpenAI.ChannelName", langCode) ?? "渠道名称";
                if (gvOpenAI.Columns.Count > 2) gvOpenAI.Columns[2].Header = LanguageHelper.Get("OpenAI.ApiKey", langCode) ?? "API 密钥";
                if (gvOpenAI.Columns.Count > 3) gvOpenAI.Columns[3].Header = LanguageHelper.Get("OpenAI.Model", langCode) ?? "模型";
                if (gvOpenAI.Columns.Count > 4) gvOpenAI.Columns[4].Header = LanguageHelper.Get("OpenAI.ApiAddress", langCode) ?? "API 地址";
            }

            // Gemini 多节点 ListView 列头
            if (FindName("ListView_GeminiNodes") is ListView lvGem && lvGem.View is GridView gvGem)
            {
                if (gvGem.Columns.Count > 0) gvGem.Columns[0].Header = LanguageHelper.Get("Gemini.Enabled", langCode) ?? "启用";
                if (gvGem.Columns.Count > 1) gvGem.Columns[1].Header = LanguageHelper.Get("Gemini.ChannelName", langCode) ?? "渠道名称";
                if (gvGem.Columns.Count > 2) gvGem.Columns[2].Header = LanguageHelper.Get("Gemini.ApiKey", langCode) ?? "API 密钥";
                if (gvGem.Columns.Count > 3) gvGem.Columns[3].Header = LanguageHelper.Get("Gemini.Model", langCode) ?? "模型";
                if (gvGem.Columns.Count > 4) gvGem.Columns[4].Header = LanguageHelper.Get("Gemini.ApiAddress", langCode) ?? "API 地址";
            }
#endif

            if (FindName("Tab_Ollama") is TabItem tabOllama) tabOllama.Header = LanguageHelper.Get("Ollama.Header", langCode);
            if (FindName("Label_OllamaUrl") is Label labelOllamaUrl) labelOllamaUrl.Content = LanguageHelper.Get("Ollama.URL", langCode);
            if (FindName("Label_OllamaModel") is Label labelOllamaModel) labelOllamaModel.Content = LanguageHelper.Get("Ollama.Model", langCode);
            if (FindName("Button_RefreshOllamaModels") is Button buttonRefreshOllamaModels) buttonRefreshOllamaModels.Content = LanguageHelper.Get("Ollama.Refresh", langCode);
            if (FindName("CheckBox_Ollama_EnableAdvanced") is CheckBox checkBoxOllamaEnableAdvanced) checkBoxOllamaEnableAdvanced.Content = LanguageHelper.Get("Ollama.EnableAdvanced", langCode);
            if (FindName("TextBlock_Ollama_Temperature") is TextBlock textBlockOllamaTemperature) textBlockOllamaTemperature.Text = LanguageHelper.Get("Ollama.Temperature", langCode);
            if (FindName("TextBlock_Ollama_MaxTokens") is TextBlock textBlockOllamaMaxTokens) textBlockOllamaMaxTokens.Text = LanguageHelper.Get("Ollama.MaxTokens", langCode);

            if (FindName("Tab_OpenAI") is TabItem tabOpenAI) tabOpenAI.Header = LanguageHelper.Get("OpenAI.Header", langCode);
            if (FindName("Label_OpenAIApiKey") is Label labelOpenAIApiKey) labelOpenAIApiKey.Content = LanguageHelper.Get("OpenAI.ApiKey", langCode);
            if (FindName("Label_OpenAIModel") is Label labelOpenAIModel) labelOpenAIModel.Content = LanguageHelper.Get("OpenAI.Model", langCode);
            if (FindName("Button_RefreshOpenAIModels") is Button buttonRefreshOpenAIModels) buttonRefreshOpenAIModels.Content = LanguageHelper.Get("OpenAI.Refresh", langCode);
            if (FindName("Label_OpenAIUrl") is Label labelOpenAIUrl) labelOpenAIUrl.Content = LanguageHelper.Get("OpenAI.ApiAddress", langCode);
            if (FindName("CheckBox_OpenAI_EnableAdvanced") is CheckBox checkBoxOpenAIEnableAdvanced) checkBoxOpenAIEnableAdvanced.Content = LanguageHelper.Get("OpenAI.EnableAdvanced", langCode);
            if (FindName("TextBlock_OpenAI_Temperature") is TextBlock textBlockOpenAITemperature) textBlockOpenAITemperature.Text = LanguageHelper.Get("OpenAI.Temperature", langCode);
            if (FindName("TextBlock_OpenAI_MaxTokens") is TextBlock textBlockOpenAIMaxTokens) textBlockOpenAIMaxTokens.Text = LanguageHelper.Get("OpenAI.MaxTokens", langCode);

            if (FindName("Tab_Gemini") is TabItem tabGemini) tabGemini.Header = LanguageHelper.Get("Gemini.Header", langCode);
            if (FindName("Tab_Free") is TabItem tabFree) tabFree.Header = LanguageHelper.Get("Free.Header", langCode);
            if (FindName("Label_GeminiApiKey") is Label labelGeminiApiKey) labelGeminiApiKey.Content = LanguageHelper.Get("Gemini.ApiKey", langCode);

            if (FindName("Label_GeminiModel") is Label labelGeminiModel) labelGeminiModel.Content = LanguageHelper.Get("Gemini.Model", langCode);

            if (FindName("Button_RefreshGeminiModels") is Button buttonRefreshGeminiModels) buttonRefreshGeminiModels.Content = LanguageHelper.Get("Gemini.Refresh", langCode);
            if (FindName("Button_RefreshFreeModels") is Button buttonRefreshFreeModels) buttonRefreshFreeModels.Content = LanguageHelper.Get("Free.Refresh", langCode);
            if (FindName("Label_GeminiUrl") is Label labelGeminiUrl) labelGeminiUrl.Content = LanguageHelper.Get("Gemini.ApiAddress", langCode);

            if (FindName("TextBlock_GeminiApiEndpointNote") is TextBlock textBlockGeminiApiEndpointNote) textBlockGeminiApiEndpointNote.Text = LanguageHelper.Get("Gemini.ApiEndpointNote", langCode);
            if (FindName("TextBlock_FreeApiEndpointNote") is TextBlock textBlockFreeApiEndpointNote) textBlockFreeApiEndpointNote.Text = LanguageHelper.Get("Free.ApiEndpointNote", langCode);
            if (FindName("CheckBox_Gemini_EnableAdvanced") is CheckBox checkBoxGeminiEnableAdvanced) checkBoxGeminiEnableAdvanced.Content = LanguageHelper.Get("Gemini.EnableAdvanced", langCode);
            if (FindName("CheckBox_Free_EnableAdvanced") is CheckBox checkBoxFreeEnableAdvanced) checkBoxFreeEnableAdvanced.Content = LanguageHelper.Get("Free.EnableAdvanced", langCode);
            if (FindName("TextBlock_Gemini_Temperature") is TextBlock textBlockGeminiTemperature) textBlockGeminiTemperature.Text = LanguageHelper.Get("Gemini.Temperature", langCode);
            if (FindName("TextBlock_Free_Temperature") is TextBlock textBlockFreeTemperature) textBlockFreeTemperature.Text = LanguageHelper.Get("Free.Temperature", langCode);
            if (FindName("TextBlock_Gemini_MaxTokens") is TextBlock textBlockGeminiMaxTokens) textBlockGeminiMaxTokens.Text = LanguageHelper.Get("Gemini.MaxTokens", langCode);
            if (FindName("TextBlock_Free_MaxTokens") is TextBlock textBlockFreeMaxTokens) textBlockFreeMaxTokens.Text = LanguageHelper.Get("Free.MaxTokens", langCode);

            // Proxy UI
            if (FindName("CheckBox_Proxy_IsEnabled") is CheckBox checkBoxProxyIsEnabled) checkBoxProxyIsEnabled.Content = LanguageHelper.Get("Proxy.EnableProxy", langCode);
            if (FindName("CheckBox_Proxy_FollowSystemProxy") is CheckBox checkBoxProxyFollowSystemProxy) checkBoxProxyFollowSystemProxy.Content = LanguageHelper.Get("Proxy.FollowSystemProxy", langCode);
            if (FindName("Label_Proxy_Protocol") is Label labelProxyProtocol) labelProxyProtocol.Content = LanguageHelper.Get("Proxy.Protocol", langCode);
            if (FindName("RadioButton_Proxy_Http") is RadioButton radioButtonProxyHttp) radioButtonProxyHttp.Content = LanguageHelper.Get("Proxy.Http", langCode);
            if (FindName("RadioButton_Proxy_Socks") is RadioButton radioButtonProxySocks) radioButtonProxySocks.Content = LanguageHelper.Get("Proxy.Socks5", langCode);
            if (FindName("Label_Proxy_Address") is Label labelProxyAddress) labelProxyAddress.Content = LanguageHelper.Get("Proxy.ProxyAddress", langCode);
            if (FindName("Label_Proxy_Scope") is Label labelProxyScope) labelProxyScope.Content = LanguageHelper.Get("Proxy.ProxyScope", langCode);
            if (FindName("CheckBox_Proxy_ForAllAPI") is CheckBox checkBoxProxyForAllAPI) checkBoxProxyForAllAPI.Content = LanguageHelper.Get("Proxy.ForAllAPI", langCode);
            if (FindName("CheckBox_Proxy_ForOllama") is CheckBox checkBoxProxyForOllama) checkBoxProxyForOllama.Content = LanguageHelper.Get("Proxy.ForOllama", langCode);
            if (FindName("CheckBox_Proxy_ForOpenAI") is CheckBox checkBoxProxyForOpenAI) checkBoxProxyForOpenAI.Content = LanguageHelper.Get("Proxy.ForOpenAI", langCode);
            if (FindName("CheckBox_Proxy_ForGemini") is CheckBox checkBoxProxyForGemini) checkBoxProxyForGemini.Content = LanguageHelper.Get("Proxy.ForGemini", langCode);
            if (FindName("CheckBox_Proxy_ForFree") is CheckBox checkBoxProxyForFree) checkBoxProxyForFree.Content = LanguageHelper.Get("Proxy.ForFree", langCode);
            if (FindName("CheckBox_Proxy_ForTTS") is CheckBox checkBoxProxyForTTS) checkBoxProxyForTTS.Content = LanguageHelper.Get("Proxy.ForTTS", langCode);
            if (FindName("CheckBox_Proxy_ForASR") is CheckBox checkBoxProxyForASR) checkBoxProxyForASR.Content = LanguageHelper.Get("Proxy.ForASR", langCode);
            if (FindName("CheckBox_Proxy_ForMcp") is CheckBox checkBoxProxyForMcp) checkBoxProxyForMcp.Content = LanguageHelper.Get("Proxy.ForMcp", langCode);
            if (FindName("CheckBox_Proxy_ForPlugin") is CheckBox checkBoxProxyForPlugin) checkBoxProxyForPlugin.Content = LanguageHelper.Get("Proxy.ForPlugin", langCode);

            // Plugin Store Proxy UI
            if (FindName("Label_PluginStore_Proxy") is Label labelPluginStoreProxy) labelPluginStoreProxy.Content = LanguageHelper.Get("PluginStore.ProxySettings", langCode);
            if (FindName("CheckBox_PluginStore_UseProxy") is CheckBox checkBoxPluginStoreUseProxy) checkBoxPluginStoreUseProxy.Content = LanguageHelper.Get("PluginStore.EnableProxy", langCode);
            if (FindName("Label_PluginStore_ProxyUrl") is Label labelPluginStoreProxyUrl) labelPluginStoreProxyUrl.Content = LanguageHelper.Get("PluginStore.ProxyUrl", langCode);
            if (FindName("TextBlock_PluginStore_ProxyUrlNote") is TextBlock textBlockPluginStoreProxyUrlNote) textBlockPluginStoreProxyUrlNote.Text = LanguageHelper.Get("PluginStore.ProxyUrlNote", langCode);

            if (FindName("TextBlock_About_LatestVersionLabel") is TextBlock latestVersionLabel)
                latestVersionLabel.Text = langCode.StartsWith("zh") ? "最新版本:" : "Latest version:";
            if (FindName("Button_About_CheckUpdate") is Button checkUpdateButton)
                checkUpdateButton.Content = langCode.StartsWith("zh") ? "检查更新" : "Check for updates";

            // TTS UI - 更新的多语言支持
            if (FindName("Label_TTS_Provider") is Label labelTTSProvider) labelTTSProvider.Content = LanguageHelper.Get("TTS.Provider", langCode);
            if (FindName("TextBlock_TTS_Volume") is TextBlock textBlockTTSVolume) textBlockTTSVolume.Text = LanguageHelper.Get("TTS.Volume", langCode);
            if (FindName("TextBlock_TTS_Speed") is TextBlock textBlockTTSSpeed) textBlockTTSSpeed.Text = LanguageHelper.Get("TTS.Speed", langCode);

            // URL TTS
            if (FindName("Label_TTS_URL_BaseUrl") is Label labelTTSURLBaseUrl) labelTTSURLBaseUrl.Content = LanguageHelper.Get("TTS.URL.BaseUrl", langCode);
            if (FindName("Label_TTS_URL_Voice") is Label labelTTSURLVoice) labelTTSURLVoice.Content = LanguageHelper.Get("TTS.URL.Voice", langCode);
            if (FindName("Label_TTS_URL_RequestMethod") is Label labelTTSURLRequestMethod) labelTTSURLRequestMethod.Content = LanguageHelper.Get("TTS.URL.RequestMethod", langCode);
            if (FindName("TextBlock_TTS_URL_Config") is TextBlock textBlockTTSURLConfig) textBlockTTSURLConfig.Text = LanguageHelper.Get("TTS.URL.Config", langCode);
            if (FindName("TextBlock_TTS_URL_Description") is TextBlock textBlockTTSURLDescription) textBlockTTSURLDescription.Text = LanguageHelper.Get("TTS.URL.Description", langCode);
            if (FindName("TextBlock_TTS_URL_Voice_Tip") is TextBlock textBlockTTSURLVoiceTip) textBlockTTSURLVoiceTip.Text = LanguageHelper.Get("TTS.URL.VoiceTip", langCode);
            if (FindName("TextBlock_TTS_OpenAI_Config") is TextBlock textBlockTTSOpenAIConfig) textBlockTTSOpenAIConfig.Text = LanguageHelper.Get("TTS.OpenAI.Config", langCode);

            // OpenAI TTS
            if (FindName("Label_TTS_OpenAI_BaseUrl") is Label labelTTSOpenAIBaseUrl) labelTTSOpenAIBaseUrl.Content = LanguageHelper.Get("TTS.OpenAI.BaseUrl", langCode);
            if (FindName("Label_TTS_OpenAI_ApiKey") is Label labelTTSOpenAIApiKey) labelTTSOpenAIApiKey.Content = LanguageHelper.Get("TTS.OpenAI.ApiKey", langCode);
            if (FindName("Label_TTS_OpenAI_Model") is Label labelTTSOpenAIModel) labelTTSOpenAIModel.Content = LanguageHelper.Get("TTS.OpenAI.Model", langCode);
            if (FindName("Label_TTS_OpenAI_Voice") is Label labelTTSOpenAIVoice) labelTTSOpenAIVoice.Content = LanguageHelper.Get("TTS.OpenAI.Voice", langCode);
            if (FindName("Label_TTS_OpenAI_Format") is Label labelTTSOpenAIFormat) labelTTSOpenAIFormat.Content = LanguageHelper.Get("TTS.OpenAI.Format", langCode);
            if (FindName("Button_TTS_OpenAI_RefreshModels") is Button buttonTTSOpenAIRefreshModels) buttonTTSOpenAIRefreshModels.Content = LanguageHelper.Get("TTS.OpenAI.RefreshModels", langCode);
            if (FindName("TextBlock_TTS_OpenAI_BaseUrl_Tip") is TextBlock textBlockTTSOpenAIBaseUrlTip) textBlockTTSOpenAIBaseUrlTip.Text = LanguageHelper.Get("TTS.OpenAI.BaseUrlTip", langCode);
            if (FindName("TextBlock_TTS_OpenAI_Description") is TextBlock textBlockTTSOpenAIDescription) textBlockTTSOpenAIDescription.Text = LanguageHelper.Get("TTS.OpenAI.Description", langCode);

            // 更新身体交互设置标题
            if (FindName("TextBlock_TouchFeedbackTitle") is TextBlock textBlockTouchFeedbackTitle)
            {
                textBlockTouchFeedbackTitle.Text = LanguageHelper.Get("TouchFeedback.Title", langCode);
            }

            // 更新 TouchFeedbackSettingsControl 的多语言
            if (FindName("TouchFeedbackSettingsContainer") is ContentControl touchFeedbackContainer)
            {
                if (touchFeedbackContainer.Content is TouchFeedbackSettingsControl touchFeedbackControl)
                {
                    // 立即刷新语言
                    touchFeedbackControl.RefreshLanguage();
                }
            }

            // 重新加载Free提供者信息（根据新语言）
            LoadFreeProviderInfo();
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CS4014", Justification = "异步刷新云端插件列表为有意的 fire-and-forget，不应阻塞UI")]
        private void Button_RefreshPlugins_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;

            // 防止重复点击
            if (button is not null && !button.IsEnabled)
                return;

            // 真正的重入闸。上面那句只挡得住「用户手点刷新按钮」；
            // 代码内部的刷新传的 sender 是窗口，button 为 null，一路畅通。
            // 刷新一次要在 UI 线程上给每个插件文件算一遍 SHA256、再整表重建 ItemsSource，
            // 批量更新时叠十几次就是肉眼可见的卡顿。
            if (_isRefreshingPluginList)
            {
                // 不能直接丢——丢了列表就停在旧状态。记一笔，等当前这次跑完补刷一次，
                // 中间来多少次请求都只补这一次。
                _pluginListRefreshQueued = true;
                Logger.Log("插件列表正在刷新中，本次请求合并到下一轮");
                return;
            }
            _isRefreshingPluginList = true;
            _pluginListRefreshQueued = false;
            var onlineRefreshStarted = false;

            StartButtonLoadingAnimation(button);

            try
            {
                var langCode = _plugin.Settings.Language;

                // 第一步：获取当前已加载的插件信息（不重新加载）
                Logger.Log($"开始刷新插件列表 - 当前本地插件数量: {_plugin.Plugins.Count}");
                Logger.Log($"RefreshPluginList: 失败的插件数量: {_plugin.FailedPlugins.Count}");
                System.Diagnostics.Debug.WriteLine($"[PluginStore] 当前插件数量: {_plugin.Plugins.Count}");
                System.Diagnostics.Debug.WriteLine($"[PluginStore] 失败的插件数量: {_plugin.FailedPlugins.Count}");

                var pluginItems = _pluginStore.BuildLocalItems(langCode);

                // 立即显示本地插件
                Dispatcher.Invoke(() =>
                {
                    var dataGrid = (DataGrid)this.FindName("DataGrid_Plugins");
                    dataGrid.ItemsSource = pluginItems.Values.ToList();
                    System.Diagnostics.Debug.WriteLine($"[PluginStore] 立即显示本地插件数量: {pluginItems.Count}");
                });

                Logger.Log($"正在连接云端插件商店进行版本对比...");

                // 第二步：异步加载在线插件（不阻塞UI）
#pragma warning disable CS4014
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var remotePlugins = await _pluginStore.FetchCatalogAsync();

                        Logger.Log($"云端插件商店连接成功，发现 {remotePlugins.Count} 个在线插件");
                        System.Diagnostics.Debug.WriteLine($"[PluginStore] 在线插件加载成功，数量: {remotePlugins.Count}");
                        var hiddenCount = PluginStoreService.MergeCatalog(pluginItems, remotePlugins, langCode);

                        // 更新UI
                        Dispatcher.Invoke(() =>
                        {
                            var dataGrid = (DataGrid)this.FindName("DataGrid_Plugins");
                            dataGrid.ItemsSource = pluginItems.Values.ToList();
                            System.Diagnostics.Debug.WriteLine($"[PluginStore] 更新后总插件数量: {pluginItems.Count}");
                        });
#pragma warning restore CS4014

                        var updatableCount = pluginItems.Values.Count(p => p.IsUpdatable);
                        Logger.Log($"插件列表刷新完成 - 总计 {pluginItems.Count} 个插件，其中 {updatableCount} 个可更新"
                                   + (hiddenCount > 0 ? $"，另有 {hiddenCount} 个未上线条目已跳过" : string.Empty));
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"无法连接云端插件商店，使用离线模式: {ex.Message}");
                        System.Diagnostics.Debug.WriteLine($"[PluginStore] 在线插件加载失败，继续使用离线模式: {ex.Message}");

                        Dispatcher.Invoke(() =>
                        {
                            // 可以在这里显示离线状态提示
                            System.Diagnostics.Debug.WriteLine("[PluginStore] 当前为离线模式，仅显示本地插件");
                        });
                    }
                    finally
                    {
                        // 联网比对跑完（成功或失败）才算这次刷新真的结束，此时才放行下一次。
                        Dispatcher.Invoke(() => ReleasePluginListRefreshGate());
                    }
                });
                onlineRefreshStarted = true;
            }
            catch (Exception ex)
            {
#if VPET_AVALONIA
                _plugin.Host.ShowMessage(ErrorMessageHelper.GetLocalizedError("RefreshPlugins.Fail", _plugin.Settings.Language, "刷新插件列表失败", ex),
                    ErrorMessageHelper.GetLocalizedTitle("Error", _plugin.Settings.Language, "错误"));
#else
                MessageBox.Show(ErrorMessageHelper.GetLocalizedError("RefreshPlugins.Fail", _plugin.Settings.Language, "刷新插件列表失败", ex),
                    ErrorMessageHelper.GetLocalizedTitle("Error", _plugin.Settings.Language, "错误"), MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            }
            finally
            {
                // 联网那段没起来（本地部分就抛了），闸得在这里放，否则永远卡住不再刷新。
                if (!onlineRefreshStarted) ReleasePluginListRefreshGate();
                StopButtonLoadingAnimation(button);
            }
        }

        /// <summary>
        /// 放开刷新闸。如果这期间有请求被合并掉了，就在这里补跑一次（只补一次）。
        /// 必须在 UI 线程上调用。
        /// </summary>
        private void ReleasePluginListRefreshGate()
        {
            _isRefreshingPluginList = false;

            if (!_pluginListRefreshQueued) return;
            _pluginListRefreshQueued = false;

            // 用 Background 优先级排队，别在当前这轮回调里直接递归回去。
            Dispatcher.InvokeAsync(new Action(() => Button_RefreshPlugins_Click(this, new RoutedEventArgs())),
                DispatcherPriority.Background);
        }

        private async void Button_PluginAction_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.DataContext is not UnifiedPluginItem plugin)
                return;

            var langCode = _plugin.Settings.Language;
            string action = plugin.ActionText;

            Func<Task<PluginOperationResult>>? operation = null;
            if (action == LanguageHelper.Get("Plugin.Delete", langCode))
                operation = () => HandleDeletePlugin(plugin);
            else if (action == LanguageHelper.Get("Plugin.UnloadPlugin", langCode))
                operation = () => _pluginStore.UninstallAsync(plugin);
            else if (action == LanguageHelper.Get("PluginStore.Install", langCode) || action == LanguageHelper.Get("Plugin.Update", langCode))
                operation = () => HandleInstallOrUpdatePlugin(plugin);

            if (operation is null) return;

            await RunPluginOperationAsync(button, plugin, operation);
        }

        private async void Button_UninstallPlugin_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.DataContext is not UnifiedPluginItem plugin)
                return;

            await RunPluginOperationAsync(button, plugin, () => _pluginStore.UninstallAsync(plugin));
        }

        /// <summary>
        /// 所有插件操作按钮的统一入口：按下就转圈，操作本身丢进串行队列。
        /// 连点 N 个按钮 = N 颗按钮同时转圈 + 后台一条一条跑，不再是 N 条流水线互相踩。
        /// 返回的 Task 只等「自己这一条」，所以每颗按钮转圈的时长仍然对得上它自己的操作。
        /// </summary>
        private async Task RunPluginOperationAsync(Button button, UnifiedPluginItem plugin, Func<Task<PluginOperationResult>> operation)
        {
            var queue = _pluginOpQueue;
            var displayName = plugin.Name ?? plugin.OriginalName ?? plugin.Id ?? "?";

            StartButtonLoadingAnimation(button);
            try
            {
                if (queue is null)
                {
                    // 理论上到不了这里（构造函数就建好了），留个直跑的兜底，别静默什么都不做。
                    await operation();
                    return;
                }

                await queue.EnqueueAsync(displayName, operation);
            }
            finally
            {
                StopButtonLoadingAnimation(button);
            }
        }

        /// <summary>
        /// 一个批次（用户这一串连点）全部跑完后调一次：统一刷新列表 + 汇总成一个提示框。
        /// 以前是每个插件跑完各弹一个框，5 个插件就是 5 个模态框摞在一起——
        /// MessageBox 在 UI 线程上开的是嵌套消息循环，后面的续体又在这个循环里接着弹，
        /// 表现出来就是窗口点不动、像卡死了。
        /// </summary>
        private async Task OnPluginBatchCompletedAsync(PluginBatchReport report)
        {
            // 整批只刷这一次列表（每刷一次都要给所有插件文件算 SHA256，很贵）。
            RefreshPluginList();

            // 面板页是窗口打开时按"当时已加载且启用"的插件建的。之后装上/启用/卸载/禁用，
            // 插件集合变了，这页却不会跟着变——Engram 这类只有内嵌面板的插件，
            // 装好后在这页里找不到，用户就没有别的入口能进它的设置。
            PopulatePluginPanels();

            // 让上面那次刷新先把本地部分渲染出来，再弹汇总框；
            // 否则模态框一开，用户看到的还是刷新前的旧状态。
            await Task.Delay(150);

            ShowPluginBatchSummary(report);
        }

        /// <summary>把整批结果压成一个提示框。</summary>
        private void ShowPluginBatchSummary(PluginBatchReport report)
        {
            if (report.Total == 0) return;

            var lang = _plugin.Settings.Language;

            // 只有一个插件且成功：保持老文案，用户看到的和以前一模一样。
            if (report.Total == 1 && report.AllSucceeded)
            {
#if VPET_AVALONIA
                _plugin.Host.ShowMessage(
                    ErrorMessageHelper.GetLocalizedMessage("InstallPlugin.Success", lang, "插件安装/更新成功！"),
                    ErrorMessageHelper.GetLocalizedTitle("Success", lang, "成功"));
#else
                MessageBox.Show(
                    ErrorMessageHelper.GetLocalizedMessage("InstallPlugin.Success", lang, "插件安装/更新成功！"),
                    ErrorMessageHelper.GetLocalizedTitle("Success", lang, "成功"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
#endif
                return;
            }

            // 只有一个插件且失败：同样保持老文案（原来就是一个失败框）。
            if (report.Total == 1 && report.Failed.Count == 1)
            {
                var only = report.Failed[0];
#if VPET_AVALONIA
                _plugin.Host.ShowMessage(
                    $"{ErrorMessageHelper.GetLocalizedMessage("InstallPlugin.Fail", lang, "安装插件失败")}\n{only.Name}: {only.Reason}",
                    ErrorMessageHelper.GetLocalizedTitle("Error", lang, "错误"));
#else
                MessageBox.Show(
                    $"{ErrorMessageHelper.GetLocalizedMessage("InstallPlugin.Fail", lang, "安装插件失败")}\n{only.Name}: {only.Reason}",
                    ErrorMessageHelper.GetLocalizedTitle("Error", lang, "错误"),
                    MessageBoxButton.OK, MessageBoxImage.Error);
#endif
                return;
            }

            var okLabel = ErrorMessageHelper.GetLocalizedMessage("PluginBatch.Succeeded", lang, "成功");
            var failLabel = ErrorMessageHelper.GetLocalizedMessage("PluginBatch.Failed", lang, "失败");
            var header = ErrorMessageHelper.GetLocalizedMessage("PluginBatch.Header", lang, "本次共处理 {0} 个插件");

            var sb = new global::System.Text.StringBuilder();
            sb.AppendLine(string.Format(header, report.Total));
            sb.AppendLine();
            sb.AppendLine($"{okLabel}: {report.Succeeded.Count}");
            foreach (var name in report.Succeeded)
                sb.AppendLine($"  · {name}");

            if (report.Failed.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"{failLabel}: {report.Failed.Count}");
                foreach (var f in report.Failed)
                    sb.AppendLine($"  · {f.Name}: {f.Reason}");
            }

#if VPET_AVALONIA
            _plugin.Host.ShowMessage(
                sb.ToString().TrimEnd(),
                report.AllSucceeded
                    ? ErrorMessageHelper.GetLocalizedTitle("Success", lang, "成功")
                    : ErrorMessageHelper.GetLocalizedTitle("Error", lang, "错误"));
#else
            MessageBox.Show(
                sb.ToString().TrimEnd(),
                report.AllSucceeded
                    ? ErrorMessageHelper.GetLocalizedTitle("Success", lang, "成功")
                    : ErrorMessageHelper.GetLocalizedTitle("Error", lang, "错误"),
                MessageBoxButton.OK,
                report.AllSucceeded ? MessageBoxImage.Information : MessageBoxImage.Warning);
#endif
        }

        /// <summary>
        /// 删除一个加载失败的插件文件。同样只做事、不弹框、不刷列表。
        /// </summary>
        private async Task<PluginOperationResult> HandleDeletePlugin(UnifiedPluginItem plugin)
        {
            string pluginFilePath = plugin.FailedPlugin.FilePath;
            bool deleted = await _plugin.DeletePluginFile(pluginFilePath);

            // 如果删除成功，立即从失败插件列表中移除
            if (deleted && plugin.FailedPlugin is not null)
            {
                _plugin.FailedPlugins.Remove(plugin.FailedPlugin);
                Logger.Log($"Removed failed plugin from memory: {plugin.FailedPlugin.Name}");
            }

            if (!deleted)
            {
                return PluginOperationResult.Fail(
                    ErrorMessageHelper.GetLocalizedMessage("Uninstall.DeleteFail", _plugin.Settings.Language, $"无法删除插件文件: {Path.GetFileName(pluginFilePath)}"));
            }

            return PluginOperationResult.Ok();
        }

        /// <summary>
        /// 下载并安装/更新一个插件。只做事，成败以返回值报给队列，
        /// 由批次结束时统一刷新列表 + 统一弹一个汇总框。
        /// 唯一保留的模态框是「哈希不匹配、要不要强装」——那是安全确认，必须当场问，
        /// 而队列保证了同一时刻最多只有这一个框。
        /// </summary>
        private Task<PluginOperationResult> HandleInstallOrUpdatePlugin(UnifiedPluginItem plugin)
#if VPET_AVALONIA
            => _pluginStore.InstallOrUpdateWithConfirmationAsync(plugin, message =>
                Dispatcher.InvokeAsync(() => NativeSettingsConfirm.ShowAsync(this, message, "文件校验失败")));
#else
            => _pluginStore.InstallOrUpdateAsync(plugin, message =>
                MessageBox.Show(message, "文件校验失败", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes);
#endif

        private async void Button_PluginSetting_Click(object sender, RoutedEventArgs e)
        {
            if (((Button)sender).DataContext is not UnifiedPluginItem plugin) return;

            // 只有内嵌面板、没声明 action(setting) 的插件（Engram、RemoteChat…）：
            // 它的界面在「插件面板」页里，这里直接把用户带过去。
            if (!plugin.CanRunSettingAction)
            {
                ShowPluginPanel(plugin);
                return;
            }

            var failure = await _pluginStore.RunSettingActionAsync(plugin);
            if (failure is not null)
#if VPET_AVALONIA
                _plugin.Host.ShowMessage(failure, LanguageHelper.Get("Error", _plugin.Settings.Language, "错误"));
#else
                MessageBox.Show(failure, LanguageHelper.Get("Error", _plugin.Settings.Language, "错误"), MessageBoxButton.OK, MessageBoxImage.Warning);
#endif
        }

        /// <summary>切到「插件面板」页，并选中该插件的子页。</summary>
        private void ShowPluginPanel(UnifiedPluginItem plugin)
        {
            // 插件集合可能刚变过（启用、安装），先重建再找，免得选中的还是上一轮的旧面板
            PopulatePluginPanels();
            Tabs_Settings.SelectedItem = Tab_PluginPanels;
            // 子页的 Header 是 TabTitle（"Engram"），和插件 Name（"engram_memory"）不一定一样，
            // 所以按插件对象引用找，而不是按标题文字。
            if (plugin.LocalPlugin is IPluginTab tabPlugin)
            {
                var tabPlugins = PluginManager.Plugins.Where(p => p.Enabled).OfType<IPluginTab>().ToList();
                var target = tabPlugins.IndexOf(tabPlugin);
                if (target >= 0)
                    PluginPanelTabs.SelectedIndex = target;
            }
        }

        /// <summary>
        /// 更新 VPet TTS 插件状态 UI
        /// 当检测到 VPet.Plugin.VPetTTS 插件已启用时，显示警告（软禁用，不修改用户设置）
        /// </summary>
        private void UpdateTTSPluginStatusUI()
        {
            try
            {
                // 使用 TTSPluginDetector 检测所有其他 TTS 插件
                var result = TTSPluginDetector.DetectAllOtherTTSPluginsWithCache(_plugin.MW, TTSDetectCacheBatch);

                // 通过 RefreshTTSPluginStatus 更新 UI（使用 TextBlock_TTS_PluginStatus）
                RefreshTTSPluginStatus(result.HasOtherEnabledTTSPlugin, result.EnabledPluginNames);

                // 软禁用：只显示警告，不修改用户的 TTS 设置
                // TTS 会在运行时通过 TTSService 的检测委托自动跳过
                // 用户的设置保持不变，方便在禁用其他 TTS 插件后立即恢复

                Logger.Log($"TTS 插件状态 UI 已更新: 插件检测到 = {result.HasOtherEnabledTTSPlugin} (软禁用模式，不修改设置)");
            }
            catch (Exception ex)
            {
                Logger.Log($"更新 TTS 插件状态 UI 时发生错误: {ex.Message}");
            }
        }

        private void ComboBox_TTS_Provider_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            try
            {
                if (sender is ComboBox comboBox && comboBox.SelectedItem is ComboBoxItem selectedItem)
                {
                    var provider = selectedItem.Tag?.ToString();
                    System.Diagnostics.Debug.WriteLine($"[TTS Provider] 切换到提供商: {provider}");

                    var serviceUnavailableTextBlock = this.FindName("TextBlock_TTS_ServiceUnavailable") as TextBlock;
                    if (serviceUnavailableTextBlock is not null)
                        SetControlVisibility(serviceUnavailableTextBlock, false);

                    // 先隐藏所有面板
                    var urlPanel = FindName("Panel_TTS_URL") as StackPanel;
                    var openAIPanel = FindName("Panel_TTS_OpenAI") as StackPanel;
                    var diyPanel = FindName("Panel_TTS_DIY") as StackPanel;
                    var gptSoVITSPanel = FindName("Panel_TTS_GPTSoVITS") as StackPanel;
                    var freePanel = FindName("Panel_TTS_Free") as StackPanel;

                    if (urlPanel is not null) SetControlVisibility(urlPanel, false);
                    if (openAIPanel is not null) SetControlVisibility(openAIPanel, false);
                    if (diyPanel is not null) SetControlVisibility(diyPanel, false);
                    if (gptSoVITSPanel is not null) SetControlVisibility(gptSoVITSPanel, false);
                    if (freePanel is not null) SetControlVisibility(freePanel, false);

                    // 显示对应的面板
                    switch (provider)
                    {
                        case "URL":
                            if (urlPanel is not null)
                            {
                                SetControlVisibility(urlPanel, true);
                                System.Diagnostics.Debug.WriteLine("[TTS Provider] 显示URL面板");
                            }
                            break;
                        case "OpenAI":
                            if (openAIPanel is not null)
                            {
                                SetControlVisibility(openAIPanel, true);
                                System.Diagnostics.Debug.WriteLine("[TTS Provider] 显示OpenAI面板");
                            }
                            break;
                        case "DIY":
                            if (diyPanel is not null)
                            {
                                SetControlVisibility(diyPanel, true);
                                System.Diagnostics.Debug.WriteLine("[TTS Provider] 显示DIY面板");
                            }
                            else
                            {
                                System.Diagnostics.Debug.WriteLine("[TTS Provider] 错误: 找不到DIY面板!");
                            }
                            break;
                        case "GPT-SoVITS":
                            if (gptSoVITSPanel is not null)
                            {
                                SetControlVisibility(gptSoVITSPanel, true);
                                System.Diagnostics.Debug.WriteLine("[TTS Provider] 显示GPT-SoVITS面板");
                            }
                            else
                            {
                                System.Diagnostics.Debug.WriteLine("[TTS Provider] 错误: 找不到GPT-SoVITS面板!");
                            }
                            break;
                        case "Free":
                            if (freePanel is not null)
                            {
                                SetControlVisibility(freePanel, true);
                                System.Diagnostics.Debug.WriteLine("[TTS Provider] 显示Free面板");
                            }
                            else
                            {
                                System.Diagnostics.Debug.WriteLine("[TTS Provider] 错误: 找不到Free面板!");
                            }
                            break;
                        default:
                            System.Diagnostics.Debug.WriteLine($"[TTS Provider] 未知提供商: {provider}");
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[TTS Provider] 面板切换异常: {ex.Message}");
            }

            // 调用原有的保存逻辑
            ScheduleSecretSave();
        }

        // DIY TTS 配置加载
        private void LoadDIYTTSSettings()
        {
            var diySettings = _plugin.Settings.TTS.DIY;

            // 加载请求方法
            var methodComboBox = FindName("ComboBox_TTS_DIY_Method") as ComboBox;
            if (methodComboBox is not null)
            {
                foreach (ComboBoxItem item in methodComboBox.Items)
                {
                    if (item.Content.ToString() == diySettings.Method)
                    {
                        methodComboBox.SelectedItem = item;
                        break;
                    }
                }
            }

            // 加载 URL
            var urlTextBox = FindName("TextBox_TTS_DIY_BaseUrl") as TextBox;
            if (urlTextBox is not null)
            {
                urlTextBox.Text = diySettings.BaseUrl;
            }

            // 加载 Content-Type
            var contentTypeTextBox = FindName("TextBox_TTS_DIY_ContentType") as TextBox;
            if (contentTypeTextBox is not null)
            {
                contentTypeTextBox.Text = diySettings.ContentType;
            }

            // 加载请求头
            var headersDataGrid = FindName("DataGrid_TTS_DIY_Headers") as DataGrid;
            if (headersDataGrid is not null)
            {
                headersDataGrid.ItemsSource = new System.Collections.ObjectModel.ObservableCollection<Setting.CustomHeader>(
                    diySettings.CustomHeaders ?? new List<Setting.CustomHeader>()
                );
            }

            // 加载请求体
            var bodyTextBox = FindName("TextBox_TTS_DIY_RequestBody") as TextBox;
            if (bodyTextBox is not null)
            {
                bodyTextBox.Text = diySettings.RequestBody;
            }

            // 加载响应格式
            var formatComboBox = FindName("ComboBox_TTS_DIY_ResponseFormat") as ComboBox;
            if (formatComboBox is not null)
            {
                foreach (ComboBoxItem item in formatComboBox.Items)
                {
                    if (item.Content.ToString() == diySettings.ResponseFormat)
                    {
                        formatComboBox.SelectedItem = item;
                        break;
                    }
                }
            }
        }

        // DIY TTS 配置保存
        private void SaveDIYTTSSettings()
        {
            var diySettings = _plugin.Settings.TTS.DIY;

            // 保存请求方法
            var methodComboBox = FindName("ComboBox_TTS_DIY_Method") as ComboBox;
            if (methodComboBox?.SelectedItem is ComboBoxItem methodItem)
            {
                diySettings.Method = methodItem.Content.ToString();
            }

            // 保存 URL
            var urlTextBox = FindName("TextBox_TTS_DIY_BaseUrl") as TextBox;
            if (urlTextBox is not null)
            {
                diySettings.BaseUrl = urlTextBox.Text;
            }

            // 保存 Content-Type
            var contentTypeTextBox = FindName("TextBox_TTS_DIY_ContentType") as TextBox;
            if (contentTypeTextBox is not null)
            {
                diySettings.ContentType = contentTypeTextBox.Text;
            }

            // 保存请求头
            var headersDataGrid = FindName("DataGrid_TTS_DIY_Headers") as DataGrid;
            if (headersDataGrid?.ItemsSource is System.Collections.ObjectModel.ObservableCollection<Setting.CustomHeader> headers)
            {
                diySettings.CustomHeaders = headers.ToList();
            }

            // 保存请求体
            var bodyTextBox = FindName("TextBox_TTS_DIY_RequestBody") as TextBox;
            if (bodyTextBox is not null)
            {
                diySettings.RequestBody = bodyTextBox.Text;
            }

            // 保存响应格式
            var formatComboBox = FindName("ComboBox_TTS_DIY_ResponseFormat") as ComboBox;
            if (formatComboBox?.SelectedItem is ComboBoxItem formatItem)
            {
                diySettings.ResponseFormat = formatItem.Content.ToString();
            }
        }

        // 添加请求头
        private void Button_TTS_DIY_AddHeader_Click(object sender, RoutedEventArgs e)
        {
            var headersDataGrid = FindName("DataGrid_TTS_DIY_Headers") as DataGrid;
            if (headersDataGrid?.ItemsSource is System.Collections.ObjectModel.ObservableCollection<Setting.CustomHeader> headers)
            {
                headers.Add(new Setting.CustomHeader
                {
                    Key = "Authorization",
                    Value = "Bearer YOUR_API_KEY",
                    IsEnabled = true
                });
            }
        }

        // 删除请求头
        private void Button_TTS_DIY_DeleteHeader_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var header = button?.DataContext as Setting.CustomHeader;

            var headersDataGrid = FindName("DataGrid_TTS_DIY_Headers") as DataGrid;
            if (headersDataGrid?.ItemsSource is System.Collections.ObjectModel.ObservableCollection<Setting.CustomHeader> headers && header is not null)
            {
                headers.Remove(header);
            }
        }

        // 测试 DIY TTS
        private async void Button_TTS_DIY_Test_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            StartButtonLoadingAnimation(button);

            try
            {
                // 临时保存当前 DIY TTS 配置
                SaveDIYTTSSettings();

                // 重新创建TTS服务实例以使用最新设置
                _ttsService?.Dispose();
                _ttsService = new UtilsTTSService(_plugin.Settings.TTS, _plugin.Settings.Proxy);

                if (_ttsService is not null)
                {
                    var success = await _ttsService.TestTTSAsync();
                    var langCode = _plugin.Settings.Language;
                    if (success)
                    {
#if VPET_AVALONIA
                        _plugin.Host.ShowMessage(LanguageHelper.Get("TTS.DIY.TestSuccess", langCode) ?? "DIY TTS 测试成功！音频已播放。",
                            LanguageHelper.Get("Success", langCode) ?? "成功");
#else
                        MessageBox.Show(LanguageHelper.Get("TTS.DIY.TestSuccess", langCode) ?? "DIY TTS 测试成功！音频已播放。",
                            LanguageHelper.Get("Success", langCode) ?? "成功", MessageBoxButton.OK, MessageBoxImage.Information);
#endif
                    }
                    else
                    {
#if VPET_AVALONIA
                        _plugin.Host.ShowMessage(LanguageHelper.Get("TTS.DIY.TestFail", langCode) ?? "DIY TTS 测试失败，请检查配置和网络连接。",
                            LanguageHelper.Get("Fail", langCode) ?? "失败");
#else
                        MessageBox.Show(LanguageHelper.Get("TTS.DIY.TestFail", langCode) ?? "DIY TTS 测试失败，请检查配置和网络连接。",
                            LanguageHelper.Get("Fail", langCode) ?? "失败", MessageBoxButton.OK, MessageBoxImage.Warning);
#endif
                    }
                }
            }
            catch (Exception ex)
            {
                var langCode = _plugin.Settings.Language;
#if VPET_AVALONIA
                _plugin.Host.ShowMessage($"{LanguageHelper.Get("Error", langCode) ?? "错误"}: {ex.Message}",
                    LanguageHelper.Get("Error", langCode) ?? "错误");
#else
                MessageBox.Show($"{LanguageHelper.Get("Error", langCode) ?? "错误"}: {ex.Message}",
                    LanguageHelper.Get("Error", langCode) ?? "错误", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            }
            finally
            {
                StopButtonLoadingAnimation(button);
            }
        }

        private async void Button_TTS_Test_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            StartButtonLoadingAnimation(button);

            try
            {
                SaveSettings();

                _ttsService?.Dispose();
                _ttsService = new UtilsTTSService(_plugin.Settings.TTS, _plugin.Settings.Proxy);

                if (_ttsService is not null)
                {
                    var success = await _ttsService.TestTTSAsync();
                    if (success)
                    {
                        UpdateTTSServiceUnavailableUI(false);
#if VPET_AVALONIA
                        _plugin.Host.ShowMessage(ErrorMessageHelper.GetLocalizedMessage("TTS.TestSuccess", _plugin.Settings.Language, "TTS测试成功！"),
                            ErrorMessageHelper.GetLocalizedTitle("Success", _plugin.Settings.Language, "成功"));
#else
                        MessageBox.Show(ErrorMessageHelper.GetLocalizedMessage("TTS.TestSuccess", _plugin.Settings.Language, "TTS测试成功！"),
                            ErrorMessageHelper.GetLocalizedTitle("Success", _plugin.Settings.Language, "成功"), MessageBoxButton.OK, MessageBoxImage.Information);
#endif
                    }
                    else
                    {
                        UpdateTTSServiceUnavailableUI(true);
#if VPET_AVALONIA
                        _plugin.Host.ShowMessage(ErrorMessageHelper.GetLocalizedMessage("TTS.TestFail", _plugin.Settings.Language, "TTS测试失败，请检查设置。"),
                            ErrorMessageHelper.GetLocalizedTitle("Error", _plugin.Settings.Language, "错误"));
#else
                        MessageBox.Show(ErrorMessageHelper.GetLocalizedMessage("TTS.TestFail", _plugin.Settings.Language, "TTS测试失败，请检查设置。"),
                            ErrorMessageHelper.GetLocalizedTitle("Error", _plugin.Settings.Language, "错误"), MessageBoxButton.OK, MessageBoxImage.Error);
#endif
                    }
                }
            }
            catch (Exception ex)
            {
                UpdateTTSServiceUnavailableUI(true);
#if VPET_AVALONIA
                _plugin.Host.ShowMessage(ErrorMessageHelper.GetLocalizedError("TTS.TestError", _plugin.Settings.Language, "TTS测试出错", ex),
                    ErrorMessageHelper.GetLocalizedTitle("Error", _plugin.Settings.Language, "错误"));
#else
                MessageBox.Show(ErrorMessageHelper.GetLocalizedError("TTS.TestError", _plugin.Settings.Language, "TTS测试出错", ex),
                    ErrorMessageHelper.GetLocalizedTitle("Error", _plugin.Settings.Language, "错误"), MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            }
            finally
            {
                StopButtonLoadingAnimation(button);
            }
        }

        private void UpdateTTSServiceUnavailableUI(bool isUnavailable)
        {
            try
            {
                var textBlock = this.FindName("TextBlock_TTS_ServiceUnavailable") as TextBlock;
                if (textBlock is null) return;

                if (isUnavailable)
                {
                    var isFreeProvider = _plugin.Settings.TTS?.Provider == "Free";
                    if (isFreeProvider)
                    {
                        textBlock.Text = ErrorMessageHelper.GetLocalizedMessage("TTS.ServiceUnavailableFree", _plugin.Settings.Language, "服务不可用，请检查网络是否正常，可能在维护中");
                    }
                    else
                    {
                        textBlock.Text = ErrorMessageHelper.GetLocalizedMessage("TTS.ServiceUnavailable", _plugin.Settings.Language, "服务不可用，请检查网络是否正常");
                    }
                    SetControlVisibility(textBlock, true);
                }
                else
                {
                    SetControlVisibility(textBlock, false);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"UpdateTTSServiceUnavailableUI: 更新TTS服务状态UI失败: {ex.Message}");
            }
        }

        private void OnTTSServiceAvailabilityChanged(object? sender, bool isUnavailable)
        {
            try
            {
                Dispatcher.InvokeAsync(new Action(() =>
                {
                    UpdateTTSServiceUnavailableUI(isUnavailable);
                }));
            }
            catch (Exception ex)
            {
                Logger.Log($"OnTTSServiceAvailabilityChanged: 处理TTS可用性变化事件失败: {ex.Message}");
            }
        }

        private async void Button_TTS_OpenAI_RefreshModels_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            StartButtonLoadingAnimation(button);

            try
            {
                var apiKey = ((TextBox)this.FindName("TextBox_TTS_OpenAI_ApiKey")).Text;
                var baseUrl = ((TextBox)this.FindName("TextBox_TTS_OpenAI_BaseUrl")).Text;

                if (string.IsNullOrEmpty(apiKey))
                {
#if VPET_AVALONIA
                    _plugin.Host.ShowMessage(ErrorMessageHelper.GetLocalizedMessage("TTS.ApiKeyRequired", _plugin.Settings.Language, "请先输入API Key"),
                        ErrorMessageHelper.GetLocalizedTitle("Warning", _plugin.Settings.Language, "警告"));
#else
                    MessageBox.Show(ErrorMessageHelper.GetLocalizedMessage("TTS.ApiKeyRequired", _plugin.Settings.Language, "请先输入API Key"),
                        ErrorMessageHelper.GetLocalizedTitle("Warning", _plugin.Settings.Language, "警告"), MessageBoxButton.OK, MessageBoxImage.Warning);
#endif
                    return;
                }

                // 与 TTSCoreBase 一致：仅在 TTS 代理启用时走代理，否则禁用系统代理
                var ttsHandler = new HttpClientHandler { UseProxy = false, Proxy = null };
                var ttsProxySettings = _plugin?.Settings?.Proxy;
                if (ttsProxySettings?.IsEnabled == true && (ttsProxySettings.ForAllAPI || ttsProxySettings.ForTTS))
                {
                    if (ttsProxySettings.FollowSystemProxy)
                    {
                        ttsHandler.Proxy = WebRequest.GetSystemWebProxy();
                    }
                    else
                    {
                        var protocol = ttsProxySettings.Protocol?.ToLower() == "socks" ? "socks5" : "http";
                        ttsHandler.Proxy = new WebProxy(new Uri($"{protocol}://{ttsProxySettings.Address}"));
                    }
                    ttsHandler.UseProxy = true;
                }

                using (var client = new HttpClient(ttsHandler))
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {apiKey}");

                    // 从TTS URL推导模型API URL
                    var modelUrl = baseUrl.Replace("/v1/tts", "/model").Replace("/tts", "/model");
                    var response = await client.GetAsync(modelUrl);
                    if (response.IsSuccessStatusCode)
                    {
                        var json = await response.Content.ReadAsStringAsync();
                        var modelsResponse = JsonConvert.DeserializeObject<JObject>(json);
                        var items = modelsResponse["items"] as JArray;

                        var comboBox = (ComboBox)this.FindName("ComboBox_TTS_OpenAI_Model");
                        var currentValue = comboBox.Text;

                        comboBox.Items.Clear();

                        if (items is not null)
                        {
                            foreach (var item in items)
                            {
                                var modelId = item["_id"]?.ToString();
                                var title = item["title"]?.ToString();
                                var type = item["type"]?.ToString();

                                if (!string.IsNullOrEmpty(modelId) && type == "tts")
                                {
                                    var displayName = !string.IsNullOrEmpty(title) ? $"{title} ({modelId})" : modelId;
                                    var comboBoxItem = new ComboBoxItem
                                    {
                                        Content = displayName,
                                        Tag = modelId
                                    };
                                    comboBox.Items.Add(comboBoxItem);
                                }
                            }
                        }

                        // 恢复之前选择的值
                        comboBox.Text = currentValue;

#if VPET_AVALONIA
                        _plugin.Host.ShowMessage(ErrorMessageHelper.GetLocalizedMessage("TTS.ModelsRefreshed", _plugin.Settings.Language, "模型列表已刷新"),
                            ErrorMessageHelper.GetLocalizedTitle("Success", _plugin.Settings.Language, "成功"));
#else
                        MessageBox.Show(ErrorMessageHelper.GetLocalizedMessage("TTS.ModelsRefreshed", _plugin.Settings.Language, "模型列表已刷新"),
                            ErrorMessageHelper.GetLocalizedTitle("Success", _plugin.Settings.Language, "成功"), MessageBoxButton.OK, MessageBoxImage.Information);
#endif
                    }
                    else
                    {
#if VPET_AVALONIA
                        _plugin.Host.ShowMessage(ErrorMessageHelper.GetLocalizedMessage("TTS.RefreshModelsFail", _plugin.Settings.Language, "获取模型列表失败，请检查API Key和网络连接。"),
                            ErrorMessageHelper.GetLocalizedTitle("Error", _plugin.Settings.Language, "错误"));
#else
                        MessageBox.Show(ErrorMessageHelper.GetLocalizedMessage("TTS.RefreshModelsFail", _plugin.Settings.Language, "获取模型列表失败，请检查API Key和网络连接。"),
                            ErrorMessageHelper.GetLocalizedTitle("Error", _plugin.Settings.Language, "错误"), MessageBoxButton.OK, MessageBoxImage.Error);
#endif
                    }
                }
            }
            catch (Exception ex)
            {
#if VPET_AVALONIA
                _plugin.Host.ShowMessage(ErrorMessageHelper.GetLocalizedError("TTS.RefreshModelsError", _plugin.Settings.Language, "获取模型列表出错", ex),
                    ErrorMessageHelper.GetLocalizedTitle("Error", _plugin.Settings.Language, "错误"));
#else
                MessageBox.Show(ErrorMessageHelper.GetLocalizedError("TTS.RefreshModelsError", _plugin.Settings.Language, "获取模型列表出错", ex),
                    ErrorMessageHelper.GetLocalizedTitle("Error", _plugin.Settings.Language, "错误"), MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            }
            finally
            {
                StopButtonLoadingAnimation(button);
            }
        }

        private void MarkUnsavedChanges()
        {
            // 标记变更后立即保存
            ScheduleAutoSave(true);
        }

        private void ComboBox_ASR_Provider_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateASRProviderPanel();
        }

        private void UpdateASRProviderPanel()
        {
            try
            {
                var comboBox = FindName("ComboBox_ASR_Provider") as ComboBox;
                if (comboBox?.SelectedItem is ComboBoxItem selectedItem)
                {
                    var provider = selectedItem.Tag?.ToString();
                    System.Diagnostics.Debug.WriteLine($"[ASR Provider] 切换到提供商: {provider}");

                    // 先隐藏所有面板
                    var openAIPanel = FindName("Panel_ASR_OpenAI") as StackPanel;
                    var sonioxPanel = FindName("Panel_ASR_Soniox") as StackPanel;
                    var freePanel = FindName("Panel_ASR_Free") as StackPanel;

                    if (openAIPanel is not null) SetControlVisibility(openAIPanel, false);
                    if (sonioxPanel is not null) SetControlVisibility(sonioxPanel, false);
                    if (freePanel is not null) SetControlVisibility(freePanel, false);

                    // 显示对应的面板
                    switch (provider)
                    {
                        case "OpenAI":
                            if (openAIPanel is not null)
                            {
                                SetControlVisibility(openAIPanel, true);
                                System.Diagnostics.Debug.WriteLine("[ASR Provider] 显示OpenAI面板");
                            }
                            break;
                        case "Soniox":
                            if (sonioxPanel is not null)
                            {
                                SetControlVisibility(sonioxPanel, true);
                                System.Diagnostics.Debug.WriteLine("[ASR Provider] 显示Soniox面板");
                            }
                            break;
                        case "Free":
                            if (freePanel is not null)
                            {
                                SetControlVisibility(freePanel, true);
                                System.Diagnostics.Debug.WriteLine("[ASR Provider] 显示Free面板");
                            }
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ASR Provider] 切换提供商时出错: {ex.Message}");
            }
        }

        /// <summary>
        /// 加载Free服务的提供者信息到UI
        /// </summary>
        private void LoadFreeProviderInfo()
        {
            try
            {
                var language = _plugin.Settings.Language ?? "zh-hans";

                var chatConfig = FreeConfigManager.GetChatConfig();
                if (chatConfig is not null)
                {
                    var chatDescription = FreeConfigManager.GetDescription(chatConfig, language);
                    var chatProvider = FreeConfigManager.GetProviderInfo(chatConfig, language);

                    if (this.FindName("TextBlock_Chat_Free_Description") is TextBlock tbChatDesc && !string.IsNullOrEmpty(chatDescription))
                    {
                        tbChatDesc.Text = chatDescription;
                    }
                    if (this.FindName("TextBlock_Chat_Free_Provider") is TextBlock tbChatProv && !string.IsNullOrEmpty(chatProvider))
                    {
                        tbChatProv.Text = chatProvider;
                    }
                }

                var asrConfig = FreeConfigManager.GetASRConfig();
                if (asrConfig is not null)
                {
                    var asrDescription = FreeConfigManager.GetDescription(asrConfig, language);
                    var asrProvider = FreeConfigManager.GetProviderInfo(asrConfig, language);

                    if (this.FindName("TextBlock_ASR_Free_Description") is TextBlock tbAsrDesc && !string.IsNullOrEmpty(asrDescription))
                    {
                        tbAsrDesc.Text = asrDescription;
                    }
                    if (this.FindName("TextBlock_ASR_Free_Provider") is TextBlock tbAsrProv && !string.IsNullOrEmpty(asrProvider))
                    {
                        tbAsrProv.Text = asrProvider;
                    }
                }

                var ttsConfig = FreeConfigManager.GetTTSConfig();
                if (ttsConfig is not null)
                {
                    var ttsDescription = FreeConfigManager.GetDescription(ttsConfig, language);
                    var ttsProvider = FreeConfigManager.GetProviderInfo(ttsConfig, language);

                    if (this.FindName("TextBlock_TTS_Free_Description") is TextBlock tbTtsDesc && !string.IsNullOrEmpty(ttsDescription))
                    {
                        tbTtsDesc.Text = ttsDescription;
                    }
                    if (this.FindName("TextBlock_TTS_Free_Provider") is TextBlock tbTtsProv && !string.IsNullOrEmpty(ttsProvider))
                    {
                        tbTtsProv.Text = ttsProvider;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"加载Free提供者信息失败: {ex.Message}");
            }
        }

        private async Task LoadFreeProviderInfoAsync()
        {
            try
            {
                var language = _plugin.Settings.Language ?? "zh-hans";

                var (chatDesc, chatProv, asrDesc, asrProv, ttsDesc, ttsProv) = await Task.Run(() =>
                {
                    string cd = null, cp = null, ad = null, ap = null, td = null, tp = null;

                    var chatConfig = FreeConfigManager.GetChatConfig();
                    if (chatConfig is not null)
                    {
                        cd = FreeConfigManager.GetDescription(chatConfig, language);
                        cp = FreeConfigManager.GetProviderInfo(chatConfig, language);
                    }

                    var asrConfig = FreeConfigManager.GetASRConfig();
                    if (asrConfig is not null)
                    {
                        ad = FreeConfigManager.GetDescription(asrConfig, language);
                        ap = FreeConfigManager.GetProviderInfo(asrConfig, language);
                    }

                    var ttsConfig = FreeConfigManager.GetTTSConfig();
                    if (ttsConfig is not null)
                    {
                        td = FreeConfigManager.GetDescription(ttsConfig, language);
                        tp = FreeConfigManager.GetProviderInfo(ttsConfig, language);
                    }

                    return (cd, cp, ad, ap, td, tp);
                });

                if (this.FindName("TextBlock_Chat_Free_Description") is TextBlock tbChatDesc && !string.IsNullOrEmpty(chatDesc))
                    tbChatDesc.Text = chatDesc;
                if (this.FindName("TextBlock_Chat_Free_Provider") is TextBlock tbChatProv && !string.IsNullOrEmpty(chatProv))
                    tbChatProv.Text = chatProv;
                if (this.FindName("TextBlock_ASR_Free_Description") is TextBlock tbAsrDesc && !string.IsNullOrEmpty(asrDesc))
                    tbAsrDesc.Text = asrDesc;
                if (this.FindName("TextBlock_ASR_Free_Provider") is TextBlock tbAsrProv && !string.IsNullOrEmpty(asrProv))
                    tbAsrProv.Text = asrProv;
                if (this.FindName("TextBlock_TTS_Free_Description") is TextBlock tbTtsDesc && !string.IsNullOrEmpty(ttsDesc))
                    tbTtsDesc.Text = ttsDesc;
                if (this.FindName("TextBlock_TTS_Free_Provider") is TextBlock tbTtsProv && !string.IsNullOrEmpty(ttsProv))
                    tbTtsProv.Text = ttsProv;
            }
            catch (Exception ex)
            {
                Logger.Log($"加载Free提供者信息失败: {ex.Message}");
            }
        }

        private void Button_ASR_Test_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // 先保存当前设置
                SaveSettings();

                // 与 TTS 测试同理：手动测试不该沿用 120 秒的预检缓存，
                // 否则一次失败会让接下来两分钟内的测试全部直接判死，无法验证服务是否已恢复。
                Utils.Network.FreeServiceHealthCheck.Invalidate();

                // 显示语音输入窗口
                _plugin.ShowVoiceInputWindow();
            }
            catch (Exception ex)
            {
                Logger.Log($"Error testing ASR: {ex.Message}");
#if VPET_AVALONIA
                _plugin.Host.ShowMessage($"测试语音输入失败: {ex.Message}", "错误");
#else
                MessageBox.Show($"测试语音输入失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            }
        }

        private List<Setting.SonioxModelInfo> _sonioxModels = new List<Setting.SonioxModelInfo>();

        private async void Button_ASR_Soniox_RefreshModels_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button is null) return;

            try
            {
                button.IsEnabled = false;
                button.Content = "刷新中...";

                // 先保存当前设置以获取最新的 API Key 和 BaseUrl
                SaveSettings();

                // 创建临时 ASR 服务来获取模型列表
                var asrService = new UtilsASRService(_plugin.Settings);
                _sonioxModels = await asrService.FetchSonioxModels();
                asrService.Dispose();

                if (_sonioxModels.Count == 0)
                {
                    var langCode = _plugin.Settings.Language;
#if VPET_AVALONIA
                    _plugin.Host.ShowMessage(ErrorMessageHelper.GetLocalizedMessage("ASR.Soniox.RefreshModelsFail", langCode, "获取模型列表失败，请检查API Key和网络连接"),
                        LanguageHelper.Get("Warning", langCode) ?? "警告");
#else
                    MessageBox.Show(ErrorMessageHelper.GetLocalizedMessage("ASR.Soniox.RefreshModelsFail", langCode, "获取模型列表失败，请检查API Key和网络连接"),
                        LanguageHelper.Get("Warning", langCode) ?? "警告", MessageBoxButton.OK, MessageBoxImage.Warning);
#endif
                    return;
                }

                // 更新模型下拉框
                var comboBox = (ComboBox)this.FindName("ComboBox_ASR_Soniox_Model");
                var currentModel = comboBox.Text;
                comboBox.Items.Clear();

                foreach (var model in _sonioxModels)
                {
                    var item = new ComboBoxItem
                    {
                        Content = $"{model.Id} ({model.Name})",
                        Tag = model.Id
                    };
                    comboBox.Items.Add(item);
                }

                // 恢复之前选择的模型
                bool found = false;
                foreach (ComboBoxItem item in comboBox.Items)
                {
                    if (item.Tag?.ToString() == currentModel)
                    {
                        comboBox.SelectedItem = item;
                        found = true;
                        break;
                    }
                }

                if (!found && comboBox.Items.Count > 0)
                {
                    comboBox.SelectedIndex = 0;
                }

#if VPET_AVALONIA
                _plugin.Host.ShowMessage($"成功获取 {_sonioxModels.Count} 个模型", "成功");
#else
                MessageBox.Show($"成功获取 {_sonioxModels.Count} 个模型", "成功", MessageBoxButton.OK, MessageBoxImage.Information);
#endif
            }
            catch (Exception ex)
            {
                Logger.Log($"Error refreshing Soniox models: {ex.Message}");
#if VPET_AVALONIA
                _plugin.Host.ShowMessage($"刷新模型列表失败: {ex.Message}", "错误");
#else
                MessageBox.Show($"刷新模型列表失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            }
            finally
            {
                button.IsEnabled = true;
                button.Content = "刷新模型列表";
            }
        }

        private void ComboBox_ASR_Soniox_Model_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            try
            {
                var comboBox = sender as ComboBox;
                if (comboBox is null) return;

                string selectedModelId = "";
                if (comboBox.SelectedItem is ComboBoxItem item)
                {
                    selectedModelId = item.Tag?.ToString() ?? "";
                }
                else
                {
                    selectedModelId = comboBox.Text;
                }

                if (string.IsNullOrEmpty(selectedModelId)) return;

                // 查找对应的模型信息
                var modelInfo = _sonioxModels.FirstOrDefault(m => m.Id == selectedModelId);
                if (modelInfo is null || modelInfo.Languages.Count == 0) return;

                // 更新语言下拉框
                var languageComboBox = (ComboBox)this.FindName("ComboBox_ASR_Soniox_Language");
                if (languageComboBox is null) return;

                var currentLanguage = "";
                if (languageComboBox.SelectedItem is ComboBoxItem currentItem)
                {
                    currentLanguage = currentItem.Tag?.ToString() ?? "";
                }

                languageComboBox.Items.Clear();

                foreach (var lang in modelInfo.Languages)
                {
                    var langItem = new ComboBoxItem
                    {
                        Content = $"{lang.Code} ({lang.Name})",
                        Tag = lang.Code
                    };
                    languageComboBox.Items.Add(langItem);
                }

                // 尝试恢复之前选择的语言
                bool found = false;
                foreach (ComboBoxItem langItem in languageComboBox.Items)
                {
                    if (langItem.Tag?.ToString() == currentLanguage)
                    {
                        languageComboBox.SelectedItem = langItem;
                        found = true;
                        break;
                    }
                }

                // 如果没找到，尝试选择英语或中文
                if (!found)
                {
                    foreach (ComboBoxItem langItem in languageComboBox.Items)
                    {
                        var code = langItem.Tag?.ToString() ?? "";
                        if (code == "en" || code == "zh")
                        {
                            languageComboBox.SelectedItem = langItem;
                            found = true;
                            break;
                        }
                    }
                }

                // 如果还是没找到，选择第一个
                if (!found && languageComboBox.Items.Count > 0)
                {
                    languageComboBox.SelectedIndex = 0;
                }

                // 触发保存
                Control_SelectionChanged(sender, e);
            }
            catch (Exception ex)
            {
                Logger.Log($"Error updating Soniox language list: {ex.Message}");
            }
        }

        private async void InitializeSonioxLanguages()
        {
            try
            {
                var languageComboBox = (ComboBox)this.FindName("ComboBox_ASR_Soniox_Language");
                if (languageComboBox is null) return;

                // 如果已经有 API Key，尝试自动加载模型列表
                if (!string.IsNullOrWhiteSpace(_plugin.Settings.ASR.Soniox.ApiKey))
                {
                    var asrService = new UtilsASRService(_plugin.Settings);
                    _sonioxModels = await asrService.FetchSonioxModels();
                    asrService.Dispose();

                    if (_sonioxModels.Count > 0)
                    {
                        // 更新模型下拉框
                        var modelComboBox = (ComboBox)this.FindName("ComboBox_ASR_Soniox_Model");
                        if (modelComboBox is not null)
                        {
                            var currentModel = modelComboBox.Text;
                            modelComboBox.Items.Clear();

                            foreach (var model in _sonioxModels)
                            {
                                var item = new ComboBoxItem
                                {
                                    Content = $"{model.Id} ({model.Name})",
                                    Tag = model.Id
                                };
                                modelComboBox.Items.Add(item);
                            }

                            // 恢复之前选择的模型
                            bool found = false;
                            foreach (ComboBoxItem item in modelComboBox.Items)
                            {
                                if (item.Tag?.ToString() == currentModel)
                                {
                                    modelComboBox.SelectedItem = item;
                                    found = true;
                                    break;
                                }
                            }

                            if (!found && !string.IsNullOrEmpty(currentModel))
                            {
                                modelComboBox.Text = currentModel;
                            }
                        }

                        // 根据当前选择的模型更新语言列表
                        var selectedModelId = _plugin.Settings.ASR.Soniox.Model;
                        var modelInfo = _sonioxModels.FirstOrDefault(m => m.Id == selectedModelId);

                        if (modelInfo is not null && modelInfo.Languages.Count > 0)
                        {
                            languageComboBox.Items.Clear();

                            foreach (var lang in modelInfo.Languages)
                            {
                                var langItem = new ComboBoxItem
                                {
                                    Content = $"{lang.Code} ({lang.Name})",
                                    Tag = lang.Code
                                };
                                languageComboBox.Items.Add(langItem);
                            }

                            // 尝试选中保存的语言
                            if (!string.IsNullOrEmpty(_plugin.Settings.ASR.Language))
                            {
                                bool found = false;
                                foreach (ComboBoxItem item in languageComboBox.Items)
                                {
                                    if (item.Tag?.ToString() == _plugin.Settings.ASR.Language)
                                    {
                                        languageComboBox.SelectedItem = item;
                                        found = true;
                                        break;
                                    }
                                }

                                // 如果没找到，尝试选择英语或中文
                                if (!found)
                                {
                                    foreach (ComboBoxItem item in languageComboBox.Items)
                                    {
                                        var code = item.Tag?.ToString() ?? "";
                                        if (code == "en" || code == "zh")
                                        {
                                            languageComboBox.SelectedItem = item;
                                            found = true;
                                            break;
                                        }
                                    }
                                }

                                // 如果还是没找到，选择第一个
                                if (!found && languageComboBox.Items.Count > 0)
                                {
                                    languageComboBox.SelectedIndex = 0;
                                }
                            }
                        }

                        Logger.Log($"ASR: Initialized Soniox with {_sonioxModels.Count} models");
                    }
                }
                else
                {
                    // 没有 API Key，显示提示信息
                    languageComboBox.Items.Clear();
                    var placeholderItem = new ComboBoxItem
                    {
                        Content = "请先配置 API Key 并刷新模型列表",
                        IsEnabled = false
                    };
                    languageComboBox.Items.Add(placeholderItem);
                    languageComboBox.SelectedIndex = 0;
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Error initializing Soniox languages: {ex.Message}");
                // 静默失败，用户可以手动点击刷新按钮
            }
        }

#if VPET_AVALONIA
        private void LoadRecordingDevices()
        {
            var devices = Utils.Audio.ASRService.GetRecordingDevices();
            PopulateRecordingDevices(devices);
        }

        private async Task LoadRecordingDevicesAsync()
        {
            try
            {
                var devices = await Task.Run(Utils.Audio.ASRService.GetRecordingDevices);
                PopulateRecordingDevices(devices);
            }
            catch (Exception ex)
            {
                Logger.Log($"Error loading recording devices: {ex.Message}");
            }
        }

        private void PopulateRecordingDevices(IReadOnlyList<(int DeviceNumber, string Name)> devices)
        {
            if (FindName("ComboBox_ASR_RecordingDevice") is not ComboBox comboBox) return;

            comboBox.Items.Clear();
            var selectedDevice = _plugin.Settings.ASR.RecordingDeviceNumber;
            foreach (var (number, name) in devices)
            {
                var item = new ComboBoxItem { Content = $"设备 #{number}: {name}", Tag = number };
                comboBox.Items.Add(item);
                if (number == selectedDevice)
                    comboBox.SelectedItem = item;
            }

            if (devices.Count == 0)
                comboBox.Items.Add(new ComboBoxItem { Content = "未找到录音设备", Tag = 0, IsEnabled = false });
            if (comboBox.SelectedItem is null)
                comboBox.SelectedIndex = 0;

            Logger.Log($"ASR Settings: Loaded {devices.Count} recording device(s)");
        }
#else
        private void LoadRecordingDevices()
        {
            try
            {
                var comboBox = (ComboBox)this.FindName("ComboBox_ASR_RecordingDevice");
                if (comboBox is null) return;

                comboBox.Items.Clear();

                var deviceCount = NAudio.Wave.WaveInEvent.DeviceCount;

                if (deviceCount == 0)
                {
                    var item = new ComboBoxItem
                    {
                        Content = "未找到录音设备",
                        Tag = 0,
                        IsEnabled = false
                    };
                    comboBox.Items.Add(item);
                    comboBox.SelectedIndex = 0;
                    return;
                }

                for (int i = 0; i < deviceCount; i++)
                {
                    var capabilities = NAudio.Wave.WaveInEvent.GetCapabilities(i);
                    var item = new ComboBoxItem
                    {
                        Content = $"设备 #{i}: {capabilities.ProductName}",
                        Tag = i
                    };
                    comboBox.Items.Add(item);

                    if (i == _plugin.Settings.ASR.RecordingDeviceNumber)
                    {
                        comboBox.SelectedItem = item;
                    }
                }

                if (comboBox.SelectedItem is null && comboBox.Items.Count > 0)
                {
                    comboBox.SelectedIndex = 0;
                }

                Logger.Log($"ASR Settings: Loaded {deviceCount} recording device(s)");
            }
            catch (Exception ex)
            {
                Logger.Log($"Error loading recording devices: {ex.Message}");
            }
        }

        private async Task LoadRecordingDevicesAsync()
        {
            try
            {
                var comboBox = (ComboBox)this.FindName("ComboBox_ASR_RecordingDevice");
                if (comboBox is null) return;

                var recordingDeviceNumber = _plugin.Settings.ASR.RecordingDeviceNumber;

                var devices = await Task.Run(() =>
                {
                    var list = new List<(int Index, string Name)>();
                    var deviceCount = NAudio.Wave.WaveInEvent.DeviceCount;
                    for (int i = 0; i < deviceCount; i++)
                    {
                        var capabilities = NAudio.Wave.WaveInEvent.GetCapabilities(i);
                        list.Add((i, $"设备 #{i}: {capabilities.ProductName}"));
                    }
                    return (list, deviceCount);
                });

                comboBox.Items.Clear();

                if (devices.deviceCount == 0)
                {
                    var item = new ComboBoxItem
                    {
                        Content = "未找到录音设备",
                        Tag = 0,
                        IsEnabled = false
                    };
                    comboBox.Items.Add(item);
                    comboBox.SelectedIndex = 0;
                    return;
                }

                foreach (var (index, name) in devices.list)
                {
                    var item = new ComboBoxItem
                    {
                        Content = name,
                        Tag = index
                    };
                    comboBox.Items.Add(item);

                    if (index == recordingDeviceNumber)
                    {
                        comboBox.SelectedItem = item;
                    }
                }

                if (comboBox.SelectedItem is null && comboBox.Items.Count > 0)
                {
                    comboBox.SelectedIndex = 0;
                }

                Logger.Log($"ASR Settings: Loaded {devices.deviceCount} recording device(s)");
            }
            catch (Exception ex)
            {
                Logger.Log($"Error loading recording devices: {ex.Message}");
            }
        }
#endif

        private void Button_ASR_RefreshDevices_Click(object sender, RoutedEventArgs e)
        {
            try
            {
#if VPET_AVALONIA
                Utils.Audio.ASRService.RefreshDeviceList();
#endif
                LoadRecordingDevices();
                var langCode = _plugin.Settings.Language;
#if VPET_AVALONIA
                _plugin.Host.ShowMessage(LanguageHelper.Get("ASR.RefreshDevices.Success", langCode) ?? "设备列表已刷新",
                    LanguageHelper.Get("Success", langCode) ?? "成功");
#else
                MessageBox.Show(LanguageHelper.Get("ASR.RefreshDevices.Success", langCode) ?? "设备列表已刷新",
                    LanguageHelper.Get("Success", langCode) ?? "成功", MessageBoxButton.OK, MessageBoxImage.Information);
#endif
            }
            catch (Exception ex)
            {
                Logger.Log($"Error refreshing devices: {ex.Message}");
                var langCode = _plugin.Settings.Language;
#if VPET_AVALONIA
                _plugin.Host.ShowMessage($"{LanguageHelper.Get("ASR.RefreshDevices.Fail", langCode) ?? "刷新设备列表失败"}: {ex.Message}",
                    LanguageHelper.Get("Error", langCode) ?? "错误");
#else
                MessageBox.Show($"{LanguageHelper.Get("ASR.RefreshDevices.Fail", langCode) ?? "刷新设备列表失败"}: {ex.Message}",
                    LanguageHelper.Get("Error", langCode) ?? "错误", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            }
        }

#if VPET_AVALONIA
        private async void Button_ASR_CaptureHotkey_Click(object sender, RoutedEventArgs e)
#else
        private void Button_ASR_CaptureHotkey_Click(object sender, RoutedEventArgs e)
#endif
        {
            try
            {
                Logger.Log("ASR: Opening hotkey capture window...");

                // 创建并显示捕获窗口
#if VPET_AVALONIA
                var captureWindow = new HotkeyCapture();
                var result = await captureWindow.ShowDialog<bool>(this);
#else
                var captureWindow = new HotkeyCapture
                {
                    Owner = this
                };

                var result = captureWindow.ShowDialog();
#endif

                if (result == true && captureWindow.IsCaptured)
                {
                    // 保存捕获的快捷键
                    _plugin.Settings.ASR.HotkeyModifiers = captureWindow.CapturedModifiers;
                    _plugin.Settings.ASR.HotkeyKey = captureWindow.CapturedKey;

                    Logger.Log($"ASR: Hotkey captured - Modifiers: {captureWindow.CapturedModifiers}, Key: {captureWindow.CapturedKey}");

                    // 保存设置
                    SaveSettings();

                    // 更新显示
                    UpdateHotkeyDisplay();

                    Logger.Log("ASR: Hotkey saved successfully");
                }
                else
                {
                    Logger.Log("ASR: Hotkey capture cancelled");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"ASR: Error capturing hotkey: {ex.Message}");
#if VPET_AVALONIA
                _plugin.Host.ShowMessage($"捕获快捷键失败: {ex.Message}", "错误");
#else
                MessageBox.Show($"捕获快捷键失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            }
        }

        private void Button_ASR_ResetHotkey_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Logger.Log("ASR: Resetting hotkey to default...");

                // 还原为默认快捷键: Win + Alt + V
                _plugin.Settings.ASR.HotkeyModifiers = "Win+Alt";
                _plugin.Settings.ASR.HotkeyKey = "V";

                // 保存设置
                SaveSettings();

                // 更新显示
                UpdateHotkeyDisplay();

                Logger.Log("ASR: Hotkey reset to default (Win+Alt+V)");

#if VPET_AVALONIA
                _plugin.Host.ShowMessage(
                    LanguageHelper.Get("ASR.HotkeyResetSuccess", _plugin.Settings.Language) ?? "快捷键已还原为默认值: Win + Alt + V",
                    LanguageHelper.Get("Success", _plugin.Settings.Language) ?? "成功");
#else
                MessageBox.Show(
                    LanguageHelper.Get("ASR.HotkeyResetSuccess", _plugin.Settings.Language) ?? "快捷键已还原为默认值: Win + Alt + V",
                    LanguageHelper.Get("Success", _plugin.Settings.Language) ?? "成功",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
#endif
            }
            catch (Exception ex)
            {
                Logger.Log($"ASR: Error resetting hotkey: {ex.Message}");
#if VPET_AVALONIA
                _plugin.Host.ShowMessage($"还原快捷键失败: {ex.Message}", "错误");
#else
                MessageBox.Show($"还原快捷键失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            }
        }

        private void UpdateHotkeyDisplay()
        {
            var textBox = (TextBox)this.FindName("TextBox_ASR_HotkeyDisplay");
            if (textBox is not null)
            {
                var modifiers = _plugin.Settings.ASR.HotkeyModifiers;
                var key = _plugin.Settings.ASR.HotkeyKey;

                if (string.IsNullOrEmpty(modifiers) && string.IsNullOrEmpty(key))
                {
                    textBox.Text = LanguageHelper.Get("ASR.NoHotkey", _plugin.Settings.Language) ?? "未设置";
                }
                else if (string.IsNullOrEmpty(modifiers))
                {
                    textBox.Text = key;
                }
                else
                {
                    textBox.Text = $"{modifiers} + {key}";
                }
            }
        }

        #region Screenshot Settings

        private void ComboBox_Screenshot_ProcessingMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var comboBox = sender as ComboBox;
            var selectedItem = comboBox?.SelectedItem as ComboBoxItem;
            var mode = selectedItem?.Tag?.ToString() ?? "NativeMultimodal";

            // 面板可见性是纯 UI，任何时候都该跟上当前选择。
            // 注意它内部对「前置多模态」会顺带把已保存的提供商配置读进控件。
            UpdateScreenshotProcessingModePanel();

            // ↓ 下面是「把选择写回设置」，只有用户真的在操作时才该做。
            //
            // 这个事件有两个时机是非用户触发的：
            //   1. InitializeComponent() 期间 —— XAML 里第一个 ComboBoxItem 写了 IsSelected="True"，
            //      WPF 当场就会抛这个事件。而 _plugin 是在构造函数里 InitializeComponent() 的
            //      **下一行**才赋值的，所以此刻它还是 null，一路走到保存就是 NullReferenceException。
            //      日志里那句「Screenshot: Error saving settings: Object reference not set to an
            //      instance of an object.」正是它，每次打开设置窗口都会来一遍。
            //   2. LoadScreenshotSettings() 把已保存的模式写进 SelectedIndex 时 —— 那是「加载」，
            //      不是「用户改了」，跟着保存一遍纯属多余。
            //
            // 而且这比多一行错误日志严重：上面这两个时机里，ComboBox 上的值可能还是 XAML 默认的
            // 「原生多模态」，保存下去就会把用户真正选的模式覆盖掉。现在之所以没出事，
            // 纯粹是因为那个 NRE 抢在写入之前把整个方法打断了 —— 靠异常兜底不是设计。
            if (_plugin?.Settings is null || _isLoadingSettings || _isLoadingMultimodalSettings)
            {
                return;
            }

            // 切到前置多模态时，上面的面板更新刚把已保存的提供商配置读进控件；
            // 这时再保存一次提供商设置等于拿刚读出来的值覆盖自己，没意义。
            SaveScreenshotSettingsCore(saveMultimodalProvider: mode != "PreprocessingMultimodal");
        }

        private void UpdateScreenshotProcessingModePanel()
        {
            try
            {
                var comboBox = (ComboBox)this.FindName("ComboBox_Screenshot_Main_ProcessingMode");
                var ocrPanel = (StackPanel)this.FindName("Panel_Screenshot_Main_OCR");
                var multimodalPanel = (StackPanel)this.FindName("Panel_Screenshot_Main_Multimodal");
                var nativeMultimodalPanel = (StackPanel)this.FindName("Panel_Screenshot_Main_NativeMultimodal");

                if (comboBox is null || ocrPanel is null || multimodalPanel is null) return;

                var selectedItem = comboBox.SelectedItem as ComboBoxItem;
                var mode = selectedItem?.Tag?.ToString() ?? "NativeMultimodal";

                // 根据模式显示对应的配置面板
                switch (mode)
                {
                    case "NativeMultimodal":
                        // 原生多模态：显示原生多模态说明面板
                        SetControlVisibility(ocrPanel, false);
                        SetControlVisibility(multimodalPanel, false);
                        if (nativeMultimodalPanel is not null) SetControlVisibility(nativeMultimodalPanel, true);
                        break;
                    case "PreprocessingMultimodal":
                        // 前置多模态：显示多模态提供商配置
                        SetControlVisibility(ocrPanel, false);
                        SetControlVisibility(multimodalPanel, true);
                        if (nativeMultimodalPanel is not null) SetControlVisibility(nativeMultimodalPanel, false);
                        // 切换到前置多模态时，先加载已保存的多模态提供商设置
                        LoadMultimodalProviderSettings();
                        break;
                    case "OCRApi":
                        // OCR API：显示 OCR 配置
                        SetControlVisibility(ocrPanel, true);
                        SetControlVisibility(multimodalPanel, false);
                        if (nativeMultimodalPanel is not null) SetControlVisibility(nativeMultimodalPanel, false);
                        break;
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Screenshot: Error updating processing mode panel: {ex.Message}");
            }
        }

#if VPET_AVALONIA
        private async void Button_Screenshot_CaptureHotkey_Click(object sender, RoutedEventArgs e)
#else
        private void Button_Screenshot_CaptureHotkey_Click(object sender, RoutedEventArgs e)
#endif
        {
            try
            {
                Logger.Log("Screenshot: Opening hotkey capture window...");

#if VPET_AVALONIA
                var captureWindow = new HotkeyCapture();
                var result = await captureWindow.ShowDialog<bool>(this);
#else
                var captureWindow = new HotkeyCapture
                {
                    Owner = this
                };

                var result = captureWindow.ShowDialog();
#endif

                if (result == true && captureWindow.IsCaptured)
                {
                    _plugin.Settings.Screenshot.HotkeyModifiers = captureWindow.CapturedModifiers;
                    _plugin.Settings.Screenshot.HotkeyKey = captureWindow.CapturedKey;

                    Logger.Log($"Screenshot: Hotkey captured - Modifiers: {captureWindow.CapturedModifiers}, Key: {captureWindow.CapturedKey}");

                    SaveSettings();
                    UpdateScreenshotHotkeyDisplay();

                    // 更新快捷键注册
                    _plugin.UpdateScreenshotHotkey();

                    Logger.Log("Screenshot: Hotkey saved successfully");
                }
                else
                {
                    Logger.Log("Screenshot: Hotkey capture cancelled");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Screenshot: Error capturing hotkey: {ex.Message}");
#if VPET_AVALONIA
                _plugin.Host.ShowMessage($"捕获快捷键失败: {ex.Message}", "错误");
#else
                MessageBox.Show($"捕获快捷键失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            }
        }

        private void Button_Screenshot_ResetHotkey_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Logger.Log("Screenshot: Resetting hotkey to default...");

                _plugin.Settings.Screenshot.HotkeyModifiers = "Win+Alt";
                _plugin.Settings.Screenshot.HotkeyKey = "S";

                SaveSettings();
                UpdateScreenshotHotkeyDisplay();

                // 更新快捷键注册
                _plugin.UpdateScreenshotHotkey();

                Logger.Log("Screenshot: Hotkey reset to default (Win+Alt+S)");

#if VPET_AVALONIA
                _plugin.Host.ShowMessage(
                    LanguageHelper.Get("Screenshot.HotkeyResetSuccess", _plugin.Settings.Language) ?? "快捷键已还原为默认值: Win + Alt + S",
                    LanguageHelper.Get("Success", _plugin.Settings.Language) ?? "成功");
#else
                MessageBox.Show(
                    LanguageHelper.Get("Screenshot.HotkeyResetSuccess", _plugin.Settings.Language) ?? "快捷键已还原为默认值: Win + Alt + S",
                    LanguageHelper.Get("Success", _plugin.Settings.Language) ?? "成功",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
#endif
            }
            catch (Exception ex)
            {
                Logger.Log($"Screenshot: Error resetting hotkey: {ex.Message}");
#if VPET_AVALONIA
                _plugin.Host.ShowMessage($"还原快捷键失败: {ex.Message}", "错误");
#else
                MessageBox.Show($"还原快捷键失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            }
        }

        private void Button_Screenshot_Test_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Logger.Log("Screenshot: Testing screenshot capture...");
                _plugin.StartScreenshotCapture();
            }
            catch (Exception ex)
            {
                Logger.Log($"Screenshot: Error testing screenshot: {ex.Message}");
#if VPET_AVALONIA
                _plugin.Host.ShowMessage($"测试截图失败: {ex.Message}", "错误");
#else
                MessageBox.Show($"测试截图失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            }
        }

        private void UpdateScreenshotHotkeyDisplay()
        {
            var textBox = (TextBox)this.FindName("TextBox_Screenshot_Main_HotkeyDisplay");
            if (textBox is not null)
            {
                var modifiers = _plugin.Settings.Screenshot.HotkeyModifiers;
                var key = _plugin.Settings.Screenshot.HotkeyKey;

                if (string.IsNullOrEmpty(modifiers) && string.IsNullOrEmpty(key))
                {
                    textBox.Text = LanguageHelper.Get("Screenshot.NoHotkey", _plugin.Settings.Language) ?? "未设置";
                }
                else if (string.IsNullOrEmpty(modifiers))
                {
                    textBox.Text = key;
                }
                else
                {
                    textBox.Text = $"{modifiers} + {key}";
                }
            }
        }

        private void LoadScreenshotSettings()
        {
            try
            {
                // 确保 Screenshot 配置存在
                if (_plugin.Settings.Screenshot is null)
                {
                    _plugin.Settings.Screenshot = new Configuration.ScreenshotSettings();
                }

                var checkBoxEnabled = (CheckBox)this.FindName("CheckBox_Screenshot_Main_IsEnabled");
                var comboBoxMode = (ComboBox)this.FindName("ComboBox_Screenshot_Main_ProcessingMode");
                var checkBoxAutoSend = (CheckBox)this.FindName("CheckBox_Screenshot_Main_AutoSend");
                var comboBoxOCRProvider = (ComboBox)this.FindName("ComboBox_Screenshot_Main_OCR_Provider");
                var textBoxOCRBaseUrl = (TextBox)this.FindName("TextBox_Screenshot_Main_OCR_BaseUrl");
                var textBoxOCRApiKey = (TextBox)this.FindName("TextBox_Screenshot_Main_OCR_ApiKey");

                if (checkBoxEnabled is not null)
                    checkBoxEnabled.IsChecked = _plugin.Settings.Screenshot.IsEnabled;

                if (comboBoxMode is not null)
                {
                    var mode = _plugin.Settings.Screenshot.ProcessingMode.ToString();
                    foreach (ComboBoxItem item in comboBoxMode.Items)
                    {
                        if (item.Tag?.ToString() == mode)
                        {
                            comboBoxMode.SelectedItem = item;
                            break;
                        }
                    }
                }

                if (checkBoxAutoSend is not null)
                    checkBoxAutoSend.IsChecked = _plugin.Settings.Screenshot.AutoSend;

                if (comboBoxOCRProvider is not null)
                {
                    var provider = _plugin.Settings.Screenshot.OCR.Provider;
                    foreach (ComboBoxItem item in comboBoxOCRProvider.Items)
                    {
                        if (item.Tag?.ToString() == provider)
                        {
                            comboBoxOCRProvider.SelectedItem = item;
                            break;
                        }
                    }
                }

                if (textBoxOCRBaseUrl is not null)
                    textBoxOCRBaseUrl.Text = _plugin.Settings.Screenshot.OCR.BaseUrl;

                if (textBoxOCRApiKey is not null)
                    textBoxOCRApiKey.Text = _plugin.Settings.Screenshot.OCR.ApiKey;

                UpdateScreenshotHotkeyDisplay();
                UpdateScreenshotProcessingModePanel();
                LoadMultimodalProviderSettings();
            }
            catch (Exception ex)
            {
                Logger.Log($"Screenshot: Error loading settings: {ex.Message}");
            }
        }

        /// <summary>
        /// 把截图设置从控件写回 <c>_plugin.Settings</c>。
        ///
        /// 以前这里是两个方法：SaveScreenshotSettings 和 SaveScreenshotSettingsWithoutMultimodalProvider，
        /// 六十多行逐字重复，差别只有末尾要不要调 SaveMultimodalProviderSettings()。
        /// 现在合成一个，用参数区分。
        /// </summary>
        /// <param name="saveMultimodalProvider">
        /// 是否一并保存多模态提供商配置。切换到「前置多模态」时传 false ——
        /// 那条路刚把已保存的配置读进控件，再存一次等于拿刚读出来的值覆盖自己。
        /// </param>
        private void SaveScreenshotSettingsCore(bool saveMultimodalProvider)
        {
            // 调用方可能来自控件事件，而控件事件在窗口构造期就会触发（此时 _plugin 还没赋值）。
            // 明确挡掉并说清楚原因，比让它抛一个光秃秃的 NullReferenceException 强。
            if (_plugin?.Settings is null)
            {
                Logger.Log("Screenshot: 设置尚未就绪，跳过本次保存");
                return;
            }

            try
            {
                // 确保 Screenshot 和其嵌套对象不为 null
                if (_plugin.Settings.Screenshot is null)
                {
                    _plugin.Settings.Screenshot = new Configuration.ScreenshotSettings();
                }
                if (_plugin.Settings.Screenshot.OCR is null)
                {
                    _plugin.Settings.Screenshot.OCR = new Configuration.OCRSettings();
                }
                if (_plugin.Settings.Screenshot.MultimodalProvider is null)
                {
                    _plugin.Settings.Screenshot.MultimodalProvider = new Configuration.MultimodalProviderConfig();
                }

                var checkBoxEnabled = (CheckBox)this.FindName("CheckBox_Screenshot_Main_IsEnabled");
                var comboBoxMode = (ComboBox)this.FindName("ComboBox_Screenshot_Main_ProcessingMode");
                var checkBoxAutoSend = (CheckBox)this.FindName("CheckBox_Screenshot_Main_AutoSend");
                var comboBoxOCRProvider = (ComboBox)this.FindName("ComboBox_Screenshot_Main_OCR_Provider");
                var textBoxOCRBaseUrl = (TextBox)this.FindName("TextBox_Screenshot_Main_OCR_BaseUrl");
                var textBoxOCRApiKey = (TextBox)this.FindName("TextBox_Screenshot_Main_OCR_ApiKey");

                if (checkBoxEnabled is not null)
                    _plugin.Settings.Screenshot.IsEnabled = checkBoxEnabled.IsChecked ?? false;

                if (comboBoxMode is not null)
                {
                    var selectedItem = comboBoxMode.SelectedItem as ComboBoxItem;
                    var mode = selectedItem?.Tag?.ToString() ?? "NativeMultimodal";
                    _plugin.Settings.Screenshot.ProcessingMode = mode switch
                    {
                        "OCRApi" => Configuration.ScreenshotProcessingMode.OCRApi,
                        "PreprocessingMultimodal" => Configuration.ScreenshotProcessingMode.PreprocessingMultimodal,
                        _ => Configuration.ScreenshotProcessingMode.NativeMultimodal
                    };
                }

                if (checkBoxAutoSend is not null)
                    _plugin.Settings.Screenshot.AutoSend = checkBoxAutoSend.IsChecked ?? false;

                if (comboBoxOCRProvider is not null)
                {
                    var selectedItem = comboBoxOCRProvider.SelectedItem as ComboBoxItem;
                    _plugin.Settings.Screenshot.OCR.Provider = selectedItem?.Tag?.ToString() ?? "OpenAI";
                }

                if (textBoxOCRBaseUrl is not null)
                    _plugin.Settings.Screenshot.OCR.BaseUrl = textBoxOCRBaseUrl.Text;

                if (textBoxOCRApiKey is not null)
                    _plugin.Settings.Screenshot.OCR.ApiKey = textBoxOCRApiKey.Text;

                // 更新快捷键注册
                _plugin.UpdateScreenshotHotkey();

                if (saveMultimodalProvider)
                {
                    SaveMultimodalProviderSettings();
                }

                _hasUnsavedChanges = true;
                Logger.Log(saveMultimodalProvider
                    ? "Screenshot settings saved to disk"
                    : "Screenshot settings saved to disk (without multimodal provider settings)");
            }
            catch (Exception ex)
            {
                Logger.Log($"Screenshot: Error saving settings: {ex.Message}");
            }
        }

        private void SaveScreenshotSettings() => SaveScreenshotSettingsCore(saveMultimodalProvider: true);

        private void ComboBox_Screenshot_MultimodalProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            try
            {
                // 只有在UI完全就绪后才处理选择变更
                if (!_isReadyToSave)
                {
                    return;
                }

                // 如果正在加载设置，不触发保存
                if (_isLoadingMultimodalSettings)
                {
                    Logger.Log("ComboBox_Screenshot_MultimodalProvider_SelectionChanged: Skipping save during load");
                    return;
                }

                UpdateMultimodalProviderPanel();
                SaveMultimodalProviderSettings();
                ScheduleAutoSave(true);
            }
            catch (Exception ex)
            {
                Logger.Log($"Error in multimodal provider selection changed: {ex.Message}");
            }
        }

        private void VisionNodeCheckBox_Checked(object sender, RoutedEventArgs e)
        {
            try
            {
                // 只有在UI完全就绪后才处理复选框变更
                if (!_isReadyToSave)
                {
                    return;
                }

                // 如果正在加载设置，不触发保存
                if (_isLoadingMultimodalSettings)
                {
                    return;
                }

                if (sender is CheckBox checkBox && checkBox.DataContext is Configuration.SelectableVisionNode wrapper)
                {
                    wrapper.IsSelected = true;
                    SaveMultimodalProviderSettings();
                    ScheduleAutoSave(true);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Error in vision node checkbox checked: {ex.Message}");
            }
        }

        private void VisionNodeCheckBox_Unchecked(object sender, RoutedEventArgs e)
        {
            try
            {
                // 只有在UI完全就绪后才处理复选框变更
                if (!_isReadyToSave)
                {
                    return;
                }

                // 如果正在加载设置，不触发保存
                if (_isLoadingMultimodalSettings)
                {
                    return;
                }

                if (sender is CheckBox checkBox && checkBox.DataContext is Configuration.SelectableVisionNode wrapper)
                {
                    wrapper.IsSelected = false;
                    SaveMultimodalProviderSettings();
                    ScheduleAutoSave(true);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Error in vision node checkbox unchecked: {ex.Message}");
            }
        }

        /// <summary>
        /// 「识图请求强制使用流式」勾选变化。Checked/Unchecked 共用：
        /// 取值在 SaveMultimodalProviderSettings 里按 IsChecked 读，不必分方向处理。
        /// </summary>
        private void CheckBox_Screenshot_ForceStreamingForVision_Changed(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!_isReadyToSave || _isLoadingMultimodalSettings)
                {
                    return;
                }

                SaveMultimodalProviderSettings();
                ScheduleAutoSave(true);
            }
            catch (Exception ex)
            {
                Logger.Log($"Error in force-streaming-for-vision checkbox changed: {ex.Message}");
            }
        }

        private void UpdateMultimodalProviderPanel()
        {
            try
            {
                var comboBox = (ComboBox)this.FindName("ComboBox_Screenshot_Main_Multimodal_Provider");
                var visionNodesPanel = (StackPanel)this.FindName("Panel_Screenshot_Main_VisionNodes");
                var freeProviderTip = (TextBlock)this.FindName("TextBlock_Screenshot_Main_FreeProviderTip");
                var visionChannelsProviderTip = (TextBlock)this.FindName("TextBlock_Screenshot_Main_VisionChannelsProviderTip");

                if (comboBox is null)
                {
                    Logger.Log("Warning: ComboBox_Screenshot_Main_Multimodal_Provider not found in UpdateMultimodalProviderPanel");
                    return;
                }

                if (visionNodesPanel is null)
                {
                    Logger.Log("Warning: Panel_Screenshot_Main_VisionNodes not found in UpdateMultimodalProviderPanel");
                    return;
                }

                var selectedItem = comboBox.SelectedItem as ComboBoxItem;
                var providerType = selectedItem?.Tag?.ToString() ?? "Free";

                if (providerType == "VisionChannels")
                {
                    SetControlVisibility(visionNodesPanel, true);
                    if (freeProviderTip is not null) SetControlVisibility(freeProviderTip, false);
                    if (visionChannelsProviderTip is not null) SetControlVisibility(visionChannelsProviderTip, true);
                    RefreshVisionNodesList();
                }
                else
                {
                    SetControlVisibility(visionNodesPanel, false);
                    if (freeProviderTip is not null) SetControlVisibility(freeProviderTip, true);
                    if (visionChannelsProviderTip is not null) SetControlVisibility(visionChannelsProviderTip, false);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Screenshot: Error updating multimodal provider panel: {ex.Message}");
            }
        }

        private void RefreshVisionNodesList()
        {
            try
            {
                var visionNodesControl = (ItemsControl)this.FindName("ItemsControl_Screenshot_VisionNodes");
                var noNodesText = (TextBlock)this.FindName("TextBlock_Screenshot_Main_NoVisionNodes");

                if (visionNodesControl is null)
                {
                    Logger.Log("Warning: ItemsControl_Screenshot_VisionNodes not found");
                    return;
                }

                // 获取可用的视觉节点
                List<Configuration.VisionNodeIdentifier> availableNodes;
                try
                {
                    var preprocessingService = new Services.PreprocessingMultimodal(_plugin.Settings, _plugin);
                    availableNodes = preprocessingService.GetAvailableVisionNodes();
                }
                catch (Exception ex)
                {
                    Logger.Log($"Error creating PreprocessingMultimodal service: {ex.Message}");
                    availableNodes = new List<Configuration.VisionNodeIdentifier>();
                }

                var selectedNodes = _plugin.Settings.Screenshot.MultimodalProvider?.SelectedNodes ?? new System.Collections.Generic.List<Configuration.VisionNodeIdentifier>();

                // 清除并重建集合
                _visionNodes.Clear();

                if (availableNodes.Count == 0)
                {
                    if (noNodesText is not null) SetControlVisibility(noNodesText, true);
                    SetControlVisibility(visionNodesControl, false);
                }
                else
                {
                    if (noNodesText is not null) SetControlVisibility(noNodesText, false);
                    SetControlVisibility(visionNodesControl, true);

                    foreach (var node in availableNodes)
                    {
                        var isSelected = selectedNodes.Any(n => n.UniqueId == node.UniqueId);
                        var wrapper = new Configuration.SelectableVisionNode
                        {
                            Node = node,
                            IsSelected = isSelected
                        };
                        _visionNodes.Add(wrapper);
                    }

                    visionNodesControl.ItemsSource = _visionNodes;
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Error refreshing vision nodes list: {ex.Message}");
            }
        }

        private void LoadMultimodalProviderSettings()
        {
            // 检查是否由外部调用者已经设置了加载标志
            bool wasAlreadyLoading = _isLoadingMultimodalSettings;

            // 设置加载标志，防止在加载过程中触发保存
            _isLoadingMultimodalSettings = true;

            try
            {
                // 这里原本有 `if (!_isReadyToSave) return;`。但 _isReadyToSave 要等初始化派发队列的
                // 最后一项才置真，而本方法的三个调用点（初始化的 LoadScreenshotSettings、
                // 处理模式 SelectionChanged、面板刷新）都排在它前面，于是每次都直接早退——
                // 视觉节点列表和勾选状态永远加载不出来，用户看到的是一个空列表，
                // 只能被迫留在「Free」默认提供商上。
                // 控件是否存在下面各处都有 null 判断，加载期间的误保存由
                // _isLoadingMultimodalSettings 拦截，这个守卫既多余又有害，去掉。
                if (_plugin.Settings.Screenshot is null)
                {
                    _plugin.Settings.Screenshot = new Configuration.ScreenshotSettings();
                }

                var comboBoxProvider = (ComboBox)this.FindName("ComboBox_Screenshot_Main_Multimodal_Provider");

                // 确保 MultimodalProvider 配置存在
                if (_plugin.Settings.Screenshot.MultimodalProvider is null)
                {
                    _plugin.Settings.Screenshot.MultimodalProvider = new Configuration.MultimodalProviderConfig();
                }

                // 确保SelectedNodes列表被正确初始化
                if (_plugin.Settings.Screenshot.MultimodalProvider.SelectedNodes is null)
                {
                    _plugin.Settings.Screenshot.MultimodalProvider.SelectedNodes = new List<Configuration.VisionNodeIdentifier>();
                }

                // 记录当前保存的配置
                var savedProviderType = _plugin.Settings.Screenshot.MultimodalProvider.ProviderType;
                var savedNodes = _plugin.Settings.Screenshot.MultimodalProvider.SelectedNodes;

                // 加载提供商类型
                if (comboBoxProvider is not null)
                {
                    var providerType = _plugin.Settings.Screenshot.MultimodalProvider?.ProviderType.ToString() ?? "Free";
                    foreach (ComboBoxItem item in comboBoxProvider.Items)
                    {
                        if (item.Tag?.ToString() == providerType)
                        {
                            comboBoxProvider.SelectedItem = item;
                            break;
                        }
                    }
                }
                else
                {
                    Logger.Log("Warning: ComboBox_Screenshot_Main_Multimodal_Provider not found during load");
                }

                // 识图强制流式
                if (this.FindName("CheckBox_Screenshot_Main_ForceStreamingForVision") is CheckBox checkBoxForceStreaming)
                {
                    checkBoxForceStreaming.IsChecked =
                        _plugin.Settings.Screenshot.MultimodalProvider.ForceStreamingForVision;
                }

                // 加载并设置视觉节点
                RefreshVisionNodesList();
                UpdateMultimodalProviderPanel();

                // 打开面板时就把「Free 没开视觉」「一个视觉节点都没选」这类问题红字标出来，
                // 否则用户要等到实际截图失败（甚至更糟：悄悄走了主渠道）才会发现配错了
                ValidateConfiguration();
            }
            catch (Exception ex)
            {
                Logger.Log($"Error loading multimodal provider settings: {ex.Message}");
            }
            finally
            {
                // 只有当我们自己设置的标志时才重置，如果是外部调用者设置的则保持
                if (!wasAlreadyLoading)
                {
                    _isLoadingMultimodalSettings = false;
                }
            }
        }

        private void SaveMultimodalProviderSettings()
        {
            try
            {
                // 如果正在加载设置，不执行保存
                if (_isLoadingMultimodalSettings)
                {
                    Logger.Log("SaveMultimodalProviderSettings: Skipping save during load");
                    return;
                }

                var comboBoxProvider = (ComboBox)this.FindName("ComboBox_Screenshot_Main_Multimodal_Provider");
                var visionNodesControl = (ItemsControl)this.FindName("ItemsControl_Screenshot_VisionNodes");

                if (_plugin.Settings.Screenshot.MultimodalProvider is null)
                {
                    _plugin.Settings.Screenshot.MultimodalProvider = new Configuration.MultimodalProviderConfig();
                }

                // 确保SelectedNodes列表被正确初始化
                if (_plugin.Settings.Screenshot.MultimodalProvider.SelectedNodes is null)
                {
                    _plugin.Settings.Screenshot.MultimodalProvider.SelectedNodes = new List<Configuration.VisionNodeIdentifier>();
                }

                // 保存提供商类型
                if (comboBoxProvider is not null)
                {
                    var selectedItem = comboBoxProvider.SelectedItem as ComboBoxItem;
                    var providerType = selectedItem?.Tag?.ToString() ?? "Free";
                    _plugin.Settings.Screenshot.MultimodalProvider.ProviderType = providerType == "VisionChannels"
                        ? Configuration.MultimodalProviderType.VisionChannels
                        : Configuration.MultimodalProviderType.Free;
                    Logger.Log($"SaveMultimodalProviderSettings: ProviderType = {providerType}");
                }

                // 保存「识图强制流式」
                if (this.FindName("CheckBox_Screenshot_Main_ForceStreamingForVision") is CheckBox checkBoxForceStreaming)
                {
                    _plugin.Settings.Screenshot.MultimodalProvider.ForceStreamingForVision =
                        checkBoxForceStreaming.IsChecked ?? false;
                }

                // 保存选中的节点
                List<Configuration.VisionNodeIdentifier> selectedNodes = new List<Configuration.VisionNodeIdentifier>();

                if (visionNodesControl?.ItemsSource is System.Collections.ObjectModel.ObservableCollection<Configuration.SelectableVisionNode> nodes)
                {
                    selectedNodes = nodes.Where(n => n.IsSelected).Select(n => n.Node).ToList();
                    Logger.Log($"SaveMultimodalProviderSettings: Got {selectedNodes.Count} selected nodes from ItemsControl");
                }
                else if (_visionNodes is not null && _visionNodes.Count > 0)
                {
                    // 备用方案：直接从 _visionNodes 集合获取
                    selectedNodes = _visionNodes.Where(n => n.IsSelected).Select(n => n.Node).ToList();
                    Logger.Log($"SaveMultimodalProviderSettings: Got {selectedNodes.Count} selected nodes from _visionNodes (fallback)");
                }
                else
                {
                    Logger.Log("SaveMultimodalProviderSettings: No vision nodes collection available, keeping existing selection");
                    // 保持现有的选择，不覆盖
                    selectedNodes = _plugin.Settings.Screenshot.MultimodalProvider.SelectedNodes ?? new List<Configuration.VisionNodeIdentifier>();
                }

                _plugin.Settings.Screenshot.MultimodalProvider.SelectedNodes = selectedNodes;

                // 记录保存的节点信息
                foreach (var node in selectedNodes)
                {
                    Logger.Log($"SaveMultimodalProviderSettings: Saved node - {node.UniqueId} ({node.DisplayName})");
                }

                // 验证配置
                ValidateConfiguration();

                // 标记有未保存的更改，确保设置会被持久化到磁盘
                _hasUnsavedChanges = true;

                Logger.Log($"Multimodal provider settings saved successfully. Total selected nodes: {selectedNodes.Count}");
            }
            catch (Exception ex)
            {
                Logger.Log($"Error saving multimodal provider settings: {ex.Message}");
            }
        }

        private void ValidateConfiguration()
        {
            try
            {
                var config = _plugin.Settings.Screenshot.MultimodalProvider;
                var errorPanel = (StackPanel)this.FindName("Panel_Screenshot_ValidationErrors");

                if (errorPanel is null) return;

                // 清除现有错误
                errorPanel.Children.Clear();
                SetControlVisibility(errorPanel, false);

                if (config is null) return;

                bool hasErrors = false;

                if (config.ProviderType == Configuration.MultimodalProviderType.Free)
                {
                    if (_plugin.Settings.Free?.EnableVision != true)
                    {
                        var errorMessage = LanguageHelper.Get("Screenshot.Validation.FreeVisionRequired", _plugin.Settings.Language)
                            ?? "前置多模态需要 Free 渠道启用视觉能力。请在 LLM 设置 -> Free 接口 中启用 EnableVision 选项。";
                        AddValidationError(errorMessage);
                        hasErrors = true;
                    }
                }
                else if (config.ProviderType == Configuration.MultimodalProviderType.VisionChannels)
                {
                    if (config.SelectedNodes is null || config.SelectedNodes.Count == 0)
                    {
                        var errorMessage = LanguageHelper.Get("Screenshot.Validation.VisionNodeRequired", _plugin.Settings.Language)
                            ?? "使用视觉渠道时必须选择至少一个视觉节点。";
                        AddValidationError(errorMessage);
                        hasErrors = true;
                    }
                }

                if (hasErrors)
                {
                    SetControlVisibility(errorPanel, true);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Error validating multimodal configuration: {ex.Message}");
            }
        }

        private void AddValidationError(string message)
        {
            var errorPanel = (StackPanel)this.FindName("Panel_Screenshot_ValidationErrors");
            if (errorPanel is null) return;

            var errorText = new TextBlock
            {
                Text = message,
                Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x57, 0x22)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 2),
                FontSize = 12
            };

            errorPanel.Children.Add(errorText);
        }

        #endregion

        #region About Tab

#if VPET_AVALONIA
        private void OpenGitHubLink(object sender, PointerPressedEventArgs e)
#else
        private void OpenGitHubLink(object sender, MouseButtonEventArgs e)
#endif
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "https://github.com/ycxom/VPetLLM",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Logger.Log($"Failed to open GitHub link: {ex.Message}");
            }
        }

        private async void LoadAboutTabInfo()
        {
            try
            {
                var language = _plugin.Settings.Language;

                // 加载版本信息
                LoadVersionInfo();
                _ = CheckLatestVersionForAboutAsync();

                await Task.Run(async () =>
                {
                    await FreeConfigManager.InitializeConfigsAsync();

                    var chatConfig = FreeConfigManager.GetChatConfig();
                    var ttsConfig = FreeConfigManager.GetTTSConfig();
                    var asrConfig = FreeConfigManager.GetASRConfig();

                    Dispatcher.Invoke(() =>
                    {
                        if (chatConfig != null)
                        {
                            var chatDesc = FreeConfigManager.GetDescription(chatConfig, language);
                            var chatProvider = FreeConfigManager.GetProviderInfo(chatConfig, language);
                            if (FindName("TextBlock_About_FreeChatDesc") is TextBlock chatDescBlock && !string.IsNullOrEmpty(chatDesc))
                                chatDescBlock.Text = chatDesc;
                            if (FindName("TextBlock_About_FreeChatProvider") is TextBlock chatProvBlock && !string.IsNullOrEmpty(chatProvider))
                                chatProvBlock.Text = chatProvider;
                        }

                        if (ttsConfig != null)
                        {
                            var ttsDesc = FreeConfigManager.GetDescription(ttsConfig, language);
                            var ttsProvider = FreeConfigManager.GetProviderInfo(ttsConfig, language);
                            if (FindName("TextBlock_About_FreeTTSDesc") is TextBlock ttsDescBlock && !string.IsNullOrEmpty(ttsDesc))
                                ttsDescBlock.Text = ttsDesc;
                            if (FindName("TextBlock_About_FreeTTSProvider") is TextBlock ttsProvBlock && !string.IsNullOrEmpty(ttsProvider))
                                ttsProvBlock.Text = ttsProvider;
                        }

                        if (asrConfig != null)
                        {
                            var asrDesc = FreeConfigManager.GetDescription(asrConfig, language);
                            var asrProvider = FreeConfigManager.GetProviderInfo(asrConfig, language);
                            if (FindName("TextBlock_About_FreeASRDesc") is TextBlock asrDescBlock && !string.IsNullOrEmpty(asrDesc))
                                asrDescBlock.Text = asrDesc;
                            if (FindName("TextBlock_About_FreeASRProvider") is TextBlock asrProvBlock && !string.IsNullOrEmpty(asrProvider))
                                asrProvBlock.Text = asrProvider;
                        }
                    });
                });
            }
            catch (Exception ex)
            {
                Logger.Log($"Error loading About tab info: {ex.Message}");
            }
        }

        private void LoadVersionInfo()
        {
            try
            {
                var infoFile = VersionCheckService.FindLocalInfoFile();
                var version = infoFile is not null
                    ? VersionCheckService.ParseVersion(File.ReadAllText(infoFile))
                    : null;

                if (version is not null && FindName("TextBlock_About_Version") is TextBlock versionBlock)
                    versionBlock.Text = version.DisplayText;
            }
            catch (Exception ex)
            {
                Logger.Log($"About: 加载版本信息失败: {ex.Message}");
            }
        }

        private async Task CheckLatestVersionForAboutAsync(bool forceRefresh = false)
        {
            var lang = _plugin.Settings.Language ?? "zh-hans";
            var statusBlock = FindName("TextBlock_About_UpdateStatus") as TextBlock;
            var button = FindName("Button_About_CheckUpdate") as Button;

            if (statusBlock is not null)
            {
                statusBlock.Text = lang.StartsWith("zh") ? "检查中..." : "Checking...";
#if VPET_AVALONIA
                if (this.TryFindResource("SecondaryTextBrush", out var brush) && brush is IBrush foreground)
                    statusBlock.Foreground = foreground;
#else
                statusBlock.Foreground = (Brush)FindResource("SecondaryTextBrush");
#endif
            }
            if (button is not null) button.IsEnabled = false;

            try
            {
                var result = await _plugin.CheckLatestVersionAsync(forceRefresh);
                if (statusBlock is null) return;

                if (!result.Succeeded || result.LatestVersion is null)
                {
                    statusBlock.Text = lang.StartsWith("zh")
                        ? $"检查失败：{result.ErrorMessage}"
                        : $"Check failed: {result.ErrorMessage}";
                    statusBlock.Foreground = Brushes.IndianRed;
                }
                else if (result.UpdateAvailable)
                {
                    statusBlock.Text = lang.StartsWith("zh")
                        ? $"{result.LatestVersion.DisplayText}（有新版本）"
                        : $"{result.LatestVersion.DisplayText} (update available)";
                    statusBlock.Foreground = Brushes.DarkOrange;
                }
                else
                {
                    statusBlock.Text = lang.StartsWith("zh")
                        ? $"{result.LatestVersion.DisplayText}（已是最新）"
                        : $"{result.LatestVersion.DisplayText} (up to date)";
                    statusBlock.Foreground = Brushes.SeaGreen;
                }
            }
            finally
            {
                if (button is not null) button.IsEnabled = true;
            }
        }

        private async void Button_About_CheckUpdate_Click(object sender, RoutedEventArgs e)
        {
            await CheckLatestVersionForAboutAsync(forceRefresh: true);
        }

        private async void Button_RunDiagnostic_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            var statusText = FindName("TextBlock_DiagnosticStatus") as TextBlock;
            var progPanel = FindName("StackPanel_DiagnosticProgress") as StackPanel;

            if (btn != null) btn.IsEnabled = false;
            if (progPanel != null) SetControlVisibility(progPanel, true);
            if (statusText != null) statusText.Text = LanguageHelper.Get("Advanced_Options.DiagnosticRunning", _plugin.Settings.Language) ?? "正在运行诊断...";

            try
            {
                var lang = _plugin?.Settings?.Language ?? "zh-hans";
                var diagService = new Services.DiagnosticService(_plugin.Settings, lang);

                var result = await Task.Run(() => diagService.RunFullDiagnosticAsync(status =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        if (statusText != null) statusText.Text = status;
                    });
                }));

                var report = diagService.FormatDiagnosticReport(result);

                Dispatcher.Invoke(() =>
                {
                    if (progPanel != null) SetControlVisibility(progPanel, false);
                    if (btn != null) btn.IsEnabled = true;
                    if (statusText != null) statusText.Text = LanguageHelper.Get("Advanced_Options.DiagnosticComplete", lang) ?? "诊断完成";

                    var title = LanguageHelper.Get("Diagnostic.UiWindowTitle", lang, "运行诊断结果");
                    UI.Windows.winDiagnosticReport? diagWindow = null;
                    diagWindow = new UI.Windows.winDiagnosticReport(
                        title, result, report,
                        LanguageHelper.Get("Diagnostic.UiWindowHint", lang, "可选择测试 LLM 或应用推荐设置"),
                        onTestLLM: async () =>
                        {
                            diagWindow!.ShowProgress(lang.StartsWith("zh") ? "正在测试各渠道 LLM 响应..." : "Testing channel LLM responses...");
                            await TestChannelLLMsFromSettingsAsync(diagService, result, diagWindow, lang);
                        },
                        onApplyRecommendations: () =>
                        {
                            var recommendations = diagService.GenerateRecommendedSettings(result);
                            if (recommendations.Count > 0)
                            {
                                diagWindow!.ShowRecommendations(recommendations, accepted =>
                                {
                                    if (accepted)
                                    {
                                        diagService.ApplyRecommendedSettings(recommendations);
                                        diagWindow!.OnRecommendationsApplied();

                                        var appliedMsg = lang.StartsWith("zh")
                                            ? "已应用推荐设置。设置将在下次请求中生效。"
                                            : "Recommended settings applied. Settings take effect on next request.";
                                        diagWindow!.UpdateFromResult(result,
                                            diagService.FormatDiagnosticReport(result),
                                            appliedMsg);
                                    }
                                });
                            }
                            else
                            {
                                var noAdjTitle = lang.StartsWith("zh") ? "提示" : "Note";
                                var noAdjMsg = lang.StartsWith("zh")
                                    ? "未发现需要调整的设置。"
                                    : "No settings adjustments needed.";
                                diagWindow!.ShowInfo(noAdjTitle, noAdjMsg);
                            }
                        },
                        onOpenSettings: null);
#if VPET_AVALONIA
                    _ = diagWindow.ShowDialog(this);
#else
                    diagWindow.ShowDialog();
#endif
                });
            }
            catch (Exception ex)
            {
                Logger.Log($"Diagnostic error: {ex.Message}");
                Dispatcher.Invoke(() =>
                {
                    if (progPanel != null) SetControlVisibility(progPanel, false);
                    if (btn != null) btn.IsEnabled = true;
#if VPET_AVALONIA
                    _plugin.Host.ShowMessage($"诊断失败: {ex.Message}", "错误");
#else
                    MessageBox.Show($"诊断失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
                });
            }
        }

        private async Task TestChannelLLMsFromSettingsAsync(
            Services.DiagnosticService diagService,
            Services.DiagnosticResult result,
            UI.Windows.winDiagnosticReport diagWindow,
            string lang)
        {
            try
            {
                await diagService.TestChannelLLMsAsync(result.ChannelResults, cr =>
                {
                    var statusMsg = lang.StartsWith("zh")
                        ? $"正在测试 {cr.ChannelType}: {cr.ChannelName}..."
                        : $"Testing {cr.ChannelType}: {cr.ChannelName}...";
                    Dispatcher.Invoke(() => diagWindow.ShowProgress(statusMsg));
                });

                var finalReport = diagService.FormatDiagnosticReport(result);

                Dispatcher.Invoke(() =>
                {
                    diagWindow.HideProgress();
                    diagWindow.UpdateTitle(
                        lang.StartsWith("zh") ? "诊断报告 - 含LLM测试" : "Diagnostic Report - With LLM Tests");
                    diagWindow.UpdateFromResult(result,
                        diagService.FormatDiagnosticReport(result),
                        lang.StartsWith("zh") ? "LLM 测试完成" : "LLM test complete");

                    var recommendations = diagService.GenerateRecommendedSettings(result);
                    if (recommendations.Count > 0)
                    {
                        diagWindow.ShowRecommendations(recommendations, accepted =>
                        {
                            if (accepted)
                            {
                                diagService.ApplyRecommendedSettings(recommendations);
                                diagWindow.OnRecommendationsApplied();

                                var appliedMsg = lang.StartsWith("zh")
                                    ? "已应用推荐设置。设置将在下次请求中生效。"
                                    : "Recommended settings applied. Settings take effect on next request.";
                                diagWindow.UpdateFromResult(result,
                                    diagService.FormatDiagnosticReport(result),
                                    appliedMsg);
                            }
                        });
                    }
                });
            }
            catch (Exception ex)
            {
                Logger.Log($"LLM test error: {ex.Message}");
                Dispatcher.Invoke(() => diagWindow.HideProgress());
            }
        }

        #endregion
    }
}
