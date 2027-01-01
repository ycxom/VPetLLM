using System.Net.Http;
using System.Threading;
#if VPET_AVALONIA
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
#else
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
#endif
using VPetLLM.UI.Controls;
using VPetLLM.Utils.Localization;

namespace VPetLLM.UI.Windows;

// Both settings panels use this non-modal window. No channel is enabled or edited here.
internal sealed class winChannelQuota : Window
{
    private readonly Setting settings;
    private readonly RoutedChatCore? chat;
    private readonly object? plugin;
    private readonly ComboBox channels = new() { HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 34 };
    private readonly ComboBox paths = new() { HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 34 };
    private readonly TextBlock balance = Label(26);
    private readonly TextBlock detail = Label();
    private readonly TextBlock usage = Label();
    private readonly TextBlock endpointLabel = Label();
    private readonly TextBlock status = Label();
    private readonly StackPanel remote = new();
    private readonly Button query = new() { Padding = new Thickness(16, 8, 16, 8), HorizontalAlignment = HorizontalAlignment.Right };
    private CancellationTokenSource? pending;
    private Uri? endpoint;
    private Setting.ChannelNodeBase? Selected => (channels.SelectedItem as ComboBoxItem)?.Tag as Setting.ChannelNodeBase;

    private string T(string key, string fallback) => LanguageHelper.Get("Channels.Quota." + key, settings.Language ?? "zh-hans", fallback);
    private static TextBlock Label(int size = 14) => new()
    {
        TextWrapping = TextWrapping.Wrap, FontSize = size, Margin = new Thickness(0, 4, 0, 6)
    };

    public static void Open(Window? owner, Setting settings, RoutedChatCore? core, Setting.ChannelNodeBase? selected)
    {
        var window = new winChannelQuota(settings, core, selected);
#if VPET_AVALONIA
        if (owner != null) window.Show(owner);
        else window.Show();
#else
        window.Owner = owner;
        window.Show();
#endif
    }

    internal winChannelQuota(Setting settings, RoutedChatCore? core, Setting.ChannelNodeBase? selected)
    {
        this.settings = settings;
        chat = core ?? VPetLLM.Instance?.ChatCore as RoutedChatCore;
        plugin = core != null ? core.ChatVPetForQuota() : ChatVPetBackend.FindForQuota(VPetLLM.Instance?.MW);
        Title = T("Title", "额度查询");
        Width = 500; Height = 520; MinWidth = 340; MinHeight = 340;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(22, 16, 22, 18) };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var heading = Label();
        heading.Text = T("Channel", "渠道");
        AutomationProperties.SetName(channels, heading.Text);
        panel.Children.Add(heading);
        panel.Children.Add(channels);
        var summary = new StackPanel();
        var remaining = Label();
        remaining.Text = T("Remaining", "剩余额度");
        summary.Children.Add(remaining);
#if VPET_AVALONIA
        balance.FontWeight = FontWeight.SemiBold;
#else
        balance.FontWeight = FontWeights.SemiBold;
#endif
        summary.Children.Add(balance);
        summary.Children.Add(detail);
        panel.Children.Add(new Border { Child = summary, Padding = new Thickness(16, 10, 16, 10),
            Margin = new Thickness(0, 16, 0, 8), CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(26, 30, 132, 213)) });
        panel.Children.Add(usage);
        panel.Children.Add(remote);
        remote.Margin = new Thickness(0, 8, 0, 0);
        remote.Children.Add(endpointLabel);
        AutomationProperties.SetName(paths, T("Path", "额度接口"));
        remote.Children.Add(paths);
        query.Margin = new Thickness(0, 12, 0, 6);
        query.Content = T("Query", "查询服务商");
        panel.Children.Add(query);
        panel.Children.Add(status);
        var nodes = settings.EnumerateChannels();
        selected ??= QuickSetupService.GetPrimaryChannel(settings);
        // A loaded ChatVPetProcess is also a source when no legacy routing node was configured.
        if ((plugin != null || selected is Setting.ChatVPetNodeSetting { UsePlugin: true }) && !nodes.Any(IsPlugin))
            nodes.Add(new Setting.ChatVPetNodeSetting());
        if (!nodes.Any(n => n is Setting.FreeNodeSetting)) nodes.Add(new Setting.FreeNodeSetting());
        foreach (var node in nodes)
        {
            var name = IsPlugin(node) ? "ChatVPetProcess" : ChannelRow.TypeLabel(node.Kind);
            if (!IsPlugin(node) && !string.IsNullOrWhiteSpace(node.Name) && node.Name != name) name += "   ·   " + node.Name;
            if (node.Id > 0) name += $"   #{node.Id}";
            var row = new ComboBoxItem { Tag = node, Content = name };
            channels.Items.Add(row);
        }
        channels.SelectionChanged += (_, _) => LoadSource();
        paths.SelectionChanged += (_, _) => ResetRemote();
        query.Click += async (_, _) => await QueryAsync();
        var index = selected == null ? -1 : nodes.IndexOf(selected);
        if (index < 0 && selected is Setting.FreeNodeSetting) index = nodes.FindIndex(n => n is Setting.FreeNodeSetting);
        if (index < 0 && selected is Setting.ChatVPetNodeSetting { UsePlugin: true }) index = nodes.FindIndex(IsPlugin);
        channels.SelectedIndex = Math.Max(0, index);
        KeyDown += (_, e) => { if (e.Key == Key.Escape && !channels.IsDropDownOpen && !paths.IsDropDownOpen) Close(); };
        FreeChatQuota.Changed += OnFreeChanged;
        Closed += (_, _) => { FreeChatQuota.Changed -= OnFreeChanged; Cancel(); };
    }

    private static bool IsPlugin(Setting.ChannelNodeBase node) => node is Setting.ChatVPetNodeSetting { UsePlugin: true };

    private void OnFreeChanged()
    {
        void Refresh() { if (Selected is Setting.FreeNodeSetting) RenderFree(); }
#if VPET_AVALONIA
        Dispatcher.UIThread.Post(Refresh);
#else
        Dispatcher.BeginInvoke(new Action(Refresh));
#endif
    }

    private void Cancel()
    {
        pending?.Cancel();
        pending = null;
    }

    private void Render(ChannelBalance? result)
    {
        string Amount(decimal? value) => value is decimal n ? $"{n:#,0.############################} {result!.Unit}".TrimEnd() : T("Unknown", "未知");
        balance.Text = result?.Unlimited == true ? T("Unlimited", "未设上限") : Amount(result?.Remaining);
        var lines = new List<string>();
        if (result?.Limit != null) lines.Add(T("Limit", "上限") + "  " + Amount(result.Limit));
        if (result?.Used != null) lines.Add(T("Used", "已用") + "  " + Amount(result.Used));
        if (result?.Reset is { } reset) lines.Add(T("Reset", "重置") + $"  {reset.ToLocalTime():yyyy-MM-dd HH:mm zzz}");
        detail.Text = string.Join("   ·   ", lines);
    }

    private void RenderFree()
    {
        var current = FreeChatQuota.Current;
        Render(new(current?.Remaining, "tokens", current?.Limit, Reset: current?.ResetAt));
    }

    private void LoadSource()
    {
        Cancel();
        endpoint = null;
        paths.Items.Clear();
        Render(null);
        usage.Text = status.Text = endpointLabel.Text = "";
        query.IsEnabled = false;
        query.Content = T("Query", "查询服务商");
#if VPET_AVALONIA
        remote.IsVisible = false;
#else
        remote.Visibility = Visibility.Collapsed;
#endif
        if (Selected is not { } node) return;
        if (node is Setting.FreeNodeSetting)
        {
            RenderFree();
            query.Content = T("RefreshFree", "刷新额度");
            query.IsEnabled = chat != null;
            status.Text = T("FreeSource", "Free 余额和上限由服务器提供，对话后自动更新。");
            return;
        }
        if (IsPlugin(node))
        {
            try
            {
                if (plugin != null)
                {
                    if (ChatVPetBackend.TotalUsage(plugin) is long count)
                        usage.Text = T("Plugin", "ChatVPetProcess 累计用量") + $"  {count:N0} tokens";
                    endpoint = ChannelQuota.Endpoint(ChatVPetBackend.QuotaEndpoint(plugin));
                }
            }
            catch (Exception) { /* Plugin settings may be unavailable during host startup. */ }
            if (plugin == null) { status.Text = T("Missing", "请在 WPF 宿主中启用 ChatVPetProcess 并重启桌宠。"); return; }
        }
        else
        {
            usage.Text = T("Local", "本机该渠道累计用量") + $"  {node.Stats?.TotalTokens ?? 0:N0} tokens";
            var keys = node switch { Setting.OpenAINodeSetting o => o.ApiKey, Setting.GeminiNodeSetting g => g.ApiKey, _ => null };
            if (!string.IsNullOrWhiteSpace(keys) && RoutedChatCore.FirstKey(keys) != keys.Trim())
                usage.Text += "\n" + T("FirstKey", "此渠道有多个密钥，只查询第一把。");
            endpoint = ChannelQuota.Endpoint(node.Endpoint);
        }
        if (endpoint == null) { status.Text = T("Invalid", "请检查渠道地址。仅支持 HTTPS 或本机 HTTP，地址不能带查询参数。"); return; }
#if VPET_AVALONIA
        remote.IsVisible = true;
#else
        remote.Visibility = Visibility.Visible;
#endif
        endpointLabel.Text = "GET  " + endpoint.GetLeftPart(UriPartial.Authority);
        foreach (var path in ChannelQuota.Paths(endpoint)) paths.Items.Add(path);
        paths.SelectedIndex = 0;
    }

    private void ResetRemote()
    {
        Cancel();
        Render(null);
        query.IsEnabled = paths.SelectedItem != null;
        status.Text = T("Hint", "选择服务商支持的接口。查询只使用此渠道的凭据，不发送对话。");
    }

    private async Task QueryAsync()
    {
        if (pending != null || Selected is not { } node) return;
        var path = paths.SelectedItem as string;
        if (node is Setting.FreeNodeSetting ? chat == null : endpoint == null || path == null) return;
        using var request = new CancellationTokenSource();
        pending = request;
        query.IsEnabled = false;
        if (node is not Setting.FreeNodeSetting) Render(null);
        status.Text = T("Loading", "正在查询…");
        try
        {
            if (node is Setting.FreeNodeSetting free)
            {
                request.CancelAfter(TimeSpan.FromSeconds(15));
                await chat!.RefreshFreeQuotaAsync(free, request.Token);
                if (pending != request) return;
                RenderFree();
                status.Text = T("Updated", "服务商返回") + $"  {DateTime.Now:T}";
                return;
            }
            var result = IsPlugin(node)
                ? await ChatVPetBackend.QueryQuotaAsync(plugin!, endpoint!, path!, request.Token)
                : await ChannelQuota.QueryAsync(settings, node, endpoint!, path!, request.Token);
            if (pending != request) return;
            Render(result);
            status.Text = result == null ? T("Unsupported", "该接口未返回可识别的额度，请查看服务商后台。")
                : T("Updated", "服务商返回") + $"  {DateTime.Now:T}";
        }
        catch (Exception ex) when (pending == request)
        {
            status.Text = ex switch
            {
                OperationCanceledException => T("Timeout", "查询超时，请稍后重试。"),
                _ when node is Setting.FreeNodeSetting => T("FreeFailed", "未能获取最新额度，请稍后重试。"),
                System.Text.Json.JsonException => T("Unsupported", "该接口未返回可识别的额度，请查看服务商后台。"),
                _ => (ex is HttpRequestException { StatusCode: { } code } ? $"HTTP {(int)code}  " : "") +
                    T("Failed", "查询失败，请检查接口、密钥权限和网络。")
            };
        }
        catch (Exception) when (pending != request) { /* The window closed or selection changed. */ }
        finally
        {
            if (pending == request) { pending = null; query.IsEnabled = true; }
        }
    }
}
