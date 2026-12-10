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
    public sealed record ToolExecutionResult(ToolExecutionStatus Status, string Message, object? Data = null);
}
