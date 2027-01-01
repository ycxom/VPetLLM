using VPetLLM.Utils.Localization;

namespace VPetLLM.UI.Windows;

internal static class HotkeyFeedback
{
    public static string VoiceHint(VPetLLM plugin, string instruction)
    {
        var voice = plugin.Settings.ASR;
        var shortcut = string.IsNullOrEmpty(voice.HotkeyModifiers) ? voice.HotkeyKey : $"{voice.HotkeyModifiers}+{voice.HotkeyKey}";
        // 新手引导会先展示操作说明，点完成后才会启用语音并申请注册。
        if (voice.IsEnabled && plugin.VoiceHotkey?.IsRegistered != true)
            return $"{shortcut} · {Describe(plugin, true, voice.HotkeyModifiers, voice.HotkeyKey, plugin.VoiceHotkey)}";
        if (ConflictMessage(plugin, voice.HotkeyModifiers, voice.HotkeyKey) is { } conflict)
            return $"{shortcut} · {conflict}";
        return string.Format(instruction, shortcut);
    }

    public static string Describe(VPetLLM plugin, bool enabled, string modifiers, string key, GlobalHotkey? hotkey)
    {
        string Text(string id, string fallback) => LanguageHelper.Get("HotkeyStatus." + id, plugin.Settings.Language, fallback);
        if (hotkey?.IsPending == true) return Text("Pending", "正在等待系统确认快捷键…");
        var registered = hotkey?.IsRegistered == true;
        var status = registered ? Text("Registered", "快捷键已注册。")
            : enabled ? Text("Inactive", "快捷键未注册。") : Text("Disabled", "功能已关闭，快捷键未注册。");
        if (ConflictMessage(plugin, modifiers, key) is { } conflict) return status + " " + conflict;

        return enabled && !registered ? Text("Failed", "快捷键未注册。请检查系统权限或换一个组合键。") : status;
    }

    private static string? ConflictMessage(VPetLLM plugin, string modifiers, string key)
    {
        if (HostHotkeys.FindConflict(plugin.MW, GlobalHotkey.ParseModifiers(modifiers), GlobalHotkey.ParseKey(key)) is not { } source)
            return null;
        var language = plugin.Settings.Language;
        var action = source.Action == "diy" ? $"DIY · {source.DiyName}" : LanguageHelper.Get("HotkeyStatus." + source.Action, language, source.Action);
        return string.Format(LanguageHelper.Get("HotkeyStatus.Conflict", language, "与 VPet 的“{0}”冲突，请换一个组合键。"), action);
    }
}
