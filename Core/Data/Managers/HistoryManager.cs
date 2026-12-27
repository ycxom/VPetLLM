using System.Text.RegularExpressions;
using VPetLLM.Infrastructure.Exceptions;

namespace VPetLLM.Core.Data.Managers
{
    public class HistoryManager
    {
        private List<Message> _history = new List<Message>();
        private readonly object _historyLock = new object();
        private readonly Setting _settings;
        private readonly string _providerName;
        private readonly ChatCoreBase _chatCore;
        private SystemMessageProvider _systemMessageProvider;
        private readonly ChatHistoryDatabase _database;
        private OverflowManager? _overflowManager;

        public HistoryManager(Setting settings, string name, ChatCoreBase chatCore)
        {
            _settings = settings;
            _providerName = name;
            _chatCore = chatCore;
            _database = new ChatHistoryDatabase(GetDatabasePath());

            // 迁移旧的 JSON 数据到 SQLite
            MigrateFromJsonIfNeeded();

            LoadHistory();
        }

        public void SetSystemMessageProvider(SystemMessageProvider provider)
        {
            _systemMessageProvider = provider;
        }

        /// <summary>
        /// Set the OverflowManager for overflow-mode context handling.
        /// </summary>
        public void SetOverflowManager(OverflowManager overflowManager)
        {
            _overflowManager = overflowManager;
        }

        /// <summary>
        /// Get the OverflowManager (null if overflow mode is not enabled).
        /// </summary>
        public OverflowManager? GetOverflowManager() => _overflowManager;

        public List<Message> GetHistory()
        {
            lock (_historyLock)
            {
                return _history.ToList();
            }
        }

        internal List<Message> GetRecentHistory(int count)
        {
            lock (_historyLock)
            {
                count = Math.Clamp(count, 0, _history.Count);
                return _history.GetRange(_history.Count - count, count);
            }
        }

        public void ReplaceHistory(IEnumerable<Message> messages)
        {
            lock (_historyLock)
            {
                _history = messages?.ToList() ?? new List<Message>();
            }
        }

        public int GetEditingMessageCount()
            => _database.GetEditingMessageCount(_providerName, _settings.SeparateChatByProvider);

        public List<Message> GetEditingMessagesPage(int offset, int limit)
            => _database.GetEditingMessagesPage(_providerName, _settings.SeparateChatByProvider, offset, limit);

        public List<Message> GetSystemMessagesForEditing()
            => _database.GetSystemMessages(_providerName, _settings.SeparateChatByProvider);

        public int GetCurrentTokenCount() => EstimateTokenCount();

        public void LoadHistory()
        {
            try
            {
                var loaded = _settings.SeparateChatByProvider
                    ? _database.GetHistory(_providerName)
                    : _database.GetAllHistory();

                lock (_historyLock)
                {
                    _history = loaded;
                }

                Logger.Log($"从数据库加载了 {loaded.Count} 条历史记录");
            }
            catch (Exception ex)
            {
                Logger.Log($"加载历史记录失败: {ex.Message}");
                lock (_historyLock)
                {
                    _history = new List<Message>();
                }
            }
        }

        public void SaveHistory()
        {
            try
            {
                // SQLite 模式下，消息已经实时保存，这里只是为了兼容性保留接口
                // 如果需要，可以在这里做一次完整的同步
                Logger.Log($"历史记录已保存到数据库 (提供商: {_providerName})");
            }
            catch (Exception ex)
            {
                Logger.Log($"保存历史记录失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 给历史中最后一条消息的内容追加一段文本并持久化。
        /// 目前用于给被用户打断的回复补中断标记。
        /// </summary>
        /// <returns>true 表示已追加</returns>
        public bool AppendToLastMessage(string suffix)
        {
            Message last;
            lock (_historyLock)
            {
                if (string.IsNullOrEmpty(suffix) || _history.Count == 0)
                    return false;

                last = _history[_history.Count - 1];
                last.Content = (last.Content ?? "") + suffix;
            }

            try
            {
                _database.UpdateLastMessageContent(_providerName, last.Content);
            }
            catch (Exception ex)
            {
                Logger.Log($"追加内容到最后一条消息失败: {ex.Message}");
            }

            return true;
        }

        internal bool CompressionEnabled => _settings.OverflowMode != Setting.ContextOverflowMode.Overflow &&
            _settings.EnableHistoryCompression;

        public async Task AddMessage(Message message)
        {
            if (CompressionEnabled && ShouldCompress())
            {
                await CompressHistory();
            }

            PrepareForHistory(message);
            lock (_historyLock) _history.Add(message);
            try { _database.AddMessage(_providerName, message); }
            catch (Exception ex) { Logger.Log($"保存消息到数据库失败: {ex.Message}"); }
        }

        // 同一轮已成功的纯文字问答一起提交，避免打开两次连接、提交两次 WAL。
        internal void AddTextTurn(Message user, Message assistant)
        {
            PrepareForHistory(user);
            lock (_historyLock)
            {
                _history.Add(user);
                _history.Add(assistant);
            }
            try { _database.AddTextTurn(_providerName, user, assistant); }
            catch (Exception ex) { Logger.Log($"保存对话到数据库失败: {ex.Message}"); }
        }

        private void PrepareForHistory(Message message)
        {
            // 本轮的临时附注（格式纠正）只属于那一次请求，不能跟着消息进历史
            message.RequestNote = null;

            // 如果允许获取当前时间，仅写入Unix时间戳，显示时再根据UnixTime动态补全时间前缀
            // 只在UnixTime未设置时才设置（避免覆盖CreateUserMessage中已设置的值）
            if (_settings.EnableTime && message.Role == "user" && !message.UnixTime.HasValue)
            {
                message.UnixTime = DateTimeOffset.Now.ToUnixTimeSeconds();
            }

            // 如果启用了减少输入token消耗且是用户消息，设置状态信息字段（不修改Content）
            // 只在StatusInfo未设置时才设置（避免覆盖CreateUserMessage中已设置的值）
            if (_settings.ReduceInputTokenUsage && message.Role == "user" && _systemMessageProvider is not null && string.IsNullOrEmpty(message.StatusInfo))
            {
                var statusString = _systemMessageProvider.GetStatusString();
                if (!string.IsNullOrEmpty(statusString))
                {
                    // 设置StatusInfo字段，DisplayContent会动态组合
                    message.StatusInfo = statusString;
                }
            }

        }

        private bool ShouldCompress()
        {
            int count;
            lock (_historyLock)
            {
                count = _history.Count;
            }

            switch (_settings.CompressionMode)
            {
                case Setting.CompressionTriggerMode.MessageCount:
                    return count >= _settings.HistoryCompressionThreshold;

                case Setting.CompressionTriggerMode.TokenCount:
                    return EstimateTokenCount() >= _settings.HistoryCompressionTokenThreshold;

                case Setting.CompressionTriggerMode.Both:
                    return count >= _settings.HistoryCompressionThreshold ||
                           EstimateTokenCount() >= _settings.HistoryCompressionTokenThreshold;

                default:
                    return count >= _settings.HistoryCompressionThreshold;
            }
        }

        private int EstimateTokenCount()
        {
            lock (_historyLock)
            {
                return TokenCounter.EstimateMessagesTokenCount(_history);
            }
        }

        public void ClearHistory()
        {
            lock (_historyLock)
            {
                _history.Clear();
            }

            // 从数据库中清除
            try
            {
                if (_settings.SeparateChatByProvider)
                {
                    _database.ClearHistory(_providerName);
                }
                else
                {
                    _database.ClearAllHistory();
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"清除数据库历史记录失败: {ex.Message}");
            }

            // Clear overflow data too
            _overflowManager?.ClearAll();
        }

        private async Task CompressHistory()
        {
            List<Message> snapshot;
            lock (_historyLock)
            {
                snapshot = _history.ToList();
            }

            var validHistory = snapshot.Where(m => !string.IsNullOrWhiteSpace(m.Content)).ToList();

            // 计算保留消息数
            var retainCount = Math.Max(1, _settings.CompressionRetainCount);

            // 保留最后 retainCount 条消息（确保不超过总消息数）
            if (validHistory.Count <= retainCount)
            {
                return; // 消息不够，无需压缩
            }

            var messagesToKeep = validHistory.Skip(validHistory.Count - retainCount).ToList();
            var historyToCompress = validHistory.Take(validHistory.Count - retainCount)
                                                 .Where(m => m.Role == "user" || m.Role == "assistant")
                                                 .ToList();

            if (!historyToCompress.Any())
            {
                return;
            }

            var historyText = string.Join("\n", historyToCompress.Select(m => m.Content));
            var systemPrompt = PromptHelper.Get("Context_Summary_Prefix", _settings.PromptLanguage);

            // AI 动态保留模式：让 AI 判断应该额外保留多少条近期消息
            if (_settings.EnableAIRetainCount)
            {
                systemPrompt += "\n" + PromptHelper.Get("Context_Summary_RetainHint", _settings.PromptLanguage);
            }

            // 压缩时写入记忆：指示 AI 将重要事件写入记忆库
            if (_settings.EnableCompressionRecords && _chatCore?.RecordManager != null)
            {
                systemPrompt += "\n" + PromptHelper.Get("Context_Summary_RecordHint", _settings.PromptLanguage);
            }

            string summary;
            try
            {
                summary = await _chatCore.Summarize(systemPrompt, historyText);
            }
            catch (SummarizeFailedException ex)
            {
                // 压缩失败就让历史原样留着，下次再试。两个方向都必须挡住：
                // 异常逃逸会打断调用方 AddMessage，而把失败文案当总结写下去
                // 会用一行报错替换掉 historyToCompress 里的全部原文。
                Logger.Log($"HistoryManager: 压缩失败，历史保持不变: {ex.Message}");
                return;
            }

            if (string.IsNullOrWhiteSpace(summary))
            {
                return;
            }

            // 从总结中提取并执行记忆命令，然后清理总结文本
            if (_settings.EnableCompressionRecords && _chatCore?.RecordManager != null)
            {
                summary = ExtractAndExecuteRecordCommands(summary);
            }

            var newHistory = new List<Message>
            {
                new Message { Role = "assistant", Content = summary }
            };
            newHistory.AddRange(messagesToKeep);

            List<Message> toPersist;
            lock (_historyLock)
            {
                _history = newHistory;
                // 递给数据库的必须是快照：UpdateHistory 内部是 foreach + DELETE/INSERT 事务，
                // 直接把活列表传进去，期间来一条 AddMessage 就在 DELETE 之后、Commit 之前抛
                // "集合已修改" —— 事务回滚，内存已压缩、库里还是旧的全量，下次 LoadHistory
                // 一读这次压缩就白做了。
                toPersist = _history.ToList();
            }

            // 更新数据库
            try
            {
                _database.UpdateHistory(_providerName, toPersist);
            }
            catch (Exception ex)
            {
                Logger.Log($"压缩历史记录后更新数据库失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 从总结文本中提取 record 命令并执行，返回清理后的纯总结文本
        /// </summary>
        private string ExtractAndExecuteRecordCommands(string summary)
        {
            try
            {
                var recordRegex = new Regex(
                    @"<\|\s*record\s*_begin\s*\|>(.*?)<\|\s*record\s*_end\s*\|>",
                    RegexOptions.Singleline);

                var matches = recordRegex.Matches(summary);
                if (matches.Count == 0)
                    return summary;

                var textRegex = new Regex(@"text\s*\(\s*""([^""]*)""\s*\)");
                var weightRegex = new Regex(@"weight\s*\(\s*(\d+)\s*\)");

                foreach (Match match in matches)
                {
                    var commandValue = match.Groups[1].Value;
                    var textMatch = textRegex.Match(commandValue);
                    var weightMatch = weightRegex.Match(commandValue);

                    if (textMatch.Success)
                    {
                        var content = textMatch.Groups[1].Value;
                        var weight = weightMatch.Success ? int.Parse(weightMatch.Groups[1].Value) : 5;
                        weight = Math.Clamp(weight, 1, 10);

                        var recordId = _chatCore.RecordManager.CreateRecord(content, weight);
                        Logger.Log($"压缩记忆提取: 已创建记录 #{recordId} - '{content}' (权重: {weight})");
                    }
                }

                // 清理总结文本：移除所有 record 命令标签
                var cleaned = recordRegex.Replace(summary, "").Trim();
                // 清理多余空行
                cleaned = Regex.Replace(cleaned, @"\n{3,}", "\n\n");
                return cleaned;
            }
            catch (Exception ex)
            {
                Logger.Log($"压缩记忆提取失败: {ex.Message}");
                return summary;
            }
        }

        /// <summary>
        /// 聊天库路径。chat_history / important_records / overflow_summaries / embeddings
        /// 共用这一个文件。
        /// </summary>
        public static string GetDatabasePath()
        {
            var docPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify);
            var dataPath = Path.Combine(docPath, "VPetLLM", "Chat");
            if (!Directory.Exists(dataPath))
            {
                Directory.CreateDirectory(dataPath);
            }

            return Path.Combine(dataPath, "chat_history.db");
        }

        /// <summary>
        /// 从旧的 JSON 文件迁移数据到 SQLite
        /// </summary>
        private void MigrateFromJsonIfNeeded()
        {
            try
            {
                var docPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify);
                var dataPath = Path.Combine(docPath, "VPetLLM", "Chat");

                if (!Directory.Exists(dataPath))
                {
                    return;
                }

                // 检查是否已经迁移过
                var migrationFlagFile = Path.Combine(dataPath, ".migrated_to_sqlite");
                if (File.Exists(migrationFlagFile))
                {
                    return;
                }

                // 查找所有 JSON 历史文件
                var jsonFiles = Directory.GetFiles(dataPath, "chat_history*.json");
                if (jsonFiles.Length == 0)
                {
                    // 没有旧文件，标记为已迁移
                    File.WriteAllText(migrationFlagFile, DateTime.Now.ToString());
                    return;
                }

                Logger.Log($"发现 {jsonFiles.Length} 个旧的 JSON 历史文件，开始迁移到 SQLite...");

                foreach (var jsonFile in jsonFiles)
                {
                    try
                    {
                        var json = File.ReadAllText(jsonFile);
                        if (string.IsNullOrWhiteSpace(json))
                        {
                            continue;
                        }

                        var messages = JsonConvert.DeserializeObject<List<Message>>(json);
                        if (messages is not null && messages.Count > 0)
                        {
                            // 从文件名提取提供商名称
                            var fileName = Path.GetFileNameWithoutExtension(jsonFile);
                            var provider = fileName.Replace("chat_history_", "").Replace("chat_history", "default");

                            _database.AddMessages(provider, messages);
                            Logger.Log($"已迁移 {messages.Count} 条消息从 {Path.GetFileName(jsonFile)}");
                        }

                        // 备份旧文件
                        var backupPath = jsonFile + ".backup";
                        File.Move(jsonFile, backupPath);
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"迁移文件 {Path.GetFileName(jsonFile)} 失败: {ex.Message}");
                    }
                }

                // 标记迁移完成
                File.WriteAllText(migrationFlagFile, DateTime.Now.ToString());
                Logger.Log("JSON 到 SQLite 迁移完成");
            }
            catch (Exception ex)
            {
                Logger.Log($"迁移过程出错: {ex.Message}");
            }
        }
    }
}
