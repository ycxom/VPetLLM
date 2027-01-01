using LinePutScript;
using VPet_Simulator.Windows.Interface;

namespace VPetLLM.Utils.System;

internal readonly record struct HostHotkeyConflict(string Action, string? DiyName = null);

internal static class HostHotkeys
{
    // 11088 在 LoadPlugin 之后才写入这五个默认值。已初始化的空值则是用户主动清除。
    private static readonly (string Action, string? Initial)[] Actions =
    [
        ("reset", "Alt+Win+V"), ("topmost", "Alt+Win+A"), ("hitthrough", "Alt+Win+X"),
        ("hide", null), ("move", null), ("work", null), ("mute", null),
        ("talk", "Alt+Win+C"), ("feed", "Alt+Win+B"), ("inventory", null)
    ];

    public static HostHotkeyConflict? FindConflict(IMainWindow? window, uint modifiers, uint key)
    {
        // 旧版和部分跨平台宿主没有全局热键功能，不能仅凭版本号或共用的配置文件占用按键。
        if (key == 0 || window?.GetType().GetMethod("ReloadHotKeys", Type.EmptyTypes) is null ||
            window.Set is not ILPS settings)
            return null;

        return FindConflict(settings, modifiers, key);
    }

    internal static HostHotkeyConflict? FindConflict(ILPS settings, uint modifiers, uint key)
    {
        bool initialized = settings.FindLine("v")?.GetBool("hotkey_init") == true;
        var hotkeys = settings.FindLine("hotkey");
        foreach (var (action, initial) in Actions)
        {
            var shortcut = !initialized && initial != null ? initial : hotkeys?.GetString(action);
            if (Matches(shortcut, modifiers, key)) return new(action);
        }

        var diyKeys = settings.FindLine("diy_hotkey");
        var commands = settings.FindLine("diy");
        if (diyKeys != null && commands != null)
        {
            foreach (ISub command in commands)
            {
                if (!string.IsNullOrWhiteSpace(command.Info) && Matches(diyKeys.GetString(command.Name), modifiers, key))
                    return new("diy", command.Name);
            }
        }
        return null;
    }

    private static bool Matches(string? shortcut, uint modifiers, uint key)
    {
        if (string.IsNullOrWhiteSpace(shortcut)) return false;
        var parts = shortcut.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;
        uint mask = 0;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            mask |= parts[i].ToUpperInvariant() switch
            {
                "CTRL" => GlobalHotkey.MOD_CONTROL,
                "ALT" => GlobalHotkey.MOD_ALT,
                "WIN" => GlobalHotkey.MOD_WIN,
                "SHIFT" => GlobalHotkey.MOD_SHIFT,
                _ => uint.MaxValue
            };
        }
        if (mask != modifiers || (mask == 0 && key is < 0x70 or > 0x7B)) return false;

        // 宿主把数字行和 OEM 键保存为显示字符，插件捕获窗口保存的是 Key 枚举名。
        var name = parts[^1];
        uint vk = name switch
        {
            [>= '0' and <= '9'] => name[0],
            "`" => 0xC0, "-" => 0xBD, "=" => 0xBB, "[" => 0xDB, "]" => 0xDD,
            "\\" => 0xDC, ";" => 0xBA, "'" => 0xDE, "," => 0xBC, "." => 0xBE, "/" => 0xBF,
            _ => GlobalHotkey.ParseKey(name)
        };
        return vk != 0 && vk == key;
    }
}
