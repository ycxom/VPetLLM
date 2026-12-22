namespace VPetLLM.Core.Abstractions.Interfaces.Plugin
{
    /// <summary>Optional external recall and overflow-summary mirroring for an enabled plugin.</summary>
    public interface IMemoryMirrorPlugin : IVPetLLMPlugin
    {
        /// <summary>Opaque identifier for the configured mirror destination, or null when no destination is available.</summary>
        string? MirrorTargetKey { get; }

        /// <summary>Returns relevant memories for this conversation scope, or null when unavailable.</summary>
        Task<string?> RecallAsync(string scope, string query, CancellationToken cancellationToken);

        /// <summary>Durably queues a committed summary locally. Implementations should deduplicate by archiveId and upload asynchronously.</summary>
        void Archive(string scope, string archiveId, string summary);
    }
}
