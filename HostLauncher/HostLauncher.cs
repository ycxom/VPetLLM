using System.Reflection;
using VPet_Simulator.Unified.Interface;

namespace VPetLLM.Hosting;

public sealed class HostLauncher : UnifiedPlugin
{
    private readonly UnifiedPlugin plugin;

    public HostLauncher(IPetHost host) : base(host)
    {
        // Avalonia can run on Windows too. Both upstream adapters currently report HostName as Windows.
        var backend = host.GetType().Assembly.GetName().Name switch
        {
            "VPet-Simulator.Windows" => "wpf",
            "VPet-Simulator.MutiPlatform" => "avalonia",
            var hostAssembly => throw new PlatformNotSupportedException($"Unsupported VPet host: {hostAssembly}")
        };

        var pluginDirectory = Path.GetDirectoryName(typeof(HostLauncher).Assembly.Location)!;
        var payload = Assembly.LoadFrom(Path.Combine(pluginDirectory, backend, "VPetLLM.dll"));
        var entry = payload.GetType("VPetLLM.VPetLLM", throwOnError: true)!;
        plugin = (UnifiedPlugin)Activator.CreateInstance(entry, host)!;
    }

    public override string PluginName => plugin.PluginName;
    public override void LoadPlugin() => plugin.LoadPlugin();
    public override void GameLoaded() => plugin.GameLoaded();
    public override void LoadDIY() => plugin.LoadDIY();
    public override void Save() => plugin.Save();
    public override void Setting() => plugin.Setting();
    public override void EndGame() => plugin.EndGame();
}
