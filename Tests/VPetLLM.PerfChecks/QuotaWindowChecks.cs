#if !WINDOWS
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Themes.Simple;
using Avalonia.Threading;
using VPetLLM.UI.Controls;

namespace VPetLLM.PerfChecks;

internal static class QuotaWindowChecks
{
    public static int Run()
    {
        AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
        Application.Current!.Styles.Add(new SimpleTheme());
        var settings = (Setting)RuntimeHelpers.GetUninitializedObject(typeof(Setting));
        settings.Language = "zh-hans";
        settings.Free = new();
        settings.AddChannel(new Setting.FreeNodeSetting());
        settings.ChatVPetNodes = [new Setting.ChatVPetNodeSetting { ApiUrl = "http://localhost:8080/v1", ApiKey = "not-visible" }];
        var manager = new ChannelManagerView();
        manager.Attach(settings, () => null, () => { });
        var quick = new QuickChannelPanel();
        typeof(QuickChannelPanel).GetField("_settings", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(quick, settings);
        quick.Reload();
        foreach (var view in new UserControl[] { manager, quick })
        {
            var owner = new Window { Content = view, Width = 720, Height = 650 };
            owner.Show();
            Dispatcher.UIThread.RunJobs();
            var button = view.GetLogicalDescendants().OfType<Button>().Single(b => b.Content as string == "额度查询");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var dialog = owner.OwnedWindows.Single(w => w.Title == "额度查询");
            var controls = dialog.GetLogicalDescendants().ToList();
            var selectors = controls.OfType<ComboBox>().ToArray();
            selectors[0].SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            var query = controls.OfType<Button>().Single(b => b.Content as string == "查询服务商");
            if (!query.IsEffectivelyVisible || !query.IsEnabled || selectors[1].SelectedItem as string != "/v1/quota" ||
                controls.OfType<TextBlock>().Any(t => t.Text?.Contains("not-visible") == true)) throw new Exception("Unexpected direct query UI");
            selectors[0].SelectedIndex = 0;
            if (!query.IsEffectivelyVisible || query.IsEnabled || query.Content as string != "刷新额度" || selectors[1].IsEffectivelyVisible ||
                !controls.OfType<TextBlock>().Any(t => t.Text == "未知") ||
                controls.OfType<TextBlock>().Any(t => t.Text?.Contains("缓存") == true || t.Text?.Contains("上限  ") == true))
                throw new Exception("Unsynced Free must not show a default limit or billing details");
            if (view == quick)
            {
                var quota = typeof(Setting).Assembly.GetType("VPetLLM.Core.Providers.Chat.FreeChatQuota")!;
                var apply = quota.GetMethod("ReadFrame", BindingFlags.Static | BindingFlags.NonPublic)!;
                var offset = TimeSpan.FromHours(8);
                var reset = new DateTimeOffset(DateTimeOffset.UtcNow.ToOffset(offset).Date.AddDays(1), offset).ToUnixTimeSeconds();
                foreach (long limit in new long[] { 17, 104729 })
                {
                    var frame = System.Text.Json.JsonSerializer.SerializeToElement(new { limit, remaining = limit - 18, reset });
                    apply.Invoke(null, [0UL, frame]);
                    Dispatcher.UIThread.RunJobs();
                    var labels = controls.OfType<TextBlock>().Select(t => t.Text).ToList();
                    if (!labels.Contains($"{limit-18:N0} tokens") || !labels.Any(s => s?.Contains($"{limit:N0} tokens") == true))
                        throw new Exception("Free balance and limit must update together");
                }
            }
            dialog.Close();
            owner.Close();
            Console.WriteLine("Avalonia quota window OK: " + view.GetType().Name);
        }
        return 0;
    }
}
#endif
