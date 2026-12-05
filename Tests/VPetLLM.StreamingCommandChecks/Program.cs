using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using VPetLLM.Core.Abstractions.Interfaces.Plugin;
using VPetLLM.Handlers.Core;
using PetPlugin = VPetLLM.VPetLLM;

const string first = "<|say_begin|>first<|say_end|>";
const string second = "<|action_begin|>second<|action_end|>";
var timeout = TimeSpan.FromSeconds(5);

foreach (bool batch in new[] { false, true })
{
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
        processor.AddChunk(first[..^1]);
        processor.AddChunk(first[^1..] + second);
        var drain = processor.CompleteAsync();
        await started.Task.WaitAsync(timeout);
        if (drain.IsCompleted || !seen.SequenceEqual(new[] { first }))
            throw new Exception($"Drain passed the blocked first callback (batch={batch})");
        if (abort) await processor.AbortAsync();
        release.SetResult();
        await drain.WaitAsync(timeout);
        await processor.DisposeAsync();
        if (!seen.SequenceEqual(abort ? new[] { first } : new[] { first, second }))
            throw new Exception($"Unexpected dispatch order (batch={batch}, abort={abort})");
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
}
finally
{
    host.Plugins.Remove(takeover);
    typeof(PetPlugin).GetProperty(nameof(PetPlugin.Instance))!.SetValue(null, null);
}

Console.WriteLine("Streaming FIFO, completion, batch flush, abort, live mode and plugin takeover checks passed.");

sealed class PausedTakeover : IPluginTakeover
{
    public TaskCompletionSource<bool> Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
    public Task<bool> BeginTakeoverAsync(string initialContent) => Resume.Task;
    public Task<bool> ProcessTakeoverContentAsync(string content) => Task.FromResult(true);
    public bool ShouldEndTakeover(string content) => content.Contains("<|plugin_end|>");
    public Task<string> EndTakeoverAsync() => Task.FromResult("");
}
