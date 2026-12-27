using System.Net;
using System.Reflection;
using VPetLLM;
using VPetLLM.Core.Abstractions.Base;
using VPetLLM.Core.Integration.UnifiedTTS.Adapters;
using VPetLLM.Core.Integration.UnifiedTTS.Interfaces;
using VPetLLM.Infrastructure.Configuration;
using VPetLLM.Models;
using VPetLLM.Utils.Audio;
using VPetLLM.Utils.Security;

internal static class TtsSettingsChecks
{
    private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly PropertyInfo CoreSettings = typeof(TTSCoreBase).GetProperty("Settings", PrivateInstance)!;
    private static Setting SettingsOf(TTSCoreBase core) => (Setting)CoreSettings.GetValue(core)!;

    public static void Run(ITTSDispatcher dispatcher)
    {
        var storage = typeof(Setting).GetField("_storage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previousStorage = storage.GetValue(null);
        var previousFlag = SecretProtector.SawPlaintext;
        var sentinel = DispatchProxy.Create<ISettingStorage, UnusedDispatcher>();
        try
        {
            storage.SetValue(null, sentinel);
            SecretProtector.SawPlaintext = true;

            // Injecting a dispatcher skips player startup. Exercise the provider factory without sending any requests.
            var tts = new Setting.TTSSetting { Provider = "URL", IsEnabled = true, RequestTimeoutSeconds = 71 };
            var proxy = new Setting.ProxySetting { IsEnabled = true, ForTTS = true, Address = "127.0.0.1:8091" };
            using var service = new TTSService(tts, proxy, dispatcher);
            var create = typeof(TTSService).GetMethod("GetTTSCore", PrivateInstance)!
                .CreateDelegate<Func<TTSCoreBase>>(service);
            var initial = create();
            var snapshot = SettingsOf(initial);
            if (initial.Name != "URL" || snapshot.TTS != tts || snapshot.Proxy != proxy || snapshot.ASR is null)
                throw new Exception("The service lost the provided speech settings, proxy or property defaults.");
            if (typeof(TTSCoreBase).GetMethod("GetProxy", PrivateInstance)!.Invoke(initial, null) is not WebProxy webProxy
                || webProxy.Address != new Uri("http://127.0.0.1:8091"))
                throw new Exception("The provider did not receive the service proxy.");
            for (int i = 0; i < 100; i++)
                if (SettingsOf(create()) != snapshot) throw new Exception("Each clip recreated the settings object.");

            // Settings are also edited in place, including replacing individual provider options.
            tts.Provider = "OpenAI";
            tts.OpenAI = new Setting.OpenAITTSSetting { Format = "wav" };
            var updated = create();
            if (updated.Name != "OpenAI" || updated.GetAudioFormat() != "wav")
                throw new Exception("The selected provider or its options were stale.");
            tts.Provider = "GPT-SoVITS";
            if (create().Name != "GPT-SoVITS") throw new Exception("The GPT-SoVITS mapping changed.");
            tts.Provider = "unknown";
            if (create().Name != "URL") throw new Exception("Unknown providers must fall back to URL.");

            var replacement = new Setting.TTSSetting { Provider = "DIY", IsEnabled = true };
            service.UpdateSettings(replacement);
            var next = create();
            var current = SettingsOf(next);
            if (next.Name != "DIY" || current.TTS != replacement || current.Proxy.IsEnabled || snapshot.TTS != tts)
                throw new Exception("Updating a service failed to replace the settings or changed an older request.");

            // Test external mapping only. Constructing a real FreeTTSCore reads separately downloaded service files.
            var map = typeof(ExternalTTSAdapter).GetMethod("CreateSettingFromExternalSettings", BindingFlags.NonPublic | BindingFlags.Static)!
                .CreateDelegate<Func<ExternalTTSSettings, Setting?, Setting>>();
            var standalone = map(new ExternalTTSSettings { TTSCoreType = "Free" }, null);
            if (!standalone.TTS.IsEnabled || standalone.TTS.Free is null || standalone.Proxy.IsEnabled
                || standalone.TTS.RequestTimeoutSeconds != 30)
                throw new Exception("Standalone Free TTS lost its defaults.");

            var asr = snapshot.ASR;
            var external = map(new ExternalTTSSettings { TTSCoreType = "URL", Parameters = { ["Voice"] = "42" } }, snapshot);
            if (external.Proxy != proxy || external.TTS.RequestTimeoutSeconds != 71 || external.TTS.URL.Voice != "42"
                || external.TTS == tts || tts.Provider != "unknown" || snapshot.ASR != asr)
                throw new Exception("The external adapter lost host options or overwrote parent settings.");
            if (storage.GetValue(null) != sentinel || !SecretProtector.SawPlaintext)
                throw new Exception("Creating speech settings replaced the host store or reset its migration state.");
            try
            {
                external.Save();
                throw new Exception("A temporary TTS object could overwrite user settings.");
            }
            catch (InvalidOperationException) { }
        }
        finally
        {
            storage.SetValue(null, previousStorage);
            SecretProtector.SawPlaintext = previousFlag;
        }
    }
}
