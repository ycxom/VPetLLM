namespace VPetLLM.Core.Abstractions.Models
{
    public enum ToolExecutionStatus
    {
        Succeeded,
        Rejected,
        Partial,
        Failed,
        Unknown
    }

    /// <summary>Tool outcome, with optional JSON-serializable result data.</summary>
    public sealed record ToolExecutionResult(ToolExecutionStatus Status, string Message, object? Data = null)
    {
        /// <summary>已获授权的 PNG，仅用于当前原生工具循环。不要将图像或 Base64 放进 Message 或 Data。</summary>
        [System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
        public byte[]? PngImage { get; init; }
    }
}
