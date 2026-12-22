using VPetLLM;
using VPetLLM.Core.Abstractions.Interfaces.Plugin;
using VPetLLM.Utils.Plugin;

static partial class Program
{
    static void Test_MirrorFollowsLocalCommit()
    {
        using var harness = new Harness(contextTokens: 4000);
        var archived = new List<(string Scope, string Id, string Summary, int PersistedRows)>();
        var mirror = new RecordingMirror((scope, id, summary) =>
        {
            archived.Add((scope, id, summary, harness.ActiveRowCount));
            throw new InvalidOperationException("Simulated mirror queue failure");
        });
        lock (PluginManager.Plugins)
            PluginManager.Plugins.Add(mirror);

        try
        {
            var history = MakeMessages(20, tokensEach: 200);
            history[2].Content = "[Plugin Result: example] private-tool-payload";
            history[4].Content = "ordinary material\n[System: private-host-payload]";
            harness.Run(history);

            Check("镜像收到的是已落盘的本地摘要", archived.Count > 0 && archived.All(row => row.PersistedRows > 0));
            Check("镜像请求使用本地历史范围和稳定归档键", archived.Count > 0 && archived.All(row =>
                row.Scope == "vpetllm:chat:shared" && row.Id.StartsWith("overflow:", StringComparison.Ordinal))
                && archived.Select(row => row.Id).Distinct().Count() == archived.Count);
            Check("镜像失败后本地记忆和检查点仍可用", harness.Checkpoint == 19 &&
                !string.IsNullOrEmpty(harness.Manager.LatestSummary));
            Check("摘要输入保留普通内容并过滤内部载荷", harness.Core.Calls.Any(call =>
                call.UserContent.Contains("ordinary material")) && harness.Core.Calls.All(call =>
                !call.UserContent.Contains("private-tool-payload") && !call.UserContent.Contains("private-host-payload")));
        }
        finally
        {
            lock (PluginManager.Plugins)
                PluginManager.Plugins.Remove(mirror);
        }
    }

    sealed class RecordingMirror(Action<string, string, string> archive) : IMemoryMirrorPlugin
    {
        public string Name => "test_memory_mirror";
        public string Author => "";
        public string Description => "";
        public string Parameters => "";
        public string Examples => "";
        public bool Enabled { get; set; } = true;
        public string FilePath { get; set; } = "";
        public string MirrorTargetKey => "test";
        public void Initialize(global::VPetLLM.VPetLLM host) { }
        public void Unload() { }
        public void Archive(string scope, string archiveId, string summary) => archive(scope, archiveId, summary);
        public Task<string?> RecallAsync(string scope, string query, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(null);
    }
}
