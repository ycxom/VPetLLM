using System.Text.RegularExpressions;
using System.Threading;
using VPetLLM.Infrastructure.Exceptions;

namespace VPetLLM.Core.Providers.Chat;

/// <summary>ChatVPet 的抬头和状态只存在于本轮请求。历史、气泡和远端会话统一使用 VPetLLM 标记。</summary>
internal sealed partial class ChatVPetChatCore : ChatCoreBase
{
    public override string Name => "ChatVPet";
    private Setting.ChatVPetNodeSetting Node => (Setting.ChatVPetNodeSetting)PinnedChannel!;

    internal ChatVPetChatCore(Setting.ChatVPetNodeSetting node, ChatCoreBase host) : base(host)
        => PinnedChannel = node;

    internal async Task<string> CheckAsync(CancellationToken token)
    {
        if (!Node.UsePlugin)
        {
            var model = ModelId();
            var models = await ModelsAsync(token).ConfigureAwait(false);
            if (!models.Contains(model, StringComparer.Ordinal))
                throw new InvalidOperationException("ChatVPet 模型列表中没有此模型，请从列表选择服务实际提供的模型名。");
            return "已在 ChatVPet 模型列表中找到此模型，未发送推理请求。";
        }
        await ChatVPetBackend.CheckAsync(ChatVPetBackend.Resolve(MainWindow), token).ConfigureAwait(false);
        return "ChatVPetProcess 已就绪，未发送推理请求。";
    }

    public override Task<string> Summarize(string systemPrompt, string userContent, string purpose)
        => throw new SummarizeFailedException("ChatVPet 仅用于文字对话，请另设总结渠道。");

    public override Task<string> Chat(string prompt) => Chat(prompt, false);

    public override async Task<string> Chat(string prompt, bool isRetry)
    {
        var token = InterruptManager.Token;
        if (token.IsCancellationRequested) return "";
        OnConversationTurn();
        var user = CreateUserMessage(prompt);
        string reply;
        try
        {
            var (question, receipt) = SplitReceipt(prompt);
            var messages = BuildRequest(question);
            if (Node.UsePlugin)
            {
                var plugin = ChatVPetBackend.Resolve(MainWindow);
                var result = await ChatVPetBackend.AskAsync(plugin, messages, receipt, token).ConfigureAwait(false);
                LastTokenUsage = result.Tokens;
                reply = ToSay(result.Body, result.Expression);
            }
            else reply = await SendModelAsync(messages, receipt, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return ""; }
        catch (InvalidOperationException ex)
        {
            ReportFailure(ex.Message);
            return "";
        }

        if (token.IsCancellationRequested) return "";
        ResponseHandler?.Invoke(reply);
        // 不触发另一个渠道的压缩/总结请求。正常渠道恢复时仍可对完整历史做溢出检查。
        await PersistTurnAsync(user, reply, allowSummarization: false).ConfigureAwait(false);
        return "";
    }

    // 调度器把用户原话排在前面，回执另起一行。聚合器可能把多个回执直接拼接。
    private static readonly Regex ReceiptStart = new(@"^\[(?:Plugin Result:|(?:Tool|System)\.[\w.-]+:)",
        RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static (string Question, string Receipt) SplitReceipt(string prompt)
    {
        var match = ReceiptStart.Match(prompt);
        if (!match.Success) return (prompt, "");
        var receipt = prompt[match.Index..].Replace("[Plugin Result:", "[", StringComparison.OrdinalIgnoreCase)
            .Replace("[System.BuyFeedback:", "[购买反馈:", StringComparison.OrdinalIgnoreCase)
            .Replace("[Tool.", "[", StringComparison.OrdinalIgnoreCase);
        return (prompt[..match.Index].TrimEnd(), SmartMessageProcessor.SanitizeForSayMarker(receipt));
    }

    private List<(string Role, string Content)> BuildRequest(string prompt)
    {
        if (!KeepContextEnabled) return [("user", prompt)];
        var count = MaxContextMessages > 0 ? MaxContextMessages - 1 : int.MaxValue;
        if (Settings?.OverflowMode != Setting.ContextOverflowMode.Overflow)
            count = Math.Min(count, Settings?.HistoryCompressionThreshold ?? 20);
        var history = HistoryManager.GetRecentHistory(count);
        // 不使用 DisplayContent、系统提示、插件工具或本轮纠正附注。历史对象是浅拷贝，不可改写。
        history.Add(new Message { Role = "user", Content = prompt });
        var window = EnforceContextBudget(history);
        Core.Services.ReplyFormatInspector.NormalizeAssistantHistory(window);
        List<(string Role, string Content)> turns = new();
        string? question = null;
        for (int i = 0; i < window.Count - 1; i++)
        {
            var message = window[i];
            var content = message.Content?.Trim() ?? "";
            if (message.NormalizedRole == "user")
            {
                question = null;
                // SQLite 旧记录没有 MessageType，仍需识别回灌和系统消息。
                if (message.HasImage || message.MessageType is "Plugin" or "System") continue;
                // 历史强调词可能与当前设置不同，沿用上下文编辑器的尾缀约定。
                var emphasis = content.IndexOf("[System:", StringComparison.OrdinalIgnoreCase);
                if (emphasis >= 0 && content.EndsWith(']')) content = content[..emphasis].TrimEnd();
                content = SplitReceipt(content).Question;
                if (content.StartsWith("[Plugin", StringComparison.OrdinalIgnoreCase) ||
                    content.StartsWith("[System", StringComparison.OrdinalIgnoreCase) ||
                    Core.Services.MemoryMirror.HasToolPayload(content)) continue;
                if (content.Length > 0) question = content;
            }
            else if (message.NormalizedRole == "assistant" && question != null)
            {
                var answer = ToDialogue(content);
                if (answer != null)
                {
                    turns.Add(("user", question));
                    turns.Add(("assistant", answer));
                }
                question = null;
            }
        }
        turns.Add(("user", prompt));
        return turns;
    }

    private static bool IsExpression(string? value) => value is "affectionate" or "angry" or "cheerful" or
        "conscientious" or "disgruntled" or "embarrassed" or "fearful" or "gentle" or "sad" or "serious";

    private static string? ToDialogue(string content)
    {
        var spoken = new List<string>();
        var expression = "gentle";
        foreach (var cmd in CommandFormatParser.ParseNewFormat(ReasoningFilter.Strip(content)))
        {
            if (!CommandFormatParser.IsSayCommand(cmd.CommandType)) continue;
            var text = CommandFormatParser.ExtractSayText(cmd.Parameters);
            if (text.Length == 0 && !cmd.Parameters.Contains('"')) text = cmd.Parameters;
            if (string.IsNullOrWhiteSpace(text)) continue;
            spoken.Add(SmartMessageProcessor.SanitizeForSayMarker(text));
            var animation = Regex.Match(cmd.Parameters, "\"\\s*,\\s*([a-zA-Z]+)\\s*(?:,|$)").Groups[1].Value.ToLowerInvariant();
            if (IsExpression(animation)) expression = animation;
        }
        return spoken.Count == 0 ? null : $"[expression:{expression}]\n{string.Join('\n', spoken)}";
    }

    // 插件协议解析第一行。拒绝正文中再次出现协议头，避免被下一渠道当作回复范例。
    private static readonly Regex ExtraHeader = new(@"\[(?:expression:[a-z]+|delegate|mood|affinity|recall|screenshot|animation|quit)\]",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static string ToSay(string body, string? expression)
    {
        var text = SmartMessageProcessor.SanitizeForSayMarker(ReasoningFilter.Strip(body)).Trim();
        if (ExtraHeader.IsMatch(text)) throw new InvalidOperationException("ChatVPet 回复中包含重复的协议标记。");
        if (text.Length == 0) throw new InvalidOperationException("ChatVPet 没有返回可显示的对白。");
        var animation = IsExpression(expression) ? $", {expression}" : "";
        return $"<|say_begin|> \"{text}\"{animation} <|say_end|>";
    }
}
