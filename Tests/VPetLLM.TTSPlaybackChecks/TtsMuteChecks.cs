using System.Reflection;
using VPetLLM;
using VPetLLM.Core.Integration.UnifiedTTS.Interfaces;
using VPetLLM.Handlers.Core;
using VPetLLM.Models;
using VPetLLM.Utils.Audio;

internal static class TtsMuteChecks
{
    public static async Task RunAsync()
    {
        var dispatcher = DispatchProxy.Create<ITTSDispatcher, ControlledDownloadDispatcher>();
        var fake = (ControlledDownloadDispatcher)dispatcher;
        var download = new TaskCompletionSource<TTSResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Respond = _ => download.Task;
        var settings = new Setting.TTSSetting { IsEnabled = true, Volume = 65 };
        using var service = new TTSService(settings, null, dispatcher);
        var player = new ControlledPlayer();
        var muted = true;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(TTSService).GetField("_mediaPlayer", flags)!.SetValue(service, player);
        typeof(TTSService).GetProperty("IsHostMuted", flags)!.SetValue(service, (Func<bool>)(() => Volatile.Read(ref muted)));
        var cache = new UnifiedTTSProcessor(service);
        try
        {
            if (await cache.StartBatchDownload(["one", "two"]) is not null
                || await service.DownloadTTSAudioAsync("one") is not null
                || await service.SynthesizeAsync("one") is not null
                || await service.StartPlayTextAsync("one") || await service.PlayTextAsync("one"))
                throw new Exception("A muted clip was reported as synthesized or played.");
            await (await service.StartPlayTextAsyncWithTask("one"));
            cache.OnAudioPlayStart(0);
            await service.PlayAudioFileAsync("muted");
            if (fake.Calls != 0 || service.IsServiceUnavailable || !settings.IsEnabled || settings.Volume != 65)
                throw new Exception("Mute sent a request, failed the service, or modified the user's settings.");

            Volatile.Write(ref muted, false);
            var pending = cache.GetAudioAsync("one", 0);
            Volatile.Write(ref muted, true);
            download.SetResult(TTSResponse.CreateSuccess("one", [1, 2], TimeSpan.Zero, "test"));
            if (await pending is not null || await cache.GetAudioAsync("one", 0) is not null)
                throw new Exception("A download or cache hit bypassed mute and the text-only bubble path.");

            Volatile.Write(ref muted, false);
            if (!File.Exists(await cache.GetAudioAsync("one", 0)) || fake.Calls != 1)
                throw new Exception("Unmuting lost a valid cached clip.");
            var active = service.PlayAudioFileAsync("active");
            var end = await player.ExpectAsync("active");
            var queued = service.PlayAudioFileAsync("skip queued");
            var waiting = service.StartPlayTextAsync("skip synthesis after wait");
            Volatile.Write(ref muted, true);
            end.SetResult();
            await Task.WhenAll(active, queued);
            if (await waiting || fake.Calls != 1) throw new Exception("Queued text was synthesized after mute.");
            Volatile.Write(ref muted, false);
            var resumed = service.PlayAudioFileAsync("resumed");
            (await player.ExpectAsync("resumed")).SetResult();
            await resumed;
        }
        finally { cache.ClearCache(); }

        var wait = typeof(MpvPlayer).GetMethod("WaitForPlaybackAsync", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<Task, Func<bool>, Action, Task>>();
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watching = wait(exit.Task, () => Volatile.Read(ref muted), () => stop.SetResult());
        Volatile.Write(ref muted, true);
        await stop.Task;
        if (watching.IsCompleted) throw new Exception("Mute bypassed mpv shutdown and released playback too early.");
        exit.SetResult();
        await watching;
        await wait(Task.CompletedTask, () => throw new Exception("Polling after exit"), () => throw new Exception("Late stop"));
    }
}
