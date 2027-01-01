using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using VPetLLM;
using VPetLLM.Core.Integration.UnifiedTTS.Interfaces;
using VPetLLM.Utils.Audio;

var player = new ControlledPlayer();
var dispatcher = DispatchProxy.Create<ITTSDispatcher, UnusedDispatcher>();
TtsSettingsChecks.Run(dispatcher);
await TtsCacheChecks.RunAsync().WaitAsync(TimeSpan.FromSeconds(15));
await TtsMuteChecks.RunAsync().WaitAsync(TimeSpan.FromSeconds(15));
using var service = new TTSService(new Setting.TTSSetting(), null, dispatcher);
typeof(TTSService).GetField("_mediaPlayer", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, player);

var first = service.PlayAudioFileAsync("first");
var second = service.PlayAudioFileAsync("second");
var both = service.WaitForCurrentPlaybackAsync();
var firstPlayback = await player.ExpectAsync("first");
if (first.IsCompleted || second.IsCompleted || both.IsCompleted) throw new Exception("Playback finished before the player.");
firstPlayback.SetResult();
var secondPlayback = await player.ExpectAsync("second");
if (second.IsCompleted || both.IsCompleted) throw new Exception("Waiting ended during the second clip.");
secondPlayback.SetException(new IOException("Simulated player failure"));
await Task.WhenAll(first, second, both).WaitAsync(TimeSpan.FromSeconds(5));

var active = service.PlayAudioFileAsync("active");
var interrupted = await player.ExpectAsync("active");
var queued = service.PlayAudioFileAsync("discard on stop");
service.Stop();
var fresh = service.PlayAudioFileAsync("after stop");
if (active.IsCompleted || queued.IsCompleted || fresh.IsCompleted) throw new Exception("Stop bypassed the active player.");
interrupted.SetResult();
(await player.ExpectAsync("after stop")).SetResult();
await Task.WhenAll(active, queued, fresh).WaitAsync(TimeSpan.FromSeconds(5));

var coordinator = (VPetTTSCoordinator)RuntimeHelpers.GetUninitializedObject(typeof(VPetTTSCoordinator));
var external = new ControlledCoordinator();
typeof(VPetTTSCoordinator).GetField("_ttsCoordinator", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(coordinator, external);
typeof(VPetTTSCoordinator).GetField("_isInitialized", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(coordinator, true);
var waitMethod = typeof(VPetTTSCoordinator).GetMethod("WaitForRequestCompleteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
Task<bool> WaitForClip(TimeSpan timeout, CancellationToken token) =>
    (Task<bool>)waitMethod.Invoke(coordinator, ["clip", timeout, token])!;
if (await WaitForClip(TimeSpan.FromMilliseconds(100), CancellationToken.None))
    throw new Exception("A stalled external status query was reported as complete.");
using var abort = new CancellationTokenSource();
var wait = WaitForClip(TimeSpan.FromMinutes(1), abort.Token);
abort.Cancel();
if (await wait.WaitAsync(TimeSpan.FromSeconds(2))) throw new Exception("Cancelled external request reported completion.");
external.End.SetResult(true);
if (!await WaitForClip(TimeSpan.FromSeconds(5), CancellationToken.None))
    throw new Exception("External terminal status was ignored.");
Console.WriteLine("TTS playback checks passed.");

sealed class ControlledCoordinator
{
    public TaskCompletionSource<bool> End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<bool> IsRequestCompleteAsync(string id) => End.Task;
}

public class UnusedDispatcher : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) => throw new NotSupportedException();
}

sealed class ControlledPlayer : IMediaPlayer
{
    private readonly Channel<(string Path, TaskCompletionSource End)> _starts = Channel.CreateUnbounded<(string, TaskCompletionSource)>();
    private int _playing;
    public bool IsPlaying => Volatile.Read(ref _playing) != 0;
    public string Name => "Test";
    public async Task PlayAsync(string filePath)
    {
        if (Interlocked.Exchange(ref _playing, 1) != 0) throw new InvalidOperationException("Concurrent playback");
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _starts.Writer.TryWrite((filePath, end));
        try { await end.Task; }
        finally { Volatile.Write(ref _playing, 0); }
    }
    public async Task<TaskCompletionSource> ExpectAsync(string expected)
    {
        var (path, end) = await _starts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        if (path != expected) throw new Exception($"Expected {expected}, got {path}");
        return end;
    }
    public void SetVolume(double volume) { }
    public void SetGain(double gainDb) { }
    public void Stop() { }
    public void Dispose() { }
}
