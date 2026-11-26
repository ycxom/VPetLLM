#if VPET_AVALONIA
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using VPetLLM.Utils.Localization;

namespace VPetLLM.UI.Controls;

public static class TalkBoxInterruptButton
{
    private static VPetLLM? _plugin;
    private static Windows.TalkBox? _talkBox;
    private static IDisposable? _contentOverride;
    private static IDisposable? _toolTipOverride;

    public static void Attach(VPetLLM plugin) => Dispatcher.UIThread.Invoke(() =>
    {
        _plugin = plugin;
        RefreshCore();
    });

    public static void Detach() => Dispatcher.UIThread.Invoke(() =>
    {
        Unhook();
        _plugin = null;
    });

    public static void Refresh()
    {
        if (Dispatcher.UIThread.CheckAccess())
            RefreshCore();
        else
            Dispatcher.UIThread.Post(RefreshCore, DispatcherPriority.Background);
    }

    private static void RefreshCore()
    {
        var currentTalkBox = _plugin?.TalkBox;
        if (!ReferenceEquals(_talkBox, currentTalkBox))
        {
            Unhook();
            if (currentTalkBox is not null)
            {
                _talkBox = currentTalkBox;
                _talkBox.btnSend.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
                _talkBox.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
            }
        }

        if (_talkBox is null) return;
        if (_plugin?.FloatingSidebarManager?.IsBusy == true)
        {
            // The temporary value sits above the host's localization binding.
            _contentOverride ??= _talkBox.btnSend.SetValue(ContentControl.ContentProperty,
                Localize("TalkBox.Interrupt", "中断"), BindingPriority.Animation);
            _toolTipOverride ??= _talkBox.btnSend.SetValue(ToolTip.TipProperty,
                Localize("FloatingSidebar.Interrupt", "点击中断"), BindingPriority.Animation);
        }
        else
        {
            RestoreAppearance();
        }
    }

    private static void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_contentOverride is null || !e.GetCurrentPoint(_talkBox!.btnSend).Properties.IsLeftButtonPressed)
            return;

        e.Handled = true;
        TriggerInterrupt();
    }

    private static void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_contentOverride is null) return;

        bool sendShortcut = e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool activateButton = ReferenceEquals(e.Source, _talkBox!.btnSend) && (e.Key is Key.Enter or Key.Space);
        if (!sendShortcut && !activateButton) return;

        e.Handled = true;
        TriggerInterrupt();
    }

    private static void TriggerInterrupt()
    {
        try
        {
            _plugin?.InterruptCurrentResponse();
            RestoreAppearance();
        }
        catch (Exception ex)
        {
            Logger.Log($"TalkBoxInterruptButton: 处理中断请求失败: {ex.Message}");
        }
    }

    private static void Unhook()
    {
        RestoreAppearance();
        if (_talkBox is null) return;
        _talkBox.btnSend.RemoveHandler(InputElement.PointerPressedEvent, OnPointerPressed);
        _talkBox.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
        _talkBox = null;
    }

    private static void RestoreAppearance()
    {
        _contentOverride?.Dispose();
        _toolTipOverride?.Dispose();
        _contentOverride = null;
        _toolTipOverride = null;
    }

    private static string Localize(string key, string fallback)
    {
        var text = LocalizationService.Instance[key];
        return string.IsNullOrWhiteSpace(text) ? fallback : text;
    }
}
#endif
