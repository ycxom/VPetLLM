using System.Reflection;
using LinePutScript.Dictionary;
using Newtonsoft.Json.Linq;
using VPet_Simulator.Windows.Interface;
using VPetLLM.Infrastructure.Configuration;
using VPetLLM.Infrastructure.Configuration.Configurations;
using VPetLLM.Utils.System;
using Setting = VPetLLM.Setting;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    Console.WriteLine("OK " + message);
}

var voice = new Setting.ASRSetting();
var config = new ASRConfiguration();
Check(voice.HotkeyModifiers == "Ctrl+Alt" && voice.HotkeyKey == "V" &&
    config.HotkeyModifiers == "Ctrl+Alt" && config.HotkeyKey == "V", "voice defaults");
config.HotkeyModifiers = "Shift";
config.HotkeyKey = "S";
config.ResetToDefaults();
Check(config.HotkeyModifiers == "Ctrl+Alt" && config.HotkeyKey == "V", "reset voice defaults");
var migrate = typeof(ConfigurationMigrator).GetMethod("MigrateASRConfiguration", BindingFlags.Instance | BindingFlags.NonPublic)!;
ASRConfiguration Migrate(JObject asr) => (ASRConfiguration)migrate.Invoke(new ConfigurationMigrator("", ""),
    [new JObject { ["ASR"] = asr }])!;
Check(Migrate(new()).HotkeyModifiers == "Ctrl+Alt", "migration fills only missing defaults");
foreach (var (mods, key) in new[] { ("Win+Alt", "V"), ("Shift+Ctrl", "G"), ("", "F6") })
{
    var saved = Migrate(new JObject { ["HotkeyModifiers"] = mods, ["HotkeyKey"] = key });
    Check(saved.HotkeyModifiers == mods && saved.HotkeyKey == key, $"migration keeps {mods}+{key}");
}

var settings = new LPS_D();
HostHotkeyConflict? Lookup(string mods, string key) =>
    HostHotkeys.FindConflict(settings, GlobalHotkey.ParseModifiers(mods), GlobalHotkey.ParseKey(key));
var oldHost = DispatchProxy.Create<IMainWindow, LegacyHost>();
Check(HostHotkeys.FindConflict(oldHost, 9, 0x56) == null, "legacy hosts reserve no keys");
foreach (var (key, action) in new[] { ("V", "reset"), ("A", "topmost"), ("X", "hitthrough"), ("C", "talk"), ("B", "feed") })
    Check(Lookup("Win+Alt", key)?.Action == action, $"before host initialization: {action}");
Check(Lookup(voice.HotkeyModifiers, voice.HotkeyKey) == null && Lookup("Win+Alt", "S") == null, "both plugin defaults available");
Check(settings.FindLine("v") == null && settings.FindLine("hotkey") == null, "lookup creates no host settings");
settings["v"].SetBool("hotkey_init", true);
Check(Lookup("Win+Alt", "V") == null, "removed reset binding stays available");
settings["hotkey"].SetString("mute", " Alt + cTrL + v ");
settings["hotkey"].SetString("work", "F5");
settings["hotkey"].SetString("inventory", "Win+1");
settings["hotkey"].SetString("move", "Ctrl+/");
Check(Lookup("Control+Alt", "V")?.Action == "mute", "case and modifier order");
Check(Lookup("", "F5")?.Action == "work", "single function key");
Check(Lookup("Win", "D1")?.Action == "inventory" && Lookup("Win", "NumPad1") == null, "number row aliases");
Check(Lookup("Ctrl", "OemQuestion")?.Action == "move", "OEM key aliases");
settings["diy_hotkey"].SetString("demo", "Alt+Win+S");
Check(Lookup("Win+Alt", "S") == null, "orphaned DIY binding ignored");
settings["diy"].SetString("demo", " ");
Check(Lookup("Win+Alt", "S") == null, "blank DIY command ignored");
settings["diy"].SetString("demo", "run");
Check(Lookup("Win+Alt", "S")?.DiyName == "demo", "DIY conflict identifies its command");

public class LegacyHost : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) => throw new NotSupportedException(method?.Name);
}
