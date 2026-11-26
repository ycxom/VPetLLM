using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using VPetLLM.Utils.Localization;

namespace VPetLLM.UI.Windows;

internal static class NativeSettingsConfirm
{
    public static Task<bool> ShowAsync(Window owner, string text, string title)
    {
        var language = LocalizationService.Instance.LangCode;
        var yes = new Button { Content = LanguageHelper.Get("Yes", language, "Yes"), MinWidth = 84 };
        var no = new Button { Content = LanguageHelper.Get("No", language, "No"), MinWidth = 84, IsDefault = true, IsCancel = true };
        var dialog = CreateDialog(text, title, yes, no);
        yes.Click += (_, _) => dialog.Close(true);
        no.Click += (_, _) => dialog.Close(false);
        return dialog.ShowDialog<bool>(owner);
    }

    public static Task ShowNoticeAsync(Window owner, string text, string title)
    {
        var language = LocalizationService.Instance.LangCode;
        var ok = new Button { Content = LanguageHelper.Get("OK", language, "OK"), MinWidth = 84, IsDefault = true, IsCancel = true };
        var dialog = CreateDialog(text, title, ok);
        ok.Click += (_, _) => dialog.Close();
        return dialog.ShowDialog(owner);
    }

    private static Window CreateDialog(string text, string title, params Button[] buttons)
    {
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8
        };
        actions.Children.AddRange(buttons);

        return new Window
        {
            Title = title,
            Width = 430,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 18,
                Children =
                {
                    new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                    actions
                }
            }
        };
    }
}
