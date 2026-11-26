#if VPET_AVALONIA
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Controls.Primitives;
#else
using System.Windows;
using System.Windows.Controls;
#endif
using VPetLLM.Utils.Localization;

namespace VPetLLM.UI.Controls
{
    public partial class TouchFeedbackSettingsControl : UserControl
    {
        private readonly VPetLLM? _plugin;

#if VPET_AVALONIA
        public TouchFeedbackSettingsControl()
        {
            InitializeComponent();
        }

        public TouchFeedbackSettingsControl(VPetLLM plugin) : this()
        {
            _plugin = plugin;
#else
        public TouchFeedbackSettingsControl(VPetLLM plugin)
        {
            _plugin = plugin;
            InitializeComponent();
#endif
            LoadSettings();
            UpdateLanguage();
        }

        private void LoadSettings()
        {
            var settings = _plugin?.Settings.TouchFeedback;
            if (settings is null) return;
            EnableTouchFeedbackCheckBox.IsChecked = settings.EnableTouchFeedback;
            TouchCooldownSlider.Value = settings.TouchCooldown;
            UpdateCooldownText();

            // 根据主开关状态控制详细设置面板
            UpdateDetailSettingsVisibility(settings.EnableTouchFeedback);
        }

        private void UpdateLanguage()
        {
            var langCode = _plugin?.Settings.Language;

            // 更新界面文本
            EnableTouchFeedbackCheckBox.Content = LanguageHelper.Get("TouchFeedback.Enable", langCode, "身体交互反馈");

            // 更新说明文本
            var descriptionTextBlock = DescriptionTextBlock;
            if (descriptionTextBlock is not null)
            {
                descriptionTextBlock.Text = LanguageHelper.Get("TouchFeedback.EnableDescription", langCode,
                    "启用后，触摸VPet的头部或身体时会触发智能反馈");
            }

            // 更新冷却时间标签
            var cooldownLabel = CooldownLabel;
            if (cooldownLabel is not null)
            {
                cooldownLabel.Text = LanguageHelper.Get("TouchFeedback.TouchCooldown", langCode, "触摸冷却时间");
            }

            // 更新说明文本
            var cooldownDescription = CooldownDescription;
            if (cooldownDescription is not null)
            {
                cooldownDescription.Text = LanguageHelper.Get("TouchFeedback.CooldownDescription", langCode,
                    "冷却时间可防止过于频繁的交互，建议设置在1-3秒之间。");
            }
        }

        private void UpdateCooldownText()
        {
            var langCode = _plugin?.Settings.Language;
            var unit = LanguageHelper.Get("TouchFeedback.CooldownUnit", langCode, "ms");
            TouchCooldownValueText.Text = $"{TouchCooldownSlider.Value:F0}{unit}";
        }

#if VPET_AVALONIA
        private void EnableTouchFeedbackCheckBox_IsCheckedChanged(object sender, RoutedEventArgs e)
        {
            if (_plugin is null || sender is not CheckBox checkBox) return;
            var enabled = checkBox.IsChecked == true;
            _plugin.Settings.TouchFeedback.EnableTouchFeedback = enabled;
            UpdateDetailSettingsVisibility(enabled);
            Logger.Log(enabled ? "身体交互反馈已启用" : "身体交互反馈已禁用");
        }
#else
        private void EnableTouchFeedbackCheckBox_Checked(object sender, RoutedEventArgs e)
        {
            _plugin!.Settings.TouchFeedback.EnableTouchFeedback = true;
            UpdateDetailSettingsVisibility(true);
            Logger.Log("身体交互反馈已启用");
        }

        private void EnableTouchFeedbackCheckBox_Unchecked(object sender, RoutedEventArgs e)
        {
            _plugin!.Settings.TouchFeedback.EnableTouchFeedback = false;
            UpdateDetailSettingsVisibility(false);
            Logger.Log("身体交互反馈已禁用");
        }

#endif

        /// <summary>
        /// 根据主开关状态更新详细设置面板的可见性和启用状态
        /// </summary>
        private void UpdateDetailSettingsVisibility(bool isEnabled)
        {
            if (DetailSettingsPanel is not null)
            {
                DetailSettingsPanel.IsEnabled = isEnabled;
                DetailSettingsPanel.Opacity = isEnabled ? 1.0 : 0.5;
            }
        }

#if VPET_AVALONIA
        private void TouchCooldownSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
#else
        private void TouchCooldownSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
#endif
        {
            if (TouchCooldownValueText is not null)
            {
                var value = (int)e.NewValue;
                if (_plugin is not null) _plugin.Settings.TouchFeedback.TouchCooldown = value;
                UpdateCooldownText();
            }
        }

        /// <summary>
        /// 公共方法，供外部调用以刷新语言
        /// </summary>
        public void RefreshLanguage()
        {
            // 强制刷新语言设置
            UpdateLanguage();
            // 同时更新冷却时间文本
            UpdateCooldownText();
        }
    }
}