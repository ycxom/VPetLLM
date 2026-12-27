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

// Images go into the next model request only, after every tool in the batch has a text receipt.
byte[] png = [137, 80, 78, 71, 13, 10, 26, 10];
var encoded = Convert.ToBase64String(png);
var uri = "data:image/png;base64," + encoded;
structured.Result = new ToolExecutionResult(ToolExecutionStatus.Succeeded, "image caption") { PngImage = png };
var visual = await NativeToolInvoker.InvokeAsync(request, definitions, plugins);
NativeToolResult[] batch = [visual, legacyResult];
var transcript = new List<NativeToolTranscript.Entry>();
NativeToolTranscript.AppendRound(transcript, null, batch);
if (!visual.Succeeded || !visual.Content.Contains("image caption") || new[]
    {
        visual.Content, NativeToolTranscript.Describe(transcript), JsonSerializer.Serialize(structured.Result),
        Newtonsoft.Json.JsonConvert.SerializeObject(structured.Result), Newtonsoft.Json.JsonConvert.SerializeObject(visual)
    }.Any(text => text.Contains(encoded)))
    failures.Add("An image must not be included in text receipts, serialized results or history.");

var wire = new JArray();
NativeToolSession.AppendOpenAiTurn(wire, new JObject(), batch);
if (wire.Count != 3 || (string?)wire[0]["tool_call_id"] != request.Id || (string?)wire[1]["role"] != "tool" ||
    (string?)wire[2]["role"] != "user" || (string?)wire[2].SelectToken("content[1].image_url.url") != uri ||
    (string?)wire[2].SelectToken("content[1].type") != "image_url" || !(wire[2].SelectToken("content[0].text")?.ToString().Contains(request.Id) ?? false))
    failures.Add("Chat Completions must send an image after both tool messages, linked to its call ID.");
wire.Clear();
NativeToolSession.AppendOpenAiResponsesTurn(wire, new JObject(), batch);
if (wire.Count != 3 || (string?)wire[1]["type"] != "function_call_output" ||
    (string?)wire[2].SelectToken("content[1].type") != "input_image" || (string?)wire[2].SelectToken("content[1].image_url") != uri)
    failures.Add("Responses must send the direct input_image URL after the function outputs.");
wire.Clear();
NativeToolSession.AppendOllamaTurn(wire, new JObject(), batch);
if (wire.Count != 3 || (string?)wire[1]["role"] != "tool" || (string?)wire[2]["role"] != "user" ||
    (string?)wire[2].SelectToken("images[0]") != encoded)
    failures.Add("Ollama must receive the PNG bytes in the images array.");
wire.Clear();
NativeToolSession.AppendGeminiTurn(wire, new JObject(), batch);
if (wire.Count != 1 || wire[0].SelectToken("parts[1].functionResponse") == null ||
    (string?)wire[0].SelectToken("parts[3].inlineData.mimeType") != "image/png" || (string?)wire[0].SelectToken("parts[3].inlineData.data") != encoded)
    failures.Add("Gemini must receive function responses before the inline image.");
foreach (var status in new[] { ToolExecutionStatus.Rejected, ToolExecutionStatus.Failed, ToolExecutionStatus.Unknown })
{
    structured.Result = structured.Result with { Status = status };
    var denied = await NativeToolInvoker.InvokeAsync(request, definitions, plugins);
    wire.Clear();
    NativeToolSession.AppendOpenAiTurn(wire, new JObject(), [denied, legacyResult]);
    if (denied.Succeeded || wire.Count != 2 || wire.ToString().Contains(encoded))
        failures.Add($"A {status} result must never forward an attached image.");
}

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
    public ToolExecutionResult? Result { get; set; }
    public override Task<string> Function(string arguments) => throw new InvalidOperationException("Legacy entry called.");
    public ToolSchema GetToolSchema() => new()
    {
        Forms = [new() { Parameters = [ToolParameter.Choice("action", "Action", ["inspect"])] }]
    };

    public Task<ToolExecutionResult> ExecuteToolAsync(string callId, JsonElement arguments, CancellationToken cancellationToken)
    {
        CallCount++;
        return Task.FromResult(Result ?? new ToolExecutionResult(ToolExecutionStatus.Partial, callId, arguments));
    }
}
