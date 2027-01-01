using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using VPet_Simulator.Core;
using VPet_Simulator.Windows.Interface;
using VPetLLM.Core.Services;
using VPetLLM.Handlers.Actions;
using VPetLLM.Handlers.Animation;

internal static class AnimationChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var queue = new AnimationQueue();
        using (var stop = new CancellationTokenSource())
        {
            var idle = queue.PeekWhenReadyAsync(stop.Token).AsTask();
            check(!idle.IsCompleted, "An empty queue should wait for work.");
            stop.Cancel();
            try
            {
                await idle.WaitAsync(token);
                check(false, "An idle wait should be cancellable.");
            }
            catch (OperationCanceledException) when (idle.IsCanceled) { }
        }

        // Race the producer against registration, including reuse after a cancelled wait.
        for (var i = 0; i < 200; i++)
        {
            var request = AnimationRequest.CreateStopRequest("race");
            var producer = Task.Run(() => queue.Enqueue(request), token);
            check(await queue.PeekWhenReadyAsync(token) == request, "A concurrent enqueue must wake the consumer.");
            await producer;
            queue.Clear();
        }

        var first = AnimationRequest.CreateDisplayRequest("display", "before");
        var high = AnimationRequest.CreateStateChangeRequest("state", "Sleep");
        var stopRequest = AnimationRequest.CreateStopRequest("stop");
        var waiting = queue.PeekWhenReadyAsync(token);
        queue.Enqueue(first);
        check(!queue.Enqueue(AnimationRequest.CreateDisplayRequest("display", "after")) &&
              first.AnimationName == "after" && queue.Count == 1, "A coalesced request must update the pending action.");
        check(await waiting == first, "A waiting consumer must observe the next request.");
        var forced = AnimationRequest.CreateDisplayRequest("display", "forced");
        forced.Force = true;
        check(queue.Enqueue(forced) && queue.Count == 2, "Forced and guarded requests must not coalesce.");
        queue.Enqueue(high);
        queue.Enqueue(stopRequest);
        var started = Stopwatch.GetTimestamp();
        check(await queue.PeekWhenReadyAsync(token) == stopRequest && queue.Dequeue() == stopRequest,
            "A queued stop must preempt high and normal requests.");
        check(await queue.PeekWhenReadyAsync(token) == high && queue.Dequeue() == high,
            "The remaining queue must drain without an extra wake-up.");
        check(Stopwatch.GetElapsedTime(started).TotalMilliseconds >= AnimationQueue.MinRequestInterval,
            "Consecutive dequeues must preserve the minimum interval.");
        check(queue.CancelBySource("display") == 2 && queue.IsEmpty, "Cancelling the last source should leave an idle queue.");

        var oldWindow = DispatchProxy.Create<IMainWindow, AnimationHost>();
        var newWindow = DispatchProxy.Create<IMainWindow, AnimationHost>();
        var host = (AnimationHost)oldWindow;
        CheckMovementSwitch(oldWindow, host, check);
        CheckPurchaseSnapshot(check);
        try
        {
            AnimationHelper.Initialize(oldWindow);
            host.Pet.DisplayType.Type = GraphInfo.GraphType.Move;
            check(!await AnimationHelper.RequestDisplayAsync("test", "blocked"), "Native movement should reject normal actions.");
            check(await AnimationHelper.RequestStateChangeAsync("state", "Nomal"), "High priority requests should wait during movement.");
            AnimationHelper.Initialize(oldWindow);
            await Task.Delay(180, token);
            check(AnimationHelper.GetState().QueueDepth == 1, "A protected action must remain queued through repeated initialization.");
            AnimationHelper.SetUserInteracting(true);
            host.Pet.DisplayType.Type = GraphInfo.GraphType.Default;
            await Task.Delay(180, token);
            check(AnimationHelper.GetState().QueueDepth == 1, "User interaction should keep the request queued.");
            AnimationHelper.SetUserInteracting(false);
            while (AnimationHelper.GetState().QueueDepth != 0) await Task.Delay(10, token);

            AnimationHelper.SetUserInteracting(true);
            await AnimationHelper.RequestStateChangeAsync("pending", "Nomal");
            AnimationHost.OnNextRead = () => AnimationHelper.Initialize(newWindow);
            check(!await AnimationHelper.RequestStateChangeAsync("old", "Nomal"), "A request crossing reload must not be accepted by the new session.");
            var current = AnimationHelper.GetState();
            check(current.IsInitialized && current.QueueDepth == 0 && !current.CurrentAnimation.IsUserInteracting,
                "A replacement window must start with an empty queue and fresh interaction state.");
            check(await AnimationHelper.RequestStateChangeAsync("new", "Nomal"), "The new session must accept requests.");
            while (AnimationHelper.GetState().QueueDepth != 0) await Task.Delay(10, token);
        }
        finally
        {
            AnimationHelper.Shutdown();
        }
        check(!AnimationHelper.IsInitialized && !await AnimationHelper.RequestStopAsync("stopped"),
            "Shutdown must reject new work.");
    }

    private static void CheckMovementSwitch(IMainWindow window, AnimationHost host, Action<bool, string> check)
    {
        var enabled = typeof(VPetHostAdapter).GetMethod("IsMovementEnabled", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<IMainWindow, bool>>();
        using var move = new System.Timers.Timer();
        using var smart = new System.Timers.Timer();
        host.Pet.MoveTimer = move;
        typeof(Main).GetField("SmartMoveTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host.Pet, smart);
        var settings = (MovementSettings)host.Settings;
        settings.AllowMove = true;
        host.Pet.SetMoveMode(true, false, 60000);
        check(enabled(window), "Normal movement should be available.");
        host.Pet.SetMoveMode(false, false, 60000);
        check(!enabled(window) && !VPetHostAdapter.TryDisplayToMove(window), "Temporary pause must also block the native action.");
        host.Pet.SetMoveMode(true, true, 60000);
        host.Pet.MoveTimerSmartMove = false; // SmartMoveTimer_Elapsed
        check(enabled(window), "Smart movement timeout must still permit explicit positioning.");
        host.Pet.SetMoveMode(true, true, 60000);
        check(enabled(window), "Resuming movement must take effect without reloading.");
        settings.AllowMove = false;
        check(!enabled(window), "Do not override a disabled host preference.");
    }

    private static void CheckPurchaseSnapshot(Action<bool, string> check)
    {
        var report = typeof(PetStatsHandler).GetMethod("BuildReport", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<Statistics, string, string>>();
        var stats = new Statistics();
        stats.SetInt("buy_苹果", 3);
        stats.SetInt("buy_牛奶", 2);
        stats.SetInt("buy_未购买", 0);
        stats.Data["buy_已删除"] = null;
        var text = report(stats, "buy");
        check(text.Contains("苹果×3、牛奶×2") && !text.Contains("已删除") && !text.Contains("未购买"),
            "The purchase ranking must use valid positive counts from the snapshot.");
        Parallel.Invoke(() =>
        {
            for (var i = 1; i <= 1000; i++) lock (stats.Data) stats.SetInt("buy_苹果", i);
        }, () =>
        {
            for (var i = 0; i < 100; i++) check(report(stats, "buy").Contains("牛奶×2"),
                "A concurrent purchase must not drop other products.");
        });
    }
}

public class MovementSettings : DispatchProxy
{
    public bool AllowMove;
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        targetMethod?.Name == "get_AllowMove" ? AllowMove : throw new NotSupportedException(targetMethod?.Name);
}

// Only the host's state fields are read. Travel makes the coordinator drop state changes before rendering.
public class AnimationHost : DispatchProxy
{
    public readonly ISetting Settings = DispatchProxy.Create<ISetting, MovementSettings>();
    public readonly Main Pet = (Main)RuntimeHelpers.GetUninitializedObject(typeof(Main));
    // Reload during the submitting thread's guard check, never from the background worker.
    [ThreadStatic] public static Action? OnNextRead;

    public AnimationHost()
    {
        Pet.State = Main.WorkingState.Travel;
        Pet.DisplayType = new GraphInfo("") { Type = GraphInfo.GraphType.Default };
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == "get_Set") return Settings;
        if (targetMethod?.Name != "get_Main") throw new NotSupportedException(targetMethod?.Name);
        Interlocked.Exchange(ref OnNextRead, null)?.Invoke();
        return Pet;
    }
}
