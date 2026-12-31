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
            var query = controls.OfType<Button>().Single(b => b.Content as string == "查询服务商");
            selectors[0].SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            if (!query.IsEffectivelyVisible || !query.IsEnabled || selectors[1].SelectedItem as string != "/v1/quota" ||
                controls.OfType<TextBlock>().Any(t => t.Text?.Contains("not-visible") == true)) throw new Exception("Unexpected direct query UI");
            selectors[0].SelectedIndex = 0;
            if (query.IsEffectivelyVisible || query.IsEnabled || !controls.OfType<TextBlock>().Any(t => t.Text?.Contains("UTC+8") == true))
                throw new Exception("Free must use local settlement only");
            dialog.Close();
            owner.Close();
            Console.WriteLine("Avalonia quota window OK: " + view.GetType().Name);
        }
        return 0;
    }
}
#endif
