using System.Reflection;
using System.Runtime.CompilerServices;
using VPetLLM.Handlers.Core;
using VPetLLM.Handlers.UI;
using IMainWindow = VPet_Simulator.Windows.Interface.IMainWindow;
using VPetLLM.UI.Windows;
using VPetLLM.Utils.Common;

// ChatDispatcher 的调度行为回归检查：短时间内的多路灌入必须合并成一次请求，
// 且任何时刻只允许一次请求在飞。宿主与网络都不在场，靠反射装上发送替身来观测。

var failures = new List<string>();

void Check(bool condition, string message)
{
    if (!condition)
    {
        failures.Add(message);
    }
}

// ── 装上发送替身 ────────────────────────────────────────────────────────────
var dispatches = new List<string>();
var dispatchLock = new object();
int inFlight = 0;
int maxInFlight = 0;
int sendDelayMs = 0;

Func<string, IReadOnlyList<byte[]>?, bool, Task<string>> stub = async (text, images, isRetry) =>
{
    lock (dispatchLock)
    {
        inFlight++;
        maxInFlight = Math.Max(maxInFlight, inFlight);
        dispatches.Add(text);
    }

    if (sendDelayMs > 0)
        await Task.Delay(sendDelayMs);

    lock (dispatchLock)
    {
        inFlight--;
    }

    return "ok:" + text;
};

var stubField = typeof(ChatDispatcher).GetField("_sendStub", BindingFlags.Static | BindingFlags.NonPublic);
if (stubField is null)
{
    Console.Error.WriteLine("ChatDispatcher._sendStub 不存在，调度行为无法验证。");
    return 1;
}
stubField.SetValue(null, stub);

void Reset()
{
    lock (dispatchLock)
    {
        dispatches.Clear();
        maxInFlight = 0;
    }
}

List<string> Snapshot()
{
    lock (dispatchLock) return new List<string>(dispatches);
}

// ── 1. 抖动窗口内的多条灌入合并成一次请求 ───────────────────────────────────
Reset();
{
    var tasks = new[]
    {
        ChatDispatcher.SubmitAsync("a", ChatPriority.User, source: "t1"),
        ChatDispatcher.SubmitAsync("b", ChatPriority.User, source: "t1"),
        ChatDispatcher.SubmitAsync("c", ChatPriority.User, source: "t1")
    };
    var results = await Task.WhenAll(tasks);
    var sent = Snapshot();

    Check(sent.Count == 1, $"窗口内的 3 条灌入应合并为 1 次请求，实际发出 {sent.Count} 次。");
    Check(sent.Count == 1 && sent[0] == "a\nb\nc", $"合并后的 prompt 应按到达顺序拼接，实际为 \"{string.Join("|", sent)}\"。");
    Check(results.All(r => r == "ok:a\nb\nc"), "同一批的调用方应拿到同一份回复。");
}

// ── 2. 合并时用户消息排在交互/插件事件之前 ──────────────────────────────────
Reset();
{
    var tasks = new[]
    {
        ChatDispatcher.SubmitAsync("plugin-result", ChatPriority.Plugin, source: "t2"),
        ChatDispatcher.SubmitAsync("touch", ChatPriority.Interaction, source: "t2"),
        ChatDispatcher.SubmitAsync("user-says", ChatPriority.User, source: "t2")
    };
    await Task.WhenAll(tasks);
    var sent = Snapshot();

    Check(sent.Count == 1, $"不同来源的灌入同样应合并为 1 次请求，实际 {sent.Count} 次。");
    Check(sent.Count == 1 && sent[0] == "user-says\ntouch\nplugin-result",
        $"合并应按优先级排序（用户 → 交互 → 插件），实际为 \"{string.Join("|", sent)}\"。");
}

// ── 3. 独占灌入不与任何人合并 ───────────────────────────────────────────────
Reset();
{
    var tasks = new[]
    {
        ChatDispatcher.SubmitAsync("before", ChatPriority.User, source: "t3"),
        ChatDispatcher.SubmitAsync("exclusive", ChatPriority.Plugin, source: "t3", exclusive: true),
        ChatDispatcher.SubmitAsync("after", ChatPriority.User, source: "t3")
    };
    var results = await Task.WhenAll(tasks);
    var sent = Snapshot();

    Check(sent.Count == 3, $"独占项应把批次切成 3 次请求，实际 {sent.Count} 次（{string.Join(" | ", sent)}）。");
    Check(sent.Contains("exclusive"), "独占项必须单独成批，不能被并进别人的 prompt。");
    Check(results[1] == "ok:exclusive", "独占项的调用方必须拿到只属于它自己的回复。");
}

// ── 4. 任何时刻只有一次请求在飞 ─────────────────────────────────────────────
Reset();
sendDelayMs = 200;
{
    var first = ChatDispatcher.SubmitAsync("slow-1", ChatPriority.User, source: "t4", exclusive: true);

    // 等第一条真正进入发送中，再灌第二条 —— 这正是过去产生并发的时序
    while (true)
    {
        lock (dispatchLock)
        {
            if (inFlight > 0) break;
        }
        await Task.Delay(10);
    }

    var second = ChatDispatcher.SubmitAsync("slow-2", ChatPriority.User, source: "t4", exclusive: true);
    await Task.WhenAll(first, second);

    Check(maxInFlight == 1, $"同一时刻只允许一次 LLM 请求在飞，实测峰值 {maxInFlight}。");
    Check(Snapshot().SequenceEqual(new[] { "slow-1", "slow-2" }), "串行化后两次请求应保持提交顺序。");
}
sendDelayMs = 0;

// ── 5. 空灌入不该惊动 LLM ───────────────────────────────────────────────────
Reset();
{
    var result = await ChatDispatcher.SubmitAsync("   ", ChatPriority.System, source: "t5");
    Check(Snapshot().Count == 0, "纯空白的灌入不应发出请求。");
    Check(result == "", "空灌入应直接返回空串。");
}

// 独占请求是不可越过的合并边界。即使窗口很长也要立即放行它和它前面的整批。
Reset();
{
    var host = (VPetLLM.VPetLLM)RuntimeHelpers.GetUninitializedObject(typeof(VPetLLM.VPetLLM));
    host.Settings = (VPetLLM.Setting)RuntimeHelpers.GetUninitializedObject(typeof(VPetLLM.Setting));
    host.Settings.EnableChatCoalescing = true;
    host.Settings.ChatCoalesceWindowMs = 5000;
    var instance = typeof(VPetLLM.VPetLLM).GetProperty("Instance")!;
    instance.SetValue(null, host);
    try
    {
        var a = ChatDispatcher.SubmitAsync("late", ChatPriority.Plugin);
        await Task.Delay(60);
        var b = ChatDispatcher.SubmitAsync("first", ChatPriority.User);
        Check(!a.IsCompleted && !b.IsCompleted, "普通输入应遵守合并窗口。");
        var boundary = ChatDispatcher.SubmitAsync("only", ChatPriority.Plugin, exclusive: true);
        await Task.WhenAll(a, b, boundary).WaitAsync(TimeSpan.FromSeconds(2));
        Check(Snapshot().SequenceEqual(["first\nlate", "only"]), "独占项应封住当前批次并保留优先级。");
        var tasks = Enumerable.Range(0, 500).Select(i => ChatDispatcher.SubmitAsync(i.ToString(),
            ChatPriority.Plugin, exclusive: true)).ToArray();
        var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(4));
        Check(results.SequenceEqual(Enumerable.Range(0, 500).Select(i => "ok:" + i)) &&
            Snapshot().Skip(2).SequenceEqual(Enumerable.Range(0, 500).Select(i => i.ToString())) &&
            ChatDispatcher.PendingCount == 0, "连续独占请求不应合并、丢失或乱序。");
    }
    finally { instance.SetValue(null, null); }
}

// 关闭合并，模型先返回但气泡/语音还在播放。后续请求必须在原位等输出完成。
{
    var host = (VPetLLM.VPetLLM)RuntimeHelpers.GetUninitializedObject(typeof(VPetLLM.VPetLLM));
    host.Settings = (VPetLLM.Setting)RuntimeHelpers.GetUninitializedObject(typeof(VPetLLM.Setting));
    host.Settings.EnableChatCoalescing = false;
    host.TalkBox = (TalkBox)RuntimeHelpers.GetUninitializedObject(typeof(TalkBox));
    var output = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    typeof(TalkBox).GetField("_stateLock", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host.TalkBox, new object());
    typeof(TalkBox).GetField("_responseTail", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host.TalkBox, output.Task);
    var instance = typeof(VPetLLM.VPetLLM).GetProperty("Instance")!;
    instance.SetValue(null, host);
    var modelReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var sent = new System.Collections.Concurrent.ConcurrentQueue<string>();
    Func<string, IReadOnlyList<byte[]>?, bool, Task<string>> send = (text, _, _) =>
    {
        sent.Enqueue(text);
        modelReturned.TrySetResult();
        return Task.FromResult(text);
    };
    stubField.SetValue(null, send);
    try
    {
        var sidebar = (FloatingSidebarManager)RuntimeHelpers.GetUninitializedObject(typeof(FloatingSidebarManager));
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(FloatingSidebarManager).GetField("_sessionLock", fields)!.SetValue(sidebar, new object());
        typeof(VPetLLM.VPetLLM).GetField("_floatingSidebarManager", fields)!.SetValue(host, sidebar);
        // 上一轮的队列排空后立即进入下一轮。过去留在后台的 500ms 回调会把新一轮强制改回 Idle。
        int delivered = 0;
        await using (var previous = new StreamingCommandProcessor(_ => { delivered++; return Task.CompletedTask; }, host))
            previous.AddChunk("<|say_begin|>previous<|say_end|>");
        Check(delivered == 1, "上一轮必须完整交付一次。");
        sidebar.SetProcessingStatus();
        var first = ChatDispatcher.SubmitAsync("text", ChatPriority.User, newRound: true);
        await modelReturned.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(650);
        Check(sidebar.IsBusy, "有待播放输出时不能提前变为空闲。");
        var window = DispatchProxy.Create<IMainWindow, WindowStub>();
        var other = DispatchProxy.Create<IMainWindow, WindowStub>();
        var handler = typeof(TouchInteractionHandler);
        const BindingFlags methods = BindingFlags.Static | BindingFlags.NonPublic;
        bool Filter(IMainWindow target, TouchType type) => (bool)handler.GetMethod("IsSyntheticTouch", methods)!.Invoke(null, [target, type])!;
        foreach (var type in new[] { TouchType.Head, TouchType.Body, TouchType.Pinch })
        {
            Check(!Filter(window, type), $"输出等待期间不应屏蔽用户 {type}。");
            try
            {
                handler.GetMethod("DisplayTouch", methods)!.Invoke(null, [window, type, (Action)(() =>
                {
                    Check(Filter(window, type), "AI 自触发事件应过滤。");
                    var different = type == TouchType.Pinch ? TouchType.Body : TouchType.Pinch;
                    Check(!Filter(other, type) && !Filter(window, different), "过滤不能跨窗口或动作。");
                    throw new InvalidOperationException("fixture");
                })]);
            }
            catch (TargetInvocationException e) when (e.InnerException?.Message == "fixture") { }
            Check(!Filter(window, type), "动画异常后应立即接受真实触摸。");
        }
        var second = ChatDispatcher.SubmitAsync("image", ChatPriority.User, images: new[] { new byte[] { 42 } }, newRound: true);
        var submitFeedback = typeof(ChatDispatcher).GetMethod("SubmitFeedbackAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var oldReceipt = (Task<string>)submitFeedback.Invoke(null, new object?[] { "stale receipt", null, InterruptManager.Token })!;
        var third = ChatDispatcher.SubmitAsync("plugin", ChatPriority.Plugin);
        var anyCompleted = Task.WhenAny(first, second, third);
        Check(await Task.WhenAny(anyCompleted, Task.Delay(150)) != anyCompleted, "输出尚未结束，不应完成任何调用。");
        Check(sent.SequenceEqual(new[] { "text" }), "第一条输出期间不应启动后续模型调用。");
        Check(InterruptManager.Interrupt(), "应能中断首条请求所属的会话。");
        output.TrySetResult();
        await Task.WhenAll(first, second, oldReceipt, third).WaitAsync(TimeSpan.FromSeconds(3));
        Check(await oldReceipt == "", "下一轮重置令牌后不应重发已中断的旧回执。");
        Check(sent.SequenceEqual(new[] { "text", "image", "plugin" }), "关闭合并后各来源应逐条先进先出。");
        stubField.SetValue(null, (Func<string, IReadOnlyList<byte[]>?, bool, Task<string>>)((_, _, _) => Task.FromResult("")));
        sidebar.SetProcessingStatus();
        await ChatDispatcher.SubmitAsync("empty", ChatPriority.User);
        Check(!sidebar.IsBusy, "无输出的空回复不能让回灌继续等待。");
        sidebar.BeginActiveSession("test");
        sidebar.SetOutputtingStatus();
        await ChatDispatcher.SubmitAsync("other", ChatPriority.User);
        Check(sidebar.IsBusy && sidebar.ActiveSessionCount == 1, "不得清空其他活动输出。");
        var coreField = typeof(VPetLLM.VPetLLM).GetField("ChatCore")!;
        coreField.SetValue(host, DispatchProxy.Create(coreField.FieldType, typeof(WindowStub)));
        var aggregator = typeof(ResultAggregator);
        var buffers = (Dictionary<string, List<string>>)aggregator.GetField("_buffers", methods)!.GetValue(null)!;
        buffers["session:failure"] = ["receipt"];
        var attempted = false;
        stubField.SetValue(null, (Func<string, IReadOnlyList<byte[]>?, bool, Task<string>>)((_, _, _) =>
        {
            attempted = true;
            throw new InvalidOperationException("fixture feedback failure");
        }));
        await ((Task)aggregator.GetMethod("FlushAsync", methods)!.Invoke(null, ["session:failure"])!).WaitAsync(TimeSpan.FromSeconds(3));
        Check(attempted && sidebar.ActiveSessionCount == 1, "回灌失败只能结束它自己的会话。");
        sidebar.EndActiveSession("test");
    }
    finally
    {
        output.TrySetResult();
        instance.SetValue(null, null);
        stubField.SetValue(null, null);
    }
}

// ── 6. 宿主就绪前灌入先排队，LoadPlugin 放行后才发 ─────────────────────────────
// 不装替身：走真实 SendAsync，闸门之后因为没有 VPetLLM 实例而返回空串 —— 只验证时序
{
    ChatDispatcher.MarkHostLoading();
    var pending = ChatDispatcher.SubmitAsync("early-plugin-result", ChatPriority.Plugin, source: "t6", isRetry: true);
    var early = await Task.WhenAny(pending, Task.Delay(800));
    Check(early != pending, "宿主就绪前的灌入不应被发出（应停在闸门前）。");

    ChatDispatcher.MarkHostReady();
    var released = await Task.WhenAny(pending, Task.Delay(3000));
    Check(released == pending, "MarkHostReady 后排队的灌入应被放行。");

    // 放行后再来的灌入直接通过
    var later = ChatDispatcher.SubmitAsync("later", ChatPriority.Plugin, source: "t6b");
    Check(await Task.WhenAny(later, Task.Delay(3000)) == later, "就绪之后的灌入不应再等待。");

    // 同进程再构造一个插件实例（宿主多开）：闸门要重新关上
    ChatDispatcher.MarkHostLoading();
    var again = ChatDispatcher.SubmitAsync("second-instance", ChatPriority.Plugin, source: "t6c");
    Check(await Task.WhenAny(again, Task.Delay(800)) != again, "重新 MarkHostLoading 后闸门应再次关上。");
    ChatDispatcher.MarkHostReady();
    Check(await Task.WhenAny(again, Task.Delay(3000)) == again, "第二个实例 LoadPlugin 后应放行。");
}

await TouchChecks.RunAsync(Check);

if (failures.Count > 0)
{
    Console.Error.WriteLine("ChatDispatcher checks failed:");
    foreach (var failure in failures)
    {
        Console.Error.WriteLine(" - " + failure);
    }
    return 1;
}

Console.WriteLine("ChatDispatcher checks passed.");
return 0;

public class WindowStub : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new NotSupportedException();
}
