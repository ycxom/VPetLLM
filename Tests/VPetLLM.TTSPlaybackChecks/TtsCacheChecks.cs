using System.Reflection;
using VPetLLM;
using VPetLLM.Core.Integration.UnifiedTTS.Interfaces;
using VPetLLM.Handlers.Core;
using VPetLLM.Models;
using VPetLLM.Utils.Audio;

internal static class TtsCacheChecks
{
    private static TTSResponse Clip() => TTSResponse.CreateSuccess("offline", [1, 2, 3], TimeSpan.Zero, "test");

    public static async Task RunAsync()
    {
        var dispatcher = DispatchProxy.Create<ITTSDispatcher, ControlledDownloadDispatcher>();
        var fake = (ControlledDownloadDispatcher)dispatcher;
        using var service = new TTSService(new Setting.TTSSetting { IsEnabled = true }, null, dispatcher);
        var cache = new UnifiedTTSProcessor(service);
        const string text = "test phrase";
        string? detached = null;
        try
        {
            // Exercise the gap before the dispatcher returns its Task, as well as requests from other threads.
            var pending = new TaskCompletionSource<TTSResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<string?>? reentrant = null;
            fake.Respond = call =>
            {
                if (call == 1) reentrant = cache.GetAudioAsync(text, 0);
                return pending.Task;
            };
            var batch = cache.StartBatchDownload([text, "next"]);
            var readers = new Task<string?>[32];
            Parallel.For(0, readers.Length, i => readers[i] = cache.GetAudioAsync(text, i));
            pending.SetResult(Clip());
            var path = await batch;
            var results = await Task.WhenAll(readers);
            if (!File.Exists(path) || reentrant is null || await reentrant != path || results.Any(p => p != path)
                || await cache.GetAudioAsync(text, 0) != path || fake.Calls != 1)
                throw new Exception("Concurrent TTS requests did not share one successful download.");

            // Playback deletes this file. The replacement fails, and all waiting consumers must see that one failure.
            File.Delete(path);
            var failed = new TaskCompletionSource<TTSResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.Respond = _ => failed.Task;
            var refresh = cache.GetAudioAsync(text, 0);
            var waiter = cache.GetAudioAsync(text, 1);
            failed.SetResult(TTSResponse.CreateError("offline", "simulated", "test failure"));
            if (await refresh is not null || await waiter is not null || fake.Calls != 2)
                throw new Exception("A stale TTS cache hit returned a deleted clip or retried a failure in the same call.");

            fake.Respond = _ => Task.FromResult(Clip());
            var replacement = await cache.GetAudioAsync(text, 0);
            if (!File.Exists(replacement) || replacement == path || fake.Calls != 3)
                throw new Exception("The failed TTS request prevented a later request from downloading the clip.");

            cache.OnAudioPlayStart(0);
            var next = await cache.GetAudioAsync("next", 1);
            if (!File.Exists(next) || fake.Calls != 4) throw new Exception("Batch prefetch and playback diverged.");
            File.Delete(next);
            cache.OnAudioPlayStart(0);
            if (fake.Calls != 5) throw new Exception("Batch prefetch reused a deleted clip.");
            if (!File.Exists(await cache.GetAudioAsync("next", 1)) || fake.Calls != 5)
                throw new Exception("Batch prefetch did not share the replacement clip with playback.");

            cache.Reset();
            cache.ClearCache();
            cache.OnAudioPlayStart(0);
            if (fake.Calls != 5 || File.Exists(replacement)) throw new Exception("Reset or ClearCache retained batch state.");

            // An old request finishing after ClearCache must not overwrite a newer download of the same text.
            var blocked = new TaskCompletionSource<TTSResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.Respond = _ => blocked.Task;
            var old = cache.GetAudioAsync(text, 0);
            cache.ClearCache();
            fake.Respond = _ => Task.FromResult(Clip());
            var fresh = await cache.GetAudioAsync(text, 0);
            blocked.SetResult(Clip());
            detached = await old;
            if (!File.Exists(fresh) || !File.Exists(detached) || detached == fresh
                || await cache.GetAudioAsync(text, 0) != fresh || fake.Calls != 7)
                throw new Exception("A completed download from before ClearCache replaced the current clip.");
        }
        finally
        {
            cache.ClearCache();
            if (detached is not null) File.Delete(detached);
        }
    }
}

public class ControlledDownloadDispatcher : DispatchProxy
{
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);
    public Func<int, Task<TTSResponse>> Respond { get; set; } = null!;

    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        method?.Name == nameof(ITTSDispatcher.ProcessRequestAsync)
            ? Respond(Interlocked.Increment(ref _calls))
            : throw new NotSupportedException(method?.Name);
}
