using System.ComponentModel;
#if VPET_AVALONIA
using VPet_Simulator.Core.MutiPlatform.Display;
#else
using VPet_Simulator.Core;
#endif

namespace VPetLLM.Utils.UI;

// 让打字、停留和淡出的整个回调与 Show 串行，防止上一句的回调跨过换句操作。
internal sealed class BubbleTimerDispatcher(MessageBar bar) : ISynchronizeInvoke
{
    private static readonly object Gate = new();
    private static BubbleTimerDispatcher? installed;
    private readonly MessageBar bubble = bar;
    private readonly global::System.Timers.Timer[] timers = [bar.ShowTimer, bar.EndTimer, bar.CloseTimer];

    internal static void Attach(IMassageBar? current)
    {
        lock (Gate)
        {
            if (ReferenceEquals(installed?.bubble, current)) return;
            if (installed is { } previous)
                foreach (var timer in previous.timers)
                    if (timer.SynchronizingObject == previous) timer.SynchronizingObject = null;

            installed = current is MessageBar next ? new BubbleTimerDispatcher(next) : null;
            if (installed is { } dispatcher)
                foreach (var timer in dispatcher.timers)
                    timer.SynchronizingObject ??= dispatcher;
        }
    }

    public bool InvokeRequired => !bubble.Dispatcher.CheckAccess();

    public IAsyncResult BeginInvoke(Delegate method, object?[]? args) => DispatchAsync(method, args);

    private async Task<object?> DispatchAsync(Delegate method, object?[]? args) =>
        await bubble.Dispatcher.InvokeAsync(() => RunTick(method, args));

    public object? EndInvoke(IAsyncResult result) => ((Task<object?>)result).GetAwaiter().GetResult();

    public object? Invoke(Delegate method, object?[]? args) =>
        bubble.Dispatcher.Invoke(() => RunTick(method, args));

    // Timer.BeginInvoke 传入的第一个事件参数是触发 Elapsed 的计时器。
    private object? RunTick(Delegate method, object?[]? args)
    {
        if (args is not [global::System.Timers.Timer timer, ..] || !timer.Enabled || timer.SynchronizingObject != this)
            return null;

        if (method is global::System.Timers.ElapsedEventHandler elapsed && args.Length == 2)
        {
            elapsed(timer, (global::System.Timers.ElapsedEventArgs)args[1]!);
            return null;
        }
        return method.DynamicInvoke(args);
    }
}
