using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using VPetLLM.Core.Abstractions.Interfaces.Plugin;
using VPetLLM.Handlers.Core;
using PetPlugin = VPetLLM.VPetLLM;

const string first = "<|say_begin|>first<|say_end|>";
const string second = "<|action_begin|>second<|action_end|>";
var timeout = TimeSpan.FromSeconds(5);

if (args is ["--bench"])
{
    await StreamingBench.RunAsync();
    return;
}

// Every split, including inside the opening token, the closing token and a surrogate pair.
const string spaced = "<|  custom_action  _begin|>日\n🌱<|other_end|><|custom_action_end|>";
const string prefix = "a < b [:say] ";
const string suffix = "<|say_begin|>unfinished<|say_end|";
const string mixed = prefix + first + spaced + second + suffix;
for (int split = 0; split <= mixed.Length; split++)
{
    var received = new ConcurrentQueue<string>();
    await using var parser = new StreamingCommandProcessor(command =>
    {
        received.Enqueue(command);
        return Task.CompletedTask;
    });
    parser.AddChunk(mixed[..split]);
    parser.AddChunk(mixed[split..]);
    await parser.CompleteAsync().WaitAsync(timeout);
    if (!received.SequenceEqual(new[] { first, spaced, second }) || parser.GetFullText() != mixed)
        throw new Exception($"Command loss, duplication or text change at split {split}");
}

var dispatched = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
var fragmented = new StreamingCommandProcessor(command =>
{
    dispatched.SetResult(command);
    return Task.CompletedTask;
});
fragmented.AddChunk(suffix);
fragmented.Reset();
foreach (char c in first) fragmented.AddText(c.ToString());
if (await dispatched.Task.WaitAsync(timeout) != first || fragmented.GetFullText() != first)
    throw new Exception("Expected immediate dispatch after the last >, before CompleteAsync");
await fragmented.DisposeAsync();

foreach (bool batch in new[] { false, true })
{
    foreach (bool whole in new[] { false, true })
    foreach (bool abort in new[] { false, true })
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<string>();
        var processor = new StreamingCommandProcessor(async command =>
        {
            seen.Enqueue(command);
            if (command == first)
            {
                started.SetResult();
                await release.Task;
            }
        });

        processor.SetBatchingConfig(batch, 60000);
        if (whole) processor.AddCompleteMessage(first + second);
        else
        {
            processor.AddChunk(first[..^1]);
            processor.AddChunk(first[^1..] + second);
        }
        var drain = processor.CompleteAsync();
        await started.Task.WaitAsync(timeout);
        if (drain.IsCompleted || !seen.SequenceEqual(new[] { first }))
            throw new Exception($"Drain passed the blocked first callback (batch={batch})");
        if (abort) await processor.AbortAsync();
        release.SetResult();
        await drain.WaitAsync(timeout);
        await processor.DisposeAsync();
        if (!seen.SequenceEqual(abort ? new[] { first } : new[] { first, second }))
            throw new Exception($"Unexpected dispatch order (batch={batch}, whole={whole}, abort={abort})");
    }
}

// Install a host without opening a simulator window.
var host = (PetPlugin)RuntimeHelpers.GetUninitializedObject(typeof(PetPlugin));
host.Settings = (VPetLLM.Setting)RuntimeHelpers.GetUninitializedObject(typeof(VPetLLM.Setting));
host.Settings.EnableLiveMode = true;
var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var live = new StreamingCommandProcessor(command =>
{
    if (command == first) return finishFirst.Task;
    secondStarted.SetResult();
    return Task.CompletedTask;
}, host);
live.AddChunk(first + second);
var liveDrain = live.CompleteAsync();
await secondStarted.Task.WaitAsync(timeout);
if (liveDrain.IsCompleted) throw new Exception("Live drain passed a running callback");
finishFirst.SetResult();
await liveDrain.WaitAsync(timeout);

var takeover = new PausedTakeover();
typeof(PetPlugin).GetProperty(nameof(PetPlugin.Instance))!.SetValue(null, host);
host.Plugins.Add(takeover);
try
{
    var commands = new ConcurrentQueue<string>();
    var stream = new StreamingCommandProcessor(command =>
    {
        commands.Enqueue(command);
        return Task.CompletedTask;
    }, host);
    stream.AddChunk(first);
    stream.AddChunk("<|plugin_begin|>Paused ");
    stream.AddChunk("<|plugin_end|>");
    stream.AddChunk(second);
    var pending = stream.CompleteAsync();
    if (pending.IsCompleted) throw new Exception("Drain passed a suspended plugin takeover");
    takeover.Resume.SetResult(true);
    await pending.WaitAsync(timeout);
    if (!commands.SequenceEqual(new[] { first, second }))
        throw new Exception("Plugin takeover lost or duplicated adjacent commands");

    commands.Clear();
    stream.Reset();
    stream.AddCompleteMessage(first + "<|  plugin _begin  |>\tPaused 参数<|plugin_end|>" + second);
    await stream.CompleteAsync().WaitAsync(timeout);
    if (!commands.SequenceEqual(new[] { first, second }) || stream.GetFullText() != first + second ||
        stream.TakeoverManager.IsTakingOver)
        throw new Exception("Complete reply swallowed commands surrounding a takeover");

    // The longest possible prefix of a plugin name may span many deltas. An unknown
    // name before it must not prevent a later takeover or consume ordinary commands.
    const string unknown = "<|plugin_begin|>Missing arg<|plugin_end|>";
    commands.Clear();
    stream.Reset();
    foreach (char c in unknown + first + "<|  plugin _begin  |>\tPaused") stream.AddText(c.ToString());
    if (!stream.TakeoverManager.IsTakingOver)
        throw new Exception("Split plugin name was missed");
    foreach (char c in "text<|plugin_end|>" + second) stream.AddText(c.ToString());
    await stream.CompleteAsync().WaitAsync(timeout);
    if (!commands.SequenceEqual(new[] { unknown, first, second }) ||
        stream.GetFullText() != unknown + first + second || stream.TakeoverManager.IsTakingOver)
        throw new Exception("Split takeover changed adjacent commands or retained plugin data");

    commands.Clear();
    stream.Reset();
    takeover.Accept = false;
    const string declined = "<|plugin_begin|>Paused args<|plugin_end|>";
    stream.AddChunk(declined + second);
    await stream.CompleteAsync().WaitAsync(timeout);
    if (!commands.SequenceEqual(new[] { declined, second }) || stream.GetFullText() != declined + second)
        throw new Exception("Declined takeover did not fall back to ordinary dispatch");

    commands.Clear();
    stream.Reset();
    takeover.Accept = true;
    stream.AddChunk("<|plugin_begin|>Paused ");
    if (!stream.TakeoverManager.IsTakingOver) throw new Exception("Expected takeover before abort");
    await stream.AbortAsync().WaitAsync(timeout);
    stream.AddChunk(first);
    await stream.CompleteAsync().WaitAsync(timeout);
    if (stream.TakeoverManager.IsTakingOver || !commands.IsEmpty || stream.GetFullText().Length != 0)
        throw new Exception("Aborted takeover retained text or accepted more commands");
}
finally
{
    host.Plugins.Remove(takeover);
    typeof(PetPlugin).GetProperty(nameof(PetPlugin.Instance))!.SetValue(null, null);
}

Console.WriteLine("Streaming split, FIFO, completion, batch flush, abort, reset, live mode and plugin takeover checks passed.");

sealed class PausedTakeover : IPluginTakeover
{
    public TaskCompletionSource<bool> Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Accept { get; set; } = true;
    public bool SupportsTakeover => true;
    public string Name => "Paused";
    public string Author => "";
    public string Description => "";
    public string Parameters => "";
    public string Examples => "";
    public bool Enabled { get; set; } = true;
    public string FilePath { get; set; } = "";
    public void Initialize(PetPlugin plugin) { }
    public void Unload() { }
    public Task<bool> BeginTakeoverAsync(string initialContent) => Accept ? Resume.Task : Task.FromResult(false);
    public Task<bool> ProcessTakeoverContentAsync(string content) => Task.FromResult(true);
    public bool ShouldEndTakeover(string content) => content.Contains("<|plugin_end|>");
    public Task<string> EndTakeoverAsync() => Task.FromResult("");
}
