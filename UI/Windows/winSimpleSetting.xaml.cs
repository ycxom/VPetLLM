#if VPET_AVALONIA
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
#else
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
#endif
using VPetLLM.Utils.Localization;

namespace VPetLLM.UI.Windows
{
    /// <summary>
    /// 简易设置：只留下大多数人会用到的选项，其余都在完整设置里。
    /// 和完整窗口不同，这里是显式保存：新手更习惯"点保存才算数"。
    /// </summary>
    public partial class winSimpleSetting : Window
    {
        private readonly global::VPetLLM.VPetLLM _plugin;

        private global::VPetLLM.UI.Controls.QuickChannelPanel ChannelPanel
            => (global::VPetLLM.UI.Controls.QuickChannelPanel)Host_Channel.Child;

        private global::VPetLLM.UI.Controls.QuickProfilePanel ProfilePanel
            => (global::VPetLLM.UI.Controls.QuickProfilePanel)Host_Profile.Child;

        private global::VPetLLM.UI.Controls.QuickPluginPanel PluginPanel
            => (global::VPetLLM.UI.Controls.QuickPluginPanel)Host_Plugins.Child;

        private bool _pluginsLoaded;

        private string T(string path, string fallback)
            => LanguageHelper.Get(path, _plugin.Settings.Language, fallback);

#if VPET_AVALONIA
        public winSimpleSetting()
            : this(global::VPetLLM.VPetLLM.Instance ?? throw new InvalidOperationException("VPetLLM is not initialized."))
        {
        }
#endif

        public winSimpleSetting(global::VPetLLM.VPetLLM plugin)
        {
            _plugin = plugin;
            InitializeComponent();

            var settings = _plugin.Settings;
            ChannelPanel.Attach(settings, () => _plugin.ChatCore as RoutedChatCore);
            ChannelPanel.SelectionChanged += ShowChannelForm;
            ProfilePanel.Load(settings);
            PluginPanel.Attach(_plugin);
            PluginPanel.Changed += RefreshPluginSummary;

            Cb_EnableAction.IsChecked = settings.EnableAction;
            Cb_EnableBuy.IsChecked = settings.EnableBuy;
            Cb_ReadAloud.IsChecked = settings.TTS.IsEnabled;
            Cb_VoiceInput.IsChecked = settings.ASR.IsEnabled;
            Cb_ShowOnboardingOnStartup.IsChecked = settings.ShowOnboardingOnStartup;
            Cb_EnableRecords.IsChecked = settings.Records?.EnableRecords ?? true;

            var ttsPlugin = _plugin.IsVPetTTSPluginDetected;
            Cb_ReadAloud.IsEnabled = !ttsPlugin;
#if VPET_AVALONIA
            Tb_ReadAloudHint.IsVisible = ttsPlugin;
#else
            Tb_ReadAloudHint.Visibility = ttsPlugin ? Visibility.Visible : Visibility.Collapsed;
#endif
            RefreshHotkeyStatus();
            Activated += (_, _) => RefreshHotkeyStatus();

            RefreshOverview();
            RefreshPluginSummary();
            // 还没有能用的服务时直接摊开，保存就是在选服务，不能让用户对着折叠的卡片点保存
            if (ChannelPanel.NeedsApply)
#if VPET_AVALONIA
                Host_Channel.IsVisible = true;
#else
                Host_Channel.Visibility = Visibility.Visible;
#endif

#if VPET_AVALONIA
            Tabs.SelectionChanged += Tabs_SelectionChanged;
#endif
            Closed += (_, _) => _plugin.SimpleSettingWindow = null;
        }

        internal void RefreshHotkeyStatus() => Tb_VoiceInputHint.Text = HotkeyFeedback.VoiceHint(_plugin,
            T("QuickSetup.VoiceInputHint", "按一下 {0} 开始说话，再按一下结束。"));

        private void RefreshOverview()
        {
            var primary = QuickSetupService.GetPrimaryChannel(_plugin.Settings);
            Tb_ChannelSummary.Text = primary switch
            {
                null => T("QuickSetup.NoChannel", "还没有选择 AI 服务"),
                Setting.FreeNodeSetting => T("QuickSetup.FreeSummary", "免费服务"),
                Setting.ChatVPetNodeSetting => "ChatVPet",
                _ when !QuickSetupService.IsChannelConfigured(primary) => T("QuickSetup.NoChannel", "还没有选择 AI 服务"),
                _ => string.IsNullOrWhiteSpace(primary.Model) ? primary.Name : $"{primary.Name} · {primary.Model}"
            };
#if VPET_AVALONIA
            Panel_NotDefault.IsVisible = !(_plugin.IsVPetLLMDefaultPlugin());
#else
            Panel_NotDefault.Visibility = _plugin.IsVPetLLMDefaultPlugin() ? Visibility.Collapsed : Visibility.Visible;
#endif
        }

        private void RefreshPluginSummary()
        {
            Tb_PluginSummary.Text = string.Format(T("QuickSetup.PluginSummary", "已安装 {0} 个插件"),
                _plugin.Plugins.Count + _plugin.FailedPlugins.Count);
        }

        /// <summary>写回全部设置。校验不通过时什么都不改，让用户留在本页修正。</summary>
        private bool SaveAll()
        {
            var settings = _plugin.Settings;
            var oldProvider = settings.Provider;

            if (ChannelPanel.NeedsApply)
            {
                var draft = ChannelPanel.BuildDraft();
                if (draft is null)
                {
                    // 保存按钮在所有页共用，用户可能在别的页点的，不切回来就看不到错在哪
                    ShowChannelForm();
                    ShowStatus(T("QuickSetup.FixChannel", "AI 服务还没填好，请看上面的提示。"), false);
                    return false;
                }
                QuickSetupService.ApplyChannel(settings, draft);
            }

            ProfilePanel.Save(settings);
            settings.EnableAction = Cb_EnableAction.IsChecked == true;
            settings.EnableBuy = Cb_EnableBuy.IsChecked == true;
            settings.ShowOnboardingOnStartup = Cb_ShowOnboardingOnStartup.IsChecked == true;
            settings.Records ??= new Setting.RecordSettings();
            settings.Records.EnableRecords = Cb_EnableRecords.IsChecked == true;
            QuickSetupService.ApplyVoice(settings, Cb_ReadAloud.IsChecked == true, Cb_VoiceInput.IsChecked == true);

            _plugin.ApplyQuickSettings(oldProvider);

            ChannelPanel.Reload();
#if VPET_AVALONIA
            Host_Channel.IsVisible = false;
#else
            Host_Channel.Visibility = Visibility.Collapsed;
#endif
            RefreshOverview();
            return true;
        }

        private void ShowStatus(string text, bool ok)
        {
            Tb_Status.Text = text;
#if VPET_AVALONIA
            Tb_Status.Foreground = this.FindResource(ok ? "SuccessBrush" : "ErrorBrush") as IBrush;
#else
            Tb_Status.Foreground = (Brush)FindResource(ok ? "SuccessBrush" : "ErrorBrush");
#endif
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            if (SaveAll())
                ShowStatus(T("QuickSetup.Saved", "已保存"), true);
        }

        private void ShowChannelForm()
        {
            Tabs.SelectedItem = Tab_Channel;
#if VPET_AVALONIA
            Host_Channel.IsVisible = true;
#else
            Host_Channel.Visibility = Visibility.Visible;
#endif
        }

        // 部署窗口不挡这里：选用模型时面板可能还折叠着，也可能已切到别的页，由 SelectionChanged 摊开
        private void LocalDeploy_Click(object sender, RoutedEventArgs e)
        {
            if (!ChannelPanel.OpenLocalDeploy())
                ShowChannelForm();
        }

        private void ChangeChannel_Click(object sender, RoutedEventArgs e)
        {
#if VPET_AVALONIA
            Host_Channel.IsVisible = !Host_Channel.IsVisible;
#else
            Host_Channel.Visibility = Host_Channel.Visibility == Visibility.Visible
                ? Visibility.Collapsed
                : Visibility.Visible;
#endif
        }

        private async void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // 页内 ComboBox 的 SelectionChanged 也会冒泡到这里。
            if (sender is not TabControl tabs || !ReferenceEquals(e.Source, tabs)
                || Tab_Plugins is null || !ReferenceEquals(tabs.SelectedItem, Tab_Plugins) || _pluginsLoaded)
                return;
            _pluginsLoaded = true;
            await PluginPanel.RefreshAsync();
        }

        private void SetDefault_Click(object sender, RoutedEventArgs e)
        {
            if (_plugin.SetAsDefaultChatPlugin())
            {
                RefreshOverview();
                ShowStatus(T("QuickSetup.SetDefaultOk", "设置好了，现在可以和桌宠聊天了。"), true);
            }
            else
            {
                ShowStatus(T("QuickSetup.SetDefaultFail", "没能自动设置。请打开桌宠的设置，在“聊天设置”里选择自定义接口并选中 VPetLLM。"), false);
            }
        }

        private void Advanced_Click(object sender, RoutedEventArgs e)
        {
            // 离开前先保存，别把用户刚填的内容悄悄丢掉；填错了就留在本页
            if (!SaveAll()) return;
            Close();
            _plugin.SwitchSettingsMode(simple: false);
        }

        // 记忆和聊天记录直接读写数据库，和设置里的保存无关，不用先保存
        private void ViewMemory_Click(object sender, RoutedEventArgs e)
        {
            new winRecordEditor(_plugin).Show();
        }

        private void ViewHistory_Click(object sender, RoutedEventArgs e)
        {
            if (_plugin.ChatCore is null)
            {
                ShowStatus(T("QuickSetup.NoChatCore", "AI 服务还没准备好，先在“AI 服务”页选好并保存。"), false);
                return;
            }
            new winContextEditor(_plugin).Show();
        }

        // 和完整设置的“清空上下文”一致：长上下文模式下总结和重要记忆跟着清
#if VPET_AVALONIA
        private async void ClearHistory_Click(object sender, RoutedEventArgs e)
#else
        private void ClearHistory_Click(object sender, RoutedEventArgs e)
#endif
        {
#if VPET_AVALONIA
            if (!await NativeSettingsConfirm.ShowAsync(this,
                T("LLM_Settings.ClearContextConfirm", "确认清空聊天上下文？这将同时清空所有聊天历史和溢出总结记忆。"),
                T("LLM_Settings.ClearContext", "清空上下文"))) return;
#else
            var confirm = MessageBox.Show(this,
                T("LLM_Settings.ClearContextConfirm", "确认清空聊天上下文？这将同时清空所有聊天历史和溢出总结记忆。"),
                T("LLM_Settings.ClearContext", "清空上下文"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
#endif

            _plugin.ChatCore?.ClearContext();
            if (_plugin.Settings.OverflowMode == Setting.ContextOverflowMode.Overflow)
            {
                (_plugin.ChatCore as ChatCoreBase)?.OverflowManager?.ClearAll();
                _plugin.ChatCore?.RecordManager?.ClearAllRecords();
            }
            ShowStatus(T("QuickSetup.HistoryCleared", "聊天记录已清空。"), true);
        }

        private void Onboarding_Click(object sender, RoutedEventArgs e)
        {
            if (!SaveAll()) return;
            Close();
            _plugin.ShowOnboarding(firstRun: false);
        }
    }
}
