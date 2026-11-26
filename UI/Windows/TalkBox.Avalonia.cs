#if VPET_AVALONIA
using VPet_Simulator.Core.MutiPlatform.Display;

namespace VPetLLM.UI.Windows;

public partial class TalkBox
{
    private MessageBar? _thinkingBar;
    private CancellationToken _thinkingBubbleToken;
    private string? _thinkingBubbleText;

    private void ShowBubble(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        _plugin.MW.Main.Say(text);
    }

    private void ShowThinkingBubble(string text, CancellationToken cancellationToken)
    {
        UiDispatcher.Invoke(() =>
        {
            if (cancellationToken.IsCancellationRequested) return;

            var msgBar = _plugin.MW.Main.MsgBar;
            if (msgBar is not MessageBar bar)
            {
                msgBar?.Show(_plugin.MW.Core.Save!.Name, text);
                return;
            }

            if (!ReferenceEquals(_thinkingBar, bar) || _thinkingBubbleToken != cancellationToken || !bar.IsVisible)
            {
                // Use the host to set up the bubble, then update the thinking text directly.
                bar.Show(_plugin.MW.Core.Save!.Name, string.Empty);
                bar.ShowTimer.Stop();
                _thinkingBar = bar;
                _thinkingBubbleToken = cancellationToken;
            }
            _thinkingBubbleText = text;
            bar.TText.Text = text;
        });
    }

    private void EndThinkingBubble()
    {
        UiDispatcher.Invoke(() =>
        {
            if (!_thinkingBubbleToken.IsCancellationRequested) return;

            var bar = _thinkingBar;
            var text = _thinkingBubbleText;
            _thinkingBar = null;
            _thinkingBubbleText = null;
            _thinkingBubbleToken = default;

            // The reply may already own this same MessageBar.
            if (bar?.IsVisible == true && !bar.ShowTimer.Enabled && bar.TText.Text == text)
                bar.CloseTimer.Start();
        });
    }

    private void CloseBubbleAndRestoreAnimation()
    {
        UiDispatcher.Invoke(() =>
        {
            var main = _plugin.MW.Main;
            var msgBar = main.MsgBar;
            if (msgBar is MessageBar bar && bar.IsVisible)
            {
                // ForceClose disposes the timer needed by later replies in this host version.
                bar.ShowTimer.Stop();
                bar.EndTimer.Stop();
                bar.CloseTimer.Start();
            }
            else if (msgBar is not null)
            {
                msgBar.IsVisible = false;
            }

            RestoreAnimationToNormal(main);
        });
    }
}
#endif
