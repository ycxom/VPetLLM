using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VPetLLM.Core.Abstractions.Models;

namespace VPetLLM.Core.Abstractions.Interfaces.Plugin
{
    /// <summary>Optional execution contract for native tool calls with named JSON arguments.</summary>
    public interface IStructuredToolPlugin : IToolSchemaPlugin, IActionPlugin
    {
        /// <summary>
        /// Execute a tool call. Cancellation stops work that has not started and does not imply
        /// that an already submitted operation was rolled back. The call ID is for correlation.
        /// </summary>
        Task<ToolExecutionResult> ExecuteToolAsync(string callId, JsonElement arguments,
            CancellationToken cancellationToken);
    }
}
