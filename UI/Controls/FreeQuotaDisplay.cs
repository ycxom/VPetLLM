#if VPET_AVALONIA
using Avalonia.Controls;
using Avalonia.Threading;
#else
using System.Windows.Controls;
#endif
using VPetLLM.Core.Providers.Chat;
using VPetLLM.Utils.Localization;

namespace VPetLLM.UI.Controls;

internal sealed class FreeQuotaDisplay
{
    private readonly Func<string> _language;
    private readonly TextBlock[] _labels;

    public FreeQuotaDisplay(UserControl owner, Func<string> language, params TextBlock[] labels)
    {
        _language = language;
        _labels = labels;

        void OnChanged()
        {
#if VPET_AVALONIA
            Dispatcher.UIThread.Post(Refresh);
#else
            owner.Dispatcher.BeginInvoke(new Action(Refresh));
#endif
        }

        owner.Loaded += (_, _) =>
        {
            FreeChatQuota.Changed += OnChanged;
            Refresh();
        };
        owner.Unloaded += (_, _) => FreeChatQuota.Changed -= OnChanged;
    }

    public void Refresh()
    {
        var language = _language();
        string T(string key, string fallback) => LanguageHelper.Get("Channels.Free." + key, language, fallback);

        var remaining = FreeChatQuota.Remaining;
        var limit = FreeChatQuota.Limit.ToString("N0");
        var balance = remaining switch
        {
            null => string.Format(T("Unknown", "Free 今日剩余未知，对话后更新（每日上限 {0} tokens）"), limit),
            <= 0 => string.Format(T("Exhausted", "Free 今日额度已用尽（剩余 {0} / {1} tokens）"), remaining.Value.ToString("#,0.##"), limit),
            _ => string.Format(T("Remaining", "Free 今日剩余 {0} / {1} tokens"), remaining.Value.ToString("#,0.##"), limit)
        };
        var reset = FreeChatQuota.ResetAt is { } at
            ? string.Format(T("ResetAt", "{0}（UTC+8）重置"), at.ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm"))
            : T("ResetDaily", "每日 00:00（UTC+8）重置");
        var text = $"{balance} · {reset}";
        foreach (var label in _labels) label.Text = text;
    }
}
