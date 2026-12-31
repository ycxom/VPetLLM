using System.Net.Http;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace VPetLLM.Core.Providers.Chat;

internal enum ChatStreamFormat { Completions, Responses, Gemini, Ollama }

// 各渠道共用读流和投递顺序。直接解析行内的 JSON，不复制前缀之后的文本。
internal static class ChatStream
{
    public static async Task<(string Text, long Usage, string? Error)> ReadAsync(HttpContent content,
        StreamingCommandProcessor processor, Action<string>? onChunk, ChatStreamFormat format = ChatStreamFormat.Completions,
        ulong? freeAccount = null)
    {
        var token = InterruptManager.Token;
        using var stream = await content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);
        var text = new StringBuilder();
        long usage = 0;
        string? error = null;
        while (!token.IsCancellationRequested && !InterruptManager.IsInterrupted)
        {
            var line = await ReadLineAsync(reader, token);
            if (line is null || token.IsCancellationRequested || InterruptManager.IsInterrupted) break;
            if (line.Length == 0) continue;

            var json = line.AsMemory();
            if (format != ChatStreamFormat.Ollama)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                json = json[5..].Trim();
                if (json.Span.SequenceEqual("[DONE]")) break;
            }
            if (json.Span.IsWhiteSpace()) continue;

            try
            {
                var frame = Parse(json, format, freeAccount);
                if (frame.Usage > 0) usage = frame.Usage;
                error ??= frame.Error;
                if (!string.IsNullOrEmpty(frame.Delta))
                {
                    // 接管的插件可能消费部分字符，历史仍需保留模型返回的全文。
                    text.Append(frame.Delta);
                    processor.AddChunk(frame.Delta);
                    onChunk?.Invoke(frame.Delta);
                }
                if (frame.Done) break;
            }
            catch (Exception)
            {
                // 与各渠道原来的行为一致，单个坏帧或回调失败不丢掉余下的流。
            }
        }
        return (text.ToString(), usage, error);
    }

    internal static async ValueTask<string?> ReadLineAsync(StreamReader reader, CancellationToken token)
    {
        try { return await reader.ReadLineAsync(token); }
        catch (Exception ex) when (token.IsCancellationRequested || InterruptManager.IsInterrupted)
        {
            Logger.Log($"流式读取被中断结束: {ex.GetType().Name}");
            return null;
        }
    }

    private static (string? Delta, long Usage, string? Error, bool Done) Parse(ReadOnlyMemory<char> json, ChatStreamFormat format, ulong? freeAccount)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        JsonElement delta;
        string? error = null;
        bool done = false;
        switch (format)
        {
            case ChatStreamFormat.Responses:
                var type = Field(root, "type"u8);
                delta = type.ValueKind == JsonValueKind.String && type.ValueEquals("response.output_text.delta"u8)
                    ? Field(root, "delta"u8) : default;
                if (type.ValueKind == JsonValueKind.String && (type.ValueEquals("error"u8) || type.ValueEquals("response.failed"u8)))
                    error = OpenAIChatCore.ReadResponsesStreamError(JObject.Parse(json.ToString()));
                break;
            case ChatStreamFormat.Gemini:
                var content = Field(First(Field(root, "candidates"u8)), "content"u8);
                delta = Field(First(Field(content, "parts"u8)), "text"u8);
                break;
            case ChatStreamFormat.Ollama:
                delta = Field(Field(root, "message"u8), "content"u8);
                done = Field(root, "done"u8).ValueKind == JsonValueKind.True;
                break;
            default:
                var choice = First(Field(root, "choices"u8));
                if (freeAccount is ulong account && choice.ValueKind == JsonValueKind.Undefined)
                    FreeChatQuota.ReadFrame(account, Field(root, "vpet_quota"u8));
                delta = Field(Field(choice, "delta"u8), "content"u8);
                break;
        }

        var usage = Field(root, "usage"u8);
        if (usage.ValueKind == JsonValueKind.Undefined)
            usage = Field(Field(root, "response"u8), "usage"u8);
        var total = Count(Field(usage, "total_tokens"u8));
        if (total == 0 && format == ChatStreamFormat.Gemini)
            total = Count(Field(Field(root, "usageMetadata"u8), "totalTokenCount"u8));
        if (total == 0 && format == ChatStreamFormat.Ollama && done)
            total = Count(Field(root, "prompt_eval_count"u8)) + Count(Field(root, "eval_count"u8));
        return (delta.ValueKind == JsonValueKind.String ? delta.GetString() : null, total, error, done);
    }

    private static long Count(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) && n > 0 ? n : 0;

    private static JsonElement Field(JsonElement item, ReadOnlySpan<byte> key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;

    private static JsonElement First(JsonElement items) =>
        items.ValueKind == JsonValueKind.Array && items.GetArrayLength() != 0 ? items[0] : default;
}
