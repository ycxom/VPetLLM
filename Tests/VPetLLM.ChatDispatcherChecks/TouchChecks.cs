using System.Reflection;
using System.Runtime.CompilerServices;
using VPet_Simulator.Core;
using VPet_Simulator.Windows.Interface;
using VPetLLM.Handlers.Animation;
using VPetLLM.Handlers.UI;
using static VPet_Simulator.Core.GraphInfo;

internal static class TouchChecks
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;

    public static async Task RunAsync(Action<bool, string> check)
    {
        var window = DispatchProxy.Create<IMainWindow, TouchHost>();
        var host = (TouchHost)window;
        var plugin = (VPetLLM.VPetLLM)RuntimeHelpers.GetUninitializedObject(typeof(VPetLLM.VPetLLM));
        plugin.MW = window;
        plugin.Settings = (VPetLLM.Setting)RuntimeHelpers.GetUninitializedObject(typeof(VPetLLM.Setting));
        plugin.Settings.TouchFeedback = new() { EnableTouchFeedback = true, TouchCooldown = 3000 };
        // 命中默认插件检查的缓存，TalkBox 留空，测试到记录触摸为止。
        var checker = plugin.GetType().GetField("_defaultPluginChecker", Fields)!;
        var cache = RuntimeHelpers.GetUninitializedObject(checker.FieldType);
        checker.FieldType.GetField("_isDefaultPlugin", Fields)!.SetValue(cache, true);
        checker.FieldType.GetField("_lastCheckTime", Fields)!.SetValue(cache, DateTime.Now);
        checker.SetValue(plugin, cache);

        AnimationHelper.Initialize(window);
        var handler = new TouchInteractionHandler(plugin);
        var pet = host.Pet;
        var graphEvent = typeof(Main).GetField(nameof(Main.GraphDisplayHandler), Fields)!;
        var headEvent = typeof(Main).GetField(nameof(Main.Event_TouchHead), Fields)!;
        var bodyEvent = typeof(Main).GetField(nameof(Main.Event_TouchBody), Fields)!;
        var graphCallback = (Action<GraphInfo>)graphEvent.GetValue(pet)!;
        var gate = typeof(TouchInteractionHandler).GetField("_lockObject", Fields)!.GetValue(handler)!;
        var history = (List<TouchInteraction>)typeof(TouchInteractionHandler).GetField("_recentInteractions", Fields)!.GetValue(handler)!;
        int Count() { lock (gate) return history.Count; }
        bool IsRaised() => AnimationHelper.GetState().CurrentAnimation.IsUserInteracting;

        try
        {
            int reads = host.MainReads;
            await Task.Delay(350);
            check(host.MainReads == reads, "具备捏脸配置的模型空闲时不应定时访问宿主。");

            var pinch = typeof(TouchInteractionHandler).GetMethod("DisplayPinch", BindingFlags.Static | BindingFlags.NonPublic)!;
            check((bool)pinch.Invoke(null, [window])!, "合成捏脸应调用宿主方法。");
            host.Show(new GraphInfo("pinch", GraphType.Common, AnimatType.B_Loop));
            host.Show(new GraphInfo("pinch", GraphType.Common, AnimatType.C_End));
            var lastStart = typeof(TouchInteractionHandler).GetField("_lastPinchCallTime", Fields)!;
            check((DateTime)lastStart.GetValue(handler)! == DateTime.MinValue, "合成输入、循环和结束帧均不得占用用户捏脸冷却。");

            // A_Start 短于原 100ms 采样间隔，随后立即换图。
            host.DisplayPinch();
            var first = (DateTime)lastStart.GetValue(handler)!;
            host.DisplayPinch();
            host.Show(new GraphInfo("idle", GraphType.Default));
            check(first != DateTime.MinValue && (DateTime)lastStart.GetValue(handler)! == first, "500ms 内重复起始帧只处理一次。");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (Count() == 0) await Task.Delay(5, timeout.Token);
            ((Action)headEvent.GetValue(pet)!)();
            check(Count() == 1 && history[0].Type == TouchType.Pinch, "短捏脸应触发一次反馈，随后的摸头应遵守用户冷却。");
            plugin.Settings.TouchFeedback.TouchCooldown = 0;
            ((Action)bodyEvent.GetValue(pet)!)();
            check(Count() == 2 && history[1].Type == TouchType.Body, "关闭用户冷却后应立即接受真实摸身体。");

            pet.Core.Graph = null;
            host.Show(new GraphInfo("raise", GraphType.Raised_Static, AnimatType.A_Start));
            check(IsRaised(), "缺少捏脸配置时也应在提起时立即暂停。");
            host.Show(new GraphInfo("raise", GraphType.Raised_Dynamic));
            host.Show(new GraphInfo("raise", GraphType.Raised_Static, AnimatType.C_End));
            check(IsRaised(), "拖动动态帧和结束帧都受保护。");
            var previous = pet.DisplayType;
            host.Show(new GraphInfo("idle", GraphType.Default));
            graphCallback(previous);
            check(!IsRaised(), "退出拖动时立即恢复队列。");

            host.Show(new GraphInfo("raise", GraphType.Raised_Dynamic));
            var secondHandler = new TouchInteractionHandler(plugin);
            try
            {
                host.Show(new GraphInfo("raise", GraphType.Raised_Static));
            }
            finally
            {
                secondHandler.Dispose();
            }
            check(IsRaised(), "重载期间卸载一个处理器不应解除仍在进行的拖动。");
            host.Pet = (Main)RuntimeHelpers.GetUninitializedObject(typeof(Main));
            handler.Dispose();
            handler.Dispose();
            graphCallback(pet.DisplayType);
            check(!IsRaised() && graphEvent.GetValue(pet) is null && headEvent.GetValue(pet) is null && bodyEvent.GetValue(pet) is null,
                "卸载须从原 Main 退订全部事件并忽略已经在途的回调。");
        }
        finally
        {
            handler.Dispose();
            AnimationHelper.Shutdown();
        }
    }
}

// 只创建宿主事件源，不启动渲染、图像缓存或网络。
public class TouchHost : DispatchProxy
{
    public Main Pet = (Main)RuntimeHelpers.GetUninitializedObject(typeof(Main));
    public int MainReads;

    public TouchHost()
    {
        var graph = (GraphCore)RuntimeHelpers.GetUninitializedObject(typeof(GraphCore));
        graph.GraphConfig = (GraphCore.Config)RuntimeHelpers.GetUninitializedObject(typeof(GraphCore.Config));
        graph.GraphConfig.Data = new("pinch:|");
        Pet.Core = new GameCore { Graph = graph };
        Pet.DisplayType = new GraphInfo("idle", GraphType.Default);
    }

    // VPetHostAdapter 通过反射调用，模拟宿主同步更新 DisplayType 和通知观察者的顺序。
    public bool DisplayPinch()
    {
        Show(new GraphInfo("pinch", GraphType.Common, AnimatType.A_Start));
        return true;
    }

    public void Show(GraphInfo graph)
    {
        Pet.DisplayType = graph;
        var displayed = typeof(Main).GetField(nameof(Main.GraphDisplayHandler), BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((Action<GraphInfo>?)displayed.GetValue(Pet))?.Invoke(graph);
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name != "get_Main") throw new NotSupportedException(targetMethod?.Name);
        Interlocked.Increment(ref MainReads);
        return Pet;
    }
}
