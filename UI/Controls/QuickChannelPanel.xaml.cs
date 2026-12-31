using System.Threading;
#if VPET_AVALONIA
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
#else
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
#endif
using VPetLLM.UI.Windows;
using VPetLLM.Utils.Data;
using VPetLLM.Utils.Localization;

namespace VPetLLM.UI.Controls
{
    /// <summary>
    /// 简易设置和新手引导共用的"选 AI 服务"面板。
    /// 这里只组装草稿，写回设置由外层窗口经 <see cref="QuickSetupService.ApplyChannel"/> 完成。
    /// </summary>
    public partial class QuickChannelPanel : UserControl
    {
        private Setting? _settings;
        private Func<RoutedChatCore?>? _coreProvider;
        private ApiPresetData? _presets;
        private CancellationTokenSource? _fetchCts;
        private readonly ComboBoxItem _customPreset = new();
        private readonly FreeQuotaDisplay _freeQuota;

        private bool _loading;
        private bool _changed;
        private bool _hasUsablePrimary;
        private bool _legacyChatVPet;

        /// <summary>用户改了选择或填写内容。</summary>
        public event Action? SelectionChanged;

        /// <summary>
        /// 是否需要写回。用户没动过、现有主渠道又能用时不写：
        /// 面板表达不了 Gemini 这类渠道，否则打开看一眼再保存就把主渠道换掉了。
        /// </summary>
        public bool NeedsApply => _changed || !_hasUsablePrimary;

        private string Lang => _settings?.Language ?? "zh-hans";

        private string T(string path, string fallback) => LanguageHelper.Get(path, Lang, fallback);

        private Setting.ChannelKind LocalKind =>
            Rb_LMStudio.IsChecked == true ? Setting.ChannelKind.LMStudio : Setting.ChannelKind.Ollama;

        private ApiPresetItem? SelectedPreset => (Cb_Preset.SelectedItem as ComboBoxItem)?.Tag as ApiPresetItem;

        private string ApiUrl => SelectedPreset?.Url ?? (Tb_Url.Text ?? "").Trim();
        private string ChatVPetUrl => (Tb_ChatVPetUrl.Text ?? "").Trim();
        private bool UseChatVPetPlugin => _legacyChatVPet && ChatVPetUrl.Length == 0;

#if VPET_AVALONIA
        private string ApiKey => Pb_ApiKey.Text ?? "";
        private string ChatVPetKey => Pb_ChatVPetKey.Text ?? "";
#else
        private string ApiKey => Pb_ApiKey.Password;
        private string ChatVPetKey => Pb_ChatVPetKey.Password;
#endif

        public QuickChannelPanel()
        {
            InitializeComponent();
            _freeQuota = new FreeQuotaDisplay(this, () => Lang, Tb_FreeQuota);
#if VPET_AVALONIA
            Cb_Model.PropertyChanged += ModelText_Changed;
            Cb_LocalModel.PropertyChanged += ModelText_Changed;
            Cb_ChatVPetModel.PropertyChanged += ModelText_Changed;
            // Avalonia 的 TextChanged 会排队到 Reload 结束后。同步监听，避免把初始化计为用户编辑。
            Tb_ChatVPetUrl.PropertyChanged += (_, e) =>
            {
                if (e.Property != TextBox.TextProperty || _loading || _settings is null) return;
                UpdateChatVPetFields();
                NotifyChanged();
            };
            Pb_ChatVPetKey.PropertyChanged += (_, e) =>
            {
                if (e.Property == TextBox.TextProperty) NotifyChanged();
            };
#endif
        }

        private void Quota_Click(object sender, RoutedEventArgs e)
        {
            if (_settings is null) return;
#if VPET_AVALONIA
            var owner = TopLevel.GetTopLevel(this) as Window;
#else
            var owner = Window.GetWindow(this);
#endif
            var selected = Rb_Free.IsChecked == true ? Setting.ChannelKind.Free : Rb_ChatVPet.IsChecked == true
                ? Setting.ChannelKind.ChatVPet : Rb_ApiKey.IsChecked == true ? Setting.ChannelKind.OpenAIChat : LocalKind;
            var url = selected == Setting.ChannelKind.ChatVPet ? ChatVPetUrl : selected == Setting.ChannelKind.OpenAIChat ? ApiUrl : Tb_LocalUrl.Text;
            var source = QuickSetupService.FindExisting(_settings, selected, url);
            if (source == null && selected == Setting.ChannelKind.Free) source = new Setting.FreeNodeSetting();
            if (source == null && selected == Setting.ChannelKind.ChatVPet && ChatVPetUrl.Length == 0)
                source = new Setting.ChatVPetNodeSetting();
            winChannelQuota.Open(owner, _settings, _coreProvider?.Invoke(), source);
        }

        public void Attach(Setting settings, Func<RoutedChatCore?> coreProvider)
        {
            _settings = settings;
            _coreProvider = coreProvider;
            _presets = ApiPresetManager.GetDefaultPresets();
            Reload();
            _ = RefreshPresetsAsync();
            _ = RefreshFreeInfoAsync();
        }

        /// <summary>按当前主渠道重新填表，丢弃未保存的输入。</summary>
        public void Reload()
        {
            _freeQuota.Refresh();
            var primary = QuickSetupService.GetPrimaryChannel(_settings!);
            _hasUsablePrimary = primary is not null && QuickSetupService.IsChannelConfigured(primary);
            _changed = false;

            _loading = true;
            try
            {
                FillPresets();
                Pb_ApiKey.Clear();
                Pb_ChatVPetKey.Clear();
                var cv = primary as Setting.ChatVPetNodeSetting ?? _settings.ChatVPetNodes?
                    .Where(c => c.CanRoute || !c.UsePlugin).OrderByDescending(c => c.CanRoute)
                    .ThenByDescending(c => c.Priority).ThenByDescending(c => c.Weight).FirstOrDefault();
                _legacyChatVPet = cv?.UsePlugin == true;
                Tb_ChatVPetUrl.Text = cv?.ApiUrl ?? "";
                Cb_ChatVPetModel.ItemsSource = null;
                Cb_ChatVPetModel.Text = cv is { UsePlugin: false } ? cv.Model ?? "" : Setting.CreateChannel(Setting.ChannelKind.ChatVPet).Model;
                Rb_Ollama.IsChecked = true;
                LoadLocal(Setting.ChannelKind.Ollama);
                SelectPreset("");
                ApplyPresetModels();
                ShowStatus(null, null);

                switch (_hasUsablePrimary ? primary : null)
                {
                    case Setting.ChatVPetNodeSetting:
                        Rb_ChatVPet.IsChecked = true;
                        break;
                    case Setting.OpenAINodeSetting openAi:
                        Rb_ApiKey.IsChecked = true;
                        Tb_Url.Text = openAi.Url;
                        SelectPreset(openAi.Url);
                        ApplyPresetModels();
                        Cb_Model.Text = openAi.Model ?? "";
                        break;
                    case Setting.OllamaNodeSetting ollama:
                        Rb_Local.IsChecked = true;
                        Tb_LocalUrl.Text = ollama.Url;
                        Cb_LocalModel.Text = ollama.Model ?? "";
                        break;
                    case Setting.LMStudioNodeSetting lmStudio:
                        Rb_Local.IsChecked = true;
                        Rb_LMStudio.IsChecked = true;
                        Tb_LocalUrl.Text = lmStudio.Url;
                        Cb_LocalModel.Text = lmStudio.Model ?? "";
                        break;
                    default:
                        Rb_Free.IsChecked = true;
                        break;
                }
                UpdateVisibility();
            }
            finally
            {
                _loading = false;
            }
        }

        /// <summary>校验表单并组装草稿。不通过时在面板里显示原因并返回 null。</summary>
        public Setting.ChannelNodeBase? BuildDraft()
        {
            var isChatVPet = Rb_ChatVPet.IsChecked == true;
            if (isChatVPet && UseChatVPetPlugin)
            {
                if (RoutedChatCore.LegacyChatVPetError(_coreProvider?.Invoke()) is { } error)
                    return Reject(error);
                return QuickSetupService.BuildDraft(_settings!, Setting.ChannelKind.ChatVPet, null, null, null, null);
            }
            if (Rb_Free.IsChecked == true)
                return QuickSetupService.BuildDraft(_settings!, Setting.ChannelKind.Free, null, null, null, null);

            var isLocal = Rb_Local.IsChecked == true;
            var url = isChatVPet ? ChatVPetUrl : isLocal ? (Tb_LocalUrl.Text ?? "").Trim() : ApiUrl;
            var model = ((isChatVPet ? Cb_ChatVPetModel.Text : isLocal ? Cb_LocalModel.Text : Cb_Model.Text) ?? "").Trim();

            if (isChatVPet ? ChatVPetChatCore.BaseUrl(url) == null : !IsHttpUrl(url))
                return Reject(T("QuickSetup.InvalidUrl", "接口地址要以 http:// 或 https:// 开头。"));
            if (model.Length == 0)
                return Reject(T("QuickSetup.ModelRequired", "请选择或填写模型。"));

            if (isChatVPet)
                return QuickSetupService.BuildDraft(_settings!, Setting.ChannelKind.ChatVPet, null, url, ChatVPetKey, model);
            if (isLocal)
                return QuickSetupService.BuildDraft(_settings!, LocalKind, null, url, null, model);

            var draft = (Setting.OpenAINodeSetting)QuickSetupService.BuildDraft(
                _settings!, Setting.ChannelKind.OpenAIChat, SelectedPreset?.Name, url, ApiKey, model);

            // 自定义地址可能是不要密钥的本地转发，只有预设的服务商才强制要求
            if (SelectedPreset is not null && string.IsNullOrWhiteSpace(draft.ApiKey))
                return Reject(T("QuickSetup.KeyRequired", "请填写 API Key。"));

            return draft;
        }

        /// <summary>用真实请求试一次草稿，结果显示在面板里。</summary>
        public async Task<bool> TestAsync(Setting.ChannelNodeBase draft)
        {
            var core = _coreProvider?.Invoke();
            if (core is null)
            {
                ShowStatus(T("QuickSetup.CoreNotReady", "聊天服务还在启动，请稍后再试。"), false);
                return false;
            }

            ShowStatus(T("QuickSetup.Testing", "正在连接，请稍候…"), null);
            try
            {
                var result = await core.TestChannelAsync(draft);
                ShowStatus(result.Success
                        ? draft switch
                        {
                            Setting.ChatVPetNodeSetting { UsePlugin: true } => T("Channels.ChatVPet.Ready", "ChatVPetProcess 已就绪，未发送对话请求。"),
                            Setting.ChatVPetNodeSetting => T("Channels.ChatVPet.ModelFound", "已在模型列表中找到该模型，未发起推理。"),
                            _ => T("QuickSetup.TestOk", "连接成功！")
                        }
                        : string.Format(T("QuickSetup.TestFail", "连接失败：{0}"), result.Error),
                    result.Success);
                return result.Success;
            }
            catch (Exception ex)
            {
                ShowStatus(string.Format(T("QuickSetup.TestFail", "连接失败：{0}"), ex.Message), false);
                return false;
            }
        }

        /// <summary>
        /// 打开一键化本地部署。外层窗口的入口常驻，这时可能选着 LM Studio，地址和模型都要取 Ollama 的。
        /// 地址不对时在面板里说明原因并返回 false。
        /// </summary>
        public bool OpenLocalDeploy()
        {
            var ollama = LocalNode(Setting.ChannelKind.Ollama);
            var (url, model) = Rb_Ollama.IsChecked == true
                ? ((Tb_LocalUrl.Text ?? "").Trim(), Cb_LocalModel.Text)
                : (ollama.Endpoint ?? "", ollama.Model);

            if (url.Length > 0 && !IsHttpUrl(url))
            {
                ShowStatus(T("QuickSetup.InvalidUrl", "接口地址要以 http:// 或 https:// 开头。"), false);
                return false;
            }
#if VPET_AVALONIA
            winOllamaManager.Open(TopLevel.GetTopLevel(this) as Window, _settings!, url, model, ApplyOllamaChoice);
#else
            winOllamaManager.Open(Window.GetWindow(this), _settings!, url, model, ApplyOllamaChoice);
#endif
            return true;
        }

        public void RefreshLanguage()
        {
            _freeQuota.Refresh();
            _customPreset.Content = T("QuickSetup.CustomProvider", "自定义地址");
            if (_settings is not null) UpdateChatVPetFields();
            UpdateFreeInfo();
        }

        private Setting.ChannelNodeBase? Reject(string reason)
        {
            ShowStatus(reason, false);
            return null;
        }

        private async Task RefreshPresetsAsync()
        {
            ApiPresetData? presets;
            try
            {
                presets = await ApiPresetManager.GetPresetsAsync();
            }
            catch (Exception ex)
            {
                Logger.Log($"加载 API 预设失败: {ex.Message}");
                return;
            }
            if (presets is null) return;

            var url = ApiUrl;
            var wasCustom = ReferenceEquals(Cb_Preset.SelectedItem, _customPreset);
            _presets = presets;
            _loading = true;
            try
            {
                FillPresets();
                SelectPreset(url);
                if (wasCustom) Cb_Preset.SelectedItem = _customPreset;
                UpdateVisibility();
            }
            finally
            {
                _loading = false;
            }
        }

        private async Task RefreshFreeInfoAsync()
        {
            try
            {
                await FreeConfigManager.StartupDownload;
            }
            catch (Exception ex)
            {
                Logger.Log($"等待免费服务配置失败: {ex.Message}");
            }
            UpdateFreeInfo();
        }

        private void UpdateFreeInfo()
        {
            var info = "";
            try
            {
                var config = FreeConfigManager.GetChatConfig();
                if (config is not null)
                {
                    info = string.Join("\n", new[]
                    {
                        FreeConfigManager.GetDescription(config, Lang),
                        FreeConfigManager.GetProviderInfo(config, Lang)
                    }.Where(s => !string.IsNullOrWhiteSpace(s)));
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"读取免费服务说明失败: {ex.Message}");
            }
            Tb_FreeInfo.Text = info;
            SetVisible(Tb_FreeInfo, info.Length > 0);
        }

        private void FillPresets()
        {
            _customPreset.Content = T("QuickSetup.CustomProvider", "自定义地址");

            Cb_Preset.Items.Clear();
            foreach (var preset in (_presets?.Categories ?? new List<ApiPresetCategory>()).SelectMany(c => c.Presets))
                Cb_Preset.Items.Add(new ComboBoxItem { Content = preset.Name, Tag = preset });
            Cb_Preset.Items.Add(_customPreset);
        }

        /// <summary>选中地址对应的预设；空地址选第一项，匹配不上归到自定义地址。</summary>
        private void SelectPreset(string url)
        {
            var items = Cb_Preset.Items.OfType<ComboBoxItem>();
            Cb_Preset.SelectedItem = url.Length == 0
                ? items.First()
                : items.FirstOrDefault(i => i.Tag is ApiPresetItem p && IsSameUrl(p.Url, url)) ?? _customPreset;
            if (ReferenceEquals(Cb_Preset.SelectedItem, _customPreset) && url.Length > 0)
                Tb_Url.Text = url;
        }

        private void ApplyPresetModels()
        {
            if (SelectedPreset is not { } preset) return;
            Cb_Model.ItemsSource = preset.Models;
            Cb_Model.Text = preset.DefaultModel ?? preset.Models.FirstOrDefault() ?? "";
        }

        private Setting.ChannelNodeBase LocalNode(Setting.ChannelKind kind)
            => _settings!.EnumerateChannels().FirstOrDefault(c => c.Kind == kind) ?? Setting.CreateChannel(kind);

        private void LoadLocal(Setting.ChannelKind kind)
        {
            var node = LocalNode(kind);
            Tb_LocalUrl.Text = node.Endpoint ?? "";
            Cb_LocalModel.ItemsSource = null;
            Cb_LocalModel.Text = node.Model ?? "";
        }

        private void UpdateVisibility()
        {
            SetVisible(Panel_ChatVPet, Rb_ChatVPet.IsChecked == true);
            UpdateChatVPetFields();
            SetVisible(Panel_ApiKey, Rb_ApiKey.IsChecked == true);
            SetVisible(Panel_Local, Rb_Local.IsChecked == true);
            SetVisible(Panel_OllamaManager, Rb_Ollama.IsChecked == true);
            SetVisible(Panel_CustomUrl, ReferenceEquals(Cb_Preset.SelectedItem, _customPreset));

            var existing = QuickSetupService.FindExisting(_settings!, Setting.ChannelKind.OpenAIChat, ApiUrl);
            SetVisible(Tb_KeySaved, existing is Setting.OpenAINodeSetting { ApiKey.Length: > 0 });
        }

        private void UpdateChatVPetFields()
        {
            var legacy = UseChatVPetPlugin;
            Tb_ChatVPetHint.Text = legacy
                ? T("Channels.ChatVPet.Legacy", "旧插件模式仅支持 WPF。填写接口地址和模型即可改用直连。") + " " + T("Channels.ChatVPet.TestHint", "仅检查插件是否就绪，不发送对话请求。")
                : T("Channels.ChatVPet.DirectHint", "请先启动 ChatVPet 模型服务，填写实际地址和模型名。本机示例 http://127.0.0.1:8080/v1。仅文字主对话，服务方计费。测试只查询模型列表。");
            SetVisible(Panel_ChatVPetDirect, !legacy);
            var existing = QuickSetupService.FindExisting(_settings!, Setting.ChannelKind.ChatVPet, ChatVPetUrl);
            SetVisible(Tb_ChatVPetKeySaved, existing is Setting.ChatVPetNodeSetting { ApiKey.Length: > 0 });
        }

        private void ShowStatus(string? text, bool? ok)
        {
            Tb_Status.Text = text ?? "";
            SetVisible(Tb_Status, !string.IsNullOrEmpty(text));
            var resource = ok switch
            {
                true => "SuccessBrush",
                false => "ErrorBrush",
                _ => "SecondaryTextBrush"
            };
#if VPET_AVALONIA
            Tb_Status.Foreground = this.TryFindResource(resource, out var brush) ? brush as IBrush : null;
#else
            Tb_Status.Foreground = (Brush)FindResource(resource);
#endif
        }

#if VPET_AVALONIA
        private static void SetVisible(Control control, bool visible) => control.IsVisible = visible;
#else
        private static void SetVisible(UIElement control, bool visible) => control.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
#endif

        private void NotifyChanged()
        {
            if (_loading || _settings is null) return;
            _changed = true;
            ShowStatus(null, null);
            SelectionChanged?.Invoke();
        }

        private void Mode_Checked(object sender, RoutedEventArgs e)
        {
            if (_settings is null) return;
            if (sender is RadioButton { IsChecked: true })
            {
                UpdateVisibility();
                NotifyChanged();
            }
        }

        private void LocalKind_Checked(object sender, RoutedEventArgs e)
        {
            if (_settings is null || sender is not RadioButton { IsChecked: true }) return;
            LoadLocal(LocalKind);
            UpdateVisibility();
            NotifyChanged();
        }

        private void OllamaManager_Click(object sender, RoutedEventArgs e) => OpenLocalDeploy();

        private bool ApplyOllamaChoice(string model, string url)
        {
            Rb_Local.IsChecked = true;
            Rb_Ollama.IsChecked = true;
            Tb_LocalUrl.Text = url;
            Cb_LocalModel.Text = model;
            // 模型框只把键盘输入算作改动，回填要自己标记。NotifyChanged 会清状态，所以提示放在后面
            NotifyChanged();
            ShowStatus(string.Format(T("QuickSetup.OllamaChosen", "已选用 {0}，保存后生效。"), model), true);
            // 提示在表单最下面，这一步可能刚摊开，要等布局完才滚得过去
#if VPET_AVALONIA
            Dispatcher.UIThread.Post(() => Tb_Status.BringIntoView(), DispatcherPriority.Loaded);
#else
            Dispatcher.InvokeAsync(Tb_Status.BringIntoView, DispatcherPriority.Loaded);
#endif
            return true;
        }

        private void Preset_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading || _settings is null) return;
            ApplyPresetModels();
            UpdateVisibility();
            NotifyChanged();
        }

        private void Url_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_settings is null) return;
            UpdateVisibility();
            NotifyChanged();
        }

        private void Field_Changed(object sender, RoutedEventArgs e) => NotifyChanged();

        // 可编辑下拉首次显示时，内部文本框拿到初值也会冒泡 TextChanged，不能算用户改动
#if VPET_AVALONIA
        private void ModelText_Changed(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == ComboBox.TextProperty && sender is ComboBox { IsKeyboardFocusWithin: true })
                NotifyChanged();
        }
#else
        private void ModelText_Changed(object sender, TextChangedEventArgs e)
        {
            if (((ComboBox)sender).IsKeyboardFocusWithin) NotifyChanged();
        }

#endif

        private async void FetchModels_Click(object sender, RoutedEventArgs e)
        {
            var isChatVPet = ReferenceEquals(sender, Btn_FetchChatVPetModels);
            var isLocal = ReferenceEquals(sender, Btn_FetchLocalModels);
            var combo = isChatVPet ? Cb_ChatVPetModel : isLocal ? Cb_LocalModel : Cb_Model;
            var url = isChatVPet ? ChatVPetUrl : isLocal ? (Tb_LocalUrl.Text ?? "").Trim() : ApiUrl;

            if (!IsHttpUrl(url))
            {
                ShowStatus(T("QuickSetup.InvalidUrl", "接口地址要以 http:// 或 https:// 开头。"), false);
                return;
            }
            var core = _coreProvider?.Invoke();
            if (core is null)
            {
                ShowStatus(T("QuickSetup.CoreNotReady", "聊天服务还在启动，请稍后再试。"), false);
                return;
            }

            _fetchCts?.Cancel();
            _fetchCts = new CancellationTokenSource();
            var token = _fetchCts.Token;
            var kind = isChatVPet ? Setting.ChannelKind.ChatVPet : isLocal ? LocalKind : Setting.ChannelKind.OpenAIChat;
            var draft = QuickSetupService.BuildDraft(_settings!, kind, null, url, isChatVPet ? ChatVPetKey : isLocal ? null : ApiKey, null);

            var button = (Button)sender;
            button.IsEnabled = false;
            ShowStatus(T("QuickSetup.Fetching", "正在获取模型列表…"), null);
            try
            {
                var models = await core.FetchModelsAsync(draft, token);
                if (token.IsCancellationRequested) return;

                var current = combo.Text;
                combo.ItemsSource = models;
                combo.Text = string.IsNullOrWhiteSpace(current) && models.Count > 0 ? models[0] : current;
                ShowStatus(string.Format(T("QuickSetup.Fetched", "获取到 {0} 个模型"), models.Count), true);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                ShowStatus(string.Format(T("QuickSetup.FetchFail", "获取模型失败：{0}"), ex.Message), false);
            }
            finally
            {
                button.IsEnabled = true;
            }
        }

        private static bool IsHttpUrl(string url)
            => Uri.TryCreate(url, UriKind.Absolute, out var uri)
               && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

        private static bool IsSameUrl(string? a, string? b)
            => string.Equals((a ?? "").Trim().TrimEnd('/'), (b ?? "").Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }
}
