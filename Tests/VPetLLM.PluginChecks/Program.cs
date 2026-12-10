using System.Reflection;
using System.Text.Json;
using Newtonsoft.Json.Linq;
using VPetLLM.Core.Abstractions.Interfaces.Plugin;
using VPetLLM.Core.Abstractions.Models;
using VPetLLM.Core.Tools;

var failures = new List<string>();
var pluginAssembly = typeof(global::VPetLLM.VPetLLM).Assembly;
var pluginManagerType = pluginAssembly.GetType("VPetLLM.Utils.Plugin.PluginManager");
var getParallelism = pluginManagerType?.GetMethod(
    "GetLoadParallelism",
    BindingFlags.Static | BindingFlags.NonPublic);

if (getParallelism is null)
{
    failures.Add("PluginManager must expose its load parallelism policy for regression checks.");
}
else
{
    var emptyDirectoryParallelism = (int)getParallelism.Invoke(null, [0])!;
    if (emptyDirectoryParallelism < 1)
    {
        failures.Add("An empty plugin directory must never produce zero load parallelism.");
    }

    try
    {
        _ = new ParallelOptions { MaxDegreeOfParallelism = emptyDirectoryParallelism };
    }
    catch (ArgumentOutOfRangeException)
    {
        failures.Add("The calculated load parallelism must be accepted by ParallelOptions.");
    }
}

var legacy = new LegacyPlugin();
var structured = new StructuredPlugin();
IVPetLLMPlugin[] plugins = [legacy, structured];
var definitions = NativeToolRegistry.Build(plugins);
var request = new NativeToolCall
{
    Id = "test-call",
    Name = structured.Name,
    Arguments = JObject.Parse("""{"action":"inspect","number":3,"note":"a(b), c"}""")
};
var native = await NativeToolInvoker.InvokeAsync(request, definitions, plugins);
using (var json = JsonDocument.Parse(native.Content))
{
    var root = json.RootElement;
    if (root.GetProperty("callId").GetString() != request.Id || root.GetProperty("status").GetString() != "partial" ||
        root.GetProperty("data").GetProperty("number").GetInt32() != 3 ||
        root.GetProperty("data").GetProperty("note").GetString() != "a(b), c" || structured.CallCount != 1)
    {
        failures.Add("Structured execution must preserve JSON values, call ID and result status.");
    }
}

var rejected = await NativeToolInvoker.InvokeAsync(new NativeToolCall
{
    Name = structured.Name,
    Arguments = new JObject { ["action"] = "other" }
}, definitions, plugins);
using (var json = JsonDocument.Parse(rejected.Content))
{
    if (rejected.Succeeded || json.RootElement.GetProperty("status").GetString() != "rejected" || structured.CallCount != 1)
        failures.Add("A mismatched action must be rejected before the plugin runs.");
}

var legacyResult = await NativeToolInvoker.InvokeAsync(new NativeToolCall
{
    Name = legacy.Name,
    Arguments = new JObject { ["input"] = "legacy arguments" }
}, definitions, plugins);
if (!legacyResult.Succeeded || legacyResult.Content != "legacy arguments")
    failures.Add("Legacy tools must still receive and return text through Function.");

if (failures.Count > 0)
{
    Console.Error.WriteLine("Plugin regression checks failed:");
    foreach (var failure in failures)
    {
        Console.Error.WriteLine($"- {failure}");
    }
    return 1;
}

Console.WriteLine("Plugin regression checks passed.");
return 0;

class LegacyPlugin : IActionPlugin
{
    public virtual string Name => "legacy";
    public string Author => "test";
    public string Description => "test";
    public string Parameters => "";
    public string Examples => "";
    public bool Enabled { get; set; } = true;
    public string FilePath { get; set; } = "";
    public void Initialize(global::VPetLLM.VPetLLM plugin) { }
    public void Unload() { }
    public virtual Task<string> Function(string arguments) => Task.FromResult(arguments);
}

sealed class StructuredPlugin : LegacyPlugin, IStructuredToolPlugin
{
    public override string Name => "structured";
    public int CallCount { get; private set; }
    public override Task<string> Function(string arguments) => throw new InvalidOperationException("Legacy entry called.");
    public ToolSchema GetToolSchema() => new()
    {
        Forms = [new() { Parameters = [ToolParameter.Choice("action", "Action", ["inspect"])] }]
    };

    public Task<ToolExecutionResult> ExecuteToolAsync(string callId, JsonElement arguments, CancellationToken cancellationToken)
    {
        CallCount++;
        return Task.FromResult(new ToolExecutionResult(ToolExecutionStatus.Partial, callId, arguments));
    }
}
