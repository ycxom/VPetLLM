using VPetLLM.Handlers.State;
using VPetLLM.Infrastructure.Configuration;
using Microsoft.Data.Sqlite;

namespace VPetLLM
{
    public partial class Setting
    {
        public LLMType Provider { get; set; } = LLMType.Ollama;
        public string LastSelectedChannelType { get; set; } = "OpenAI";
        public string Language { get; set; } = "zh-hans";
        public string PromptLanguage { get; set; } = "zh";
        public OllamaSetting Ollama { get; set; } = new OllamaSetting();
        public OpenAISetting OpenAI { get; set; } = new OpenAISetting();
        public GeminiSetting Gemini { get; set; } = new GeminiSetting();
        public FreeSetting Free { get; set; } = new FreeSetting();
        public LMStudioSetting LMStudio { get; set; } = new LMStudioSetting();
        public string AiName { get; set; } = "虚拟宠物";
        public string UserName { get; set; } = "主人";
        public string Role { get; set; } = "你是一个可爱的虚拟宠物助手，请用友好、可爱的语气回应我。";
        /// <summary>
        /// 强调文本，追加到用户消息末尾，格式为 [System: ...]。
        /// "" = 跟随 Prompt.json 语言切换使用默认值；null = 用户主动清空停用；非空字符串 = 用户自定义。
        /// </summary>
        public string? Emphasis { get; set; } = "";

        /// <summary>
        /// 是否把样貌描述（Prompt.json 的 Appearance）注入系统提示词。
        /// 换皮肤时由 <see cref="Core.Services.AppearancePolicy"/> 自动重置：默认皮肤开、其他皮肤关。
        /// </summary>
        public bool EnableAppearance { get; set; } = true;

        /// <summary>
        /// 上次为 <see cref="EnableAppearance"/> 做自动判断时的桌宠皮肤名，和当前皮肤不一致即视为换过皮肤。
        /// </summary>
        public string AppearancePetGraph { get; set; } = "";

        public bool FollowVPetName { get; set; } = true;
        public bool KeepContext { get; set; } = true;

        /// <summary>
        /// 是否把推理模型的思考内容（&lt;think&gt;…&lt;/think&gt; 等标记块）记录进对话历史。
        ///
        /// 关闭后，存入历史的 assistant 消息会先经 <see cref="Utils.Common.ReasoningFilter"/>
        /// 剥掉思考块再落库 —— 上下文更干净、更省 token，代价是模型下一轮看不到自己上一轮的
        /// 思考过程。不影响气泡/语音（那一层本来就 always 剥），也不影响本轮解析。
        /// </summary>
        public bool RecordThinkingInContext { get; set; } = true;
        public bool SeparateChatByProvider { get; set; } = false;
        public bool LogAutoScroll { get; set; } = true;
        public int MaxLogCount { get; set; } = 1000;
        public bool EnableAction { get; set; } = true;
        public bool EnableBuy { get; set; } = true;
        public bool EnableState { get; set; } = true;
        public bool EnableExtendedState { get; set; } = false;
        public bool ReduceInputTokenUsage { get; set; } = false;
        public bool EnableActionExecution { get; set; } = true;
        public int SayTimeMultiplier { get; set; } = 200;
        public int SayTimeMin { get; set; } = 2000;
        public bool EnableMove { get; set; } = true;
        public bool EnableTime { get; set; } = true;
        public bool EnableHistoryCompression { get; set; } = false;
        public CompressionTriggerMode CompressionMode { get; set; } = CompressionTriggerMode.MessageCount;
        public int HistoryCompressionThreshold { get; set; } = 20;
        public int HistoryCompressionTokenThreshold { get; set; } = 4000;
        public int CompressionRetainCount { get; set; } = 4;
        public bool EnableAIRetainCount { get; set; } = false;
        public bool EnableCompressionRecords { get; set; } = false;

        /// <summary>
        /// 模型上下文窗口的 token 上限。组装好的 prompt 超过其 82% 时会丢弃窗口中最旧的一半消息。
        /// 0 或负数表示不设上限（此时 prompt 大小无保证）。
        /// </summary>
        public int MaxContextTokens { get; set; } = 0;

        /// <summary>
        /// 滚动总结自身的 token 上限。0 表示自动取 MaxContextTokens 的 15%（MaxContextTokens 未设置时不限制）。
        /// </summary>
        public int MaxSummaryTokens { get; set; } = 0;

        /// <summary>
        /// 单次请求 messages 数组的条数上限。0 或负数表示不限制。
        /// 部分 API 限制的是条数而非 token（Free 通道上限 1000 条）。
        /// </summary>
        public int MaxContextMessages { get; set; } = 0;

        // 上下文溢出模式（新机制：不压缩，溢出超出阈值的聊天内容）
        public ContextOverflowMode OverflowMode { get; set; } = ContextOverflowMode.Overflow;
        public bool EnableExpertMemoryRetrieval { get; set; } = false;
        public int ExpertMemoryContextLength { get; set; } = 500;

        /// <summary>记忆检索的向量（语义）检索配置。</summary>
        public EmbeddingSetting Embedding { get; set; } = new EmbeddingSetting();

        public bool EnablePlugin { get; set; } = true;

        /// <summary>
        /// 原生工具调用（function calling）的总闸。
        ///
        /// 真正决定开不开的是各节点上的 EnableToolCall（默认 false，有 UI 开关）——
        /// 模型支不支持 tools 本来就是一个模型一个样。这里默认 true，只作为
        /// "整个特性一键停用"的兜底，改它需要直接编辑配置文件。
        /// </summary>
        public bool EnableNativeToolCall { get; set; } = true;

        /// <summary>
        /// 同一条调用（工具名 + 参数完全一致）连续重复几次判定为打转。
        /// 判据只认"完全相同"，不做模糊匹配 —— 越复杂越容易把正常行为误判成异常。
        /// </summary>
        public int ToolCallRepeatLimit { get; set; } = 5;

        /// <summary>
        /// 一轮对话最多执行几次工具调用。这是兜底，不是正常的停止条件
        /// （正常靠 <see cref="ToolCallRepeatLimit"/>）。设太小会误伤递进式取证：
        /// 模型查完 CPU 查内存、查完内存查显卡，几条命令各不相同却被当成打转。
        /// </summary>
        public int ToolCallMaxIterations { get; set; } = 10;

        /// <summary>
        /// 插件调用的"让出"时限（秒）。超过这个时间还没返回，就先把控制权交回给桌宠，
        /// 让它能开口说话，插件继续在后台跑完再自动回灌结果。0 表示关闭（一直阻塞等到底）。
        /// 取自 codex code-mode 的 yield_time_ms 语义。
        /// </summary>
        public int PluginYieldSeconds { get; set; } = 5;
        public List<ToolSetting> Tools { get; set; } = new List<ToolSetting>();
        public bool ShowUninstallWarning { get; set; } = true;
        public TTSSetting TTS { get; set; } = new TTSSetting();
        public ProxySetting Proxy { get; set; } = new ProxySetting();
        public ModelCacheSetting ModelCache { get; set; } = new ModelCacheSetting();
        public PluginStoreSetting PluginStore { get; set; } = new PluginStoreSetting();
        public TouchFeedbackSettings TouchFeedback { get; set; } = new TouchFeedbackSettings();
        public bool EnableBuyFeedback { get; set; } = true;
        public bool EnableLiveMode { get; set; } = false;

        /// <summary>
        /// LLM 回复期间是否独占气泡：这段时间里其它插件（以及宿主自己的闲置说话、
        /// 打工播报）的气泡请求会被静默吞掉，不会把正在念的回复顶掉。
        ///
        /// 吞掉不等于拦截——调用方看到的是一次正常返回的调用，不会因此抛异常或卡住。
        /// 见 <see cref="Utils.UI.BubbleGuard"/>。
        /// </summary>
        public bool EnableBubbleExclusive { get; set; } = true;
        public bool LimitStateChanges { get; set; } = true;
        public bool EnableVPetSettingsControl { get; set; } = false;

        // 流式传输批处理优化设置
        public bool EnableStreamingBatch { get; set; } = true;
        public int StreamingBatchWindowMs { get; set; } = 100;

        /// <summary>
        /// 是否合并短时间内的多路灌入（触摸、插件回执、用户输入、语音…）为一次 LLM 请求。
        /// 关闭后每条灌入单独派发，前一条输出结束后才开始下一条。
        /// 见 <see cref="Utils.Common.ChatDispatcher"/>。
        /// </summary>
        public bool EnableChatCoalescing { get; set; } = true;

        /// <summary>
        /// 灌入合并的静默窗口（毫秒）：这么久没有新灌入就收批发出，窗口内每来一条就重新计时。
        /// 0 表示不等待，只做串行化。
        /// </summary>
        public int ChatCoalesceWindowMs { get; set; } = 200;

        /// <summary>
        /// 灌入持续不断时的收批上限（毫秒），防止静默窗口被无限续期导致请求永远发不出去。
        /// </summary>
        public int ChatCoalesceMaxWaitMs { get; set; } = 1000;
        public RateLimiterSetting RateLimiter { get; set; } = new RateLimiterSetting();
        public ASRSetting ASR { get; set; } = new ASRSetting();
        public RecordSettings Records { get; set; } = new RecordSettings();
        public bool EnableMediaPlayback { get; set; } = true;
        public MediaPlaybackSetting MediaPlayback { get; set; } = new MediaPlaybackSetting();
        public Configuration.FloatingSidebarSettings FloatingSidebar { get; set; } = new Configuration.FloatingSidebarSettings();
        public Configuration.ScreenshotSettings Screenshot { get; set; } = new Configuration.ScreenshotSettings();

        /// <summary>
        /// LLM 请求超时时间（秒），0 表示使用默认值（120秒）
        /// </summary>
        public int LLMRequestTimeoutSeconds { get; set; } = 120;

        /// <summary>
        /// 是否启用降级功能
        /// </summary>
        public bool EnableFallback { get; set; } = false;

        /// <summary>
        /// 是否启用自动诊断（连续5次AI请求失败时自动运行）
        /// </summary>
        public bool EnableAutoDiagnostic { get; set; } = true;

        /// <summary>
        /// 是否启用启动时的代理自动优化（检测中国大陆网络环境并弹窗建议启用插件商店镜像、
        /// 主动测试各渠道直连/代理连通性并推荐代理模式；仅在检测到可优化项时弹窗，用户确认后才应用）
        /// </summary>
        public bool EnableStartupProxyOptimization { get; set; } = true;

        /// <summary>
        /// 用户已经处理过（应用或忽略）的启动代理建议签名，格式 "Key=RecommendedValue"。
        ///
        /// 存在的理由：光靠"应用后设置变了、下次自然不会再生成同一条建议"是不够的 ——
        /// 只要有一条建议应用不下去（例如目标设置项根本不存在），弹窗就会每次启动重来一遍。
        /// 记下用户的决定，才能保证"点过就不再问"。
        /// </summary>
        public List<string> HandledProxyRecommendations { get; set; } = new();

        /// <summary>
        /// 新手引导走完或被跳过。之后不再自动弹，只能从设置里手动重开。
        /// </summary>
        public bool OnboardingCompleted { get; set; } = false;

        /// <summary>
        /// 打开设置时进简易模式。默认关：老用户升级后还是原来的完整窗口，
        /// 只有首次引导带进来的新手才切过去。
        /// </summary>
        public bool UseSimpleSettings { get; set; } = false;

        /// <summary>
        /// 每次启动都打开新手引导，方便反复检查引导界面。不算首次引导，不会切换设置模式。
        /// </summary>
        public bool ShowOnboardingOnStartup { get; set; } = false;

        /// <summary>
        /// 降级提供商配置列表
        /// </summary>
        public List<ProviderFallbackConfig> FallbackProviders { get; set; } = new();

        private readonly string _path;
        private static ISettingStorage? _storage;
        private readonly string? _instanceId;
        private readonly bool _isTransient;

        /// <summary>本次加载没读到任何已存设置。只在构造期间有意义。</summary>
        private bool _freshInstall;

        /// <summary>
        /// 只给全新安装的用户打开的功能。属性默认值仍然是关：老用户库里没存过这一项时
        /// 按「不写=关闭」处理，不会因为升级被悄悄打开；新用户这里显式写成开，随下一次保存落库，
        /// 之后在设置里关掉就一直是关。
        /// </summary>
        public void ApplyNewUserDefaults()
        {
            // 云端免费向量：用于记忆检索的语义召回和长上下文总结的语义去重。
            // 云端没下发配置时 CreateFreeEmbeddingProvider 返回 null，向量路自动缺席
            Embedding ??= new EmbeddingSetting();
            Embedding.Enable = true;
            Embedding.Source = EmbeddingSourceMode.Free;
        }

        // 语音提供商只需要当前的 TTS 和代理。普通构造会打开用户库、迁移配置，
        // 还会替换所有实例共用的 _storage，不能用临时目录来创建语音配置。
        internal Setting(TTSSetting tts, ProxySetting? proxy)
        {
            _isTransient = true;
            _path = string.Empty;
            TTS = tts;
            if (proxy is not null) Proxy = proxy;
        }

        public Setting(string path, string? instanceId = null)
        {
            _path = Path.Combine(path, "VPetLLM.json");
            _instanceId = instanceId;

            // 本轮加载是否读到了明文 API Key（已发布版本写进库里的都是明文），加载完成后据此转换
            SecretProtector.SawPlaintext = false;

            // Initialize storage system
            InitializeStorage(path, instanceId);
            
            // Load settings from storage
            LoadSettings();
            
            // Ensure all properties have default values (legacy compatibility)
            EnsureDefaultValues();

            if (_freshInstall)
                ApplyNewUserDefaults();

            // 旧的"提供商 + 节点"选路规则折算成统一渠道（只做一次）
            try
            {
                var migrated = UnifyChannelsIfNeeded();
                SyncPrimaryProvider();
                if (migrated) Save();
            }
            catch (Exception ex)
            {
                Logger.Log($"渠道统一迁移失败: {ex.Message}");
            }

            // 已发布版本把 API Key 明文存在 settings.db 里：读到明文就整体重写成密文，并清掉残留副本
            ProtectStoredSecretsIfNeeded();
        }

        /// <summary>
        /// 加载时读到了明文 API Key（来自已发布版本写下的 settings.db / 旧 JSON）：
        /// 整体 Save 一遍（密钥字段经 ProtectedStringConverter 变成密文），
        /// 再清掉各处残留的明文副本——不清的话加密就形同虚设：
        /// 迁移旧 JSON 时留下的 .backup、BackupManager 在保存前写的整库备份（最多 5 份）、
        /// 从备份恢复前留下的应急副本，以及 SQLite 改写行之后留在空闲页/WAL 里的旧明文。
        /// 任何一步失败只记日志：密钥此时要么已是密文，要么还是原样，不会丢。
        /// </summary>
        private void ProtectStoredSecretsIfNeeded()
        {
            if (!SecretProtector.SawPlaintext)
                return;

            try
            {
                Save();
                Logger.Log("检测到明文 API Key，已转为加密存储");

                ProtectLegacyJsonBackup();

                if (_storage is SQLiteSettingStorage sqliteStorage)
                    sqliteStorage.PurgeResidualPlaintext();

                SecretProtector.SawPlaintext = false;
            }
            catch (Exception ex)
            {
                Logger.Log($"API Key 加密存储转换失败（下次启动重试）: {ex.Message}");
            }
        }

        /// <summary>
        /// 旧版 JSON 迁移时留下的 VPetLLM.json.backup 原地转成“密钥已加密”的版本：
        /// 不删，因为 LoadPluginData 在工具表为空时会从它恢复 Tools；那里读取走转换器，密文照常解得开
        /// </summary>
        private void ProtectLegacyJsonBackup()
        {
            try
            {
                var backupPath = _path + ".backup";
                if (!File.Exists(backupPath))
                    return;

                var original = File.ReadAllText(backupPath);
                var protectedText = SecretProtector.ProtectJsonSecrets(original);
                var tmp = backupPath + ".tmp";
                File.WriteAllText(tmp, protectedText);
                File.Move(tmp, backupPath, overwrite: true);
                Logger.Log($"旧 JSON 备份中的明文 API Key 已转为加密: {backupPath}");
            }
            catch (Exception ex)
            {
                Logger.Log($"处理旧 JSON 备份失败（其中可能含明文密钥，建议手动删除）: {ex.Message}");
            }
        }

        private void InitializeStorage(string path, string? instanceId)
        {
            try
            {
                // Check if JSON file exists for migration
                var jsonPath = Path.Combine(path, "VPetLLM.json");
                var needsMigration = File.Exists(jsonPath);

                // Try SQLite first
                _storage = new SQLiteSettingStorage(path, instanceId);
                if (_storage.Initialize(instanceId))
                {
                    
                    // If JSON file exists, perform migration
                    if (needsMigration)
                    {
                        Logger.Log($"JSON file found at {jsonPath}, starting migration...");
                        
                        try
                        {
                            // Load JSON using the original method (JsonConvert.PopulateObject)
                            var json = File.ReadAllText(jsonPath);
                            if (!string.IsNullOrWhiteSpace(json))
                            {
                                Logger.Log($"Read {json.Length} characters from JSON file");
                                
                                // Populate this instance with JSON data
                                JsonConvert.PopulateObject(json, this, PopulateSettings);
                                Logger.Log("Successfully loaded settings from JSON");

                                DeduplicateSidebarButtons();

                                // Save to SQLite
                                _storage.Save(this);
                                Logger.Log("Successfully saved settings to SQLite");
                                
                                // Save provider nodes and plugin data
                                if (_storage is SQLiteSettingStorage sqliteStorage)
                                {
                                    SaveProviderNodes(sqliteStorage);
                                    Logger.Log("Successfully saved provider nodes and plugin data");
                                }
                                
                                // Create backup of JSON file（其中的 API Key 写成密文版本，不留明文副本）
                                var backupPath = jsonPath + ".backup";
                                File.WriteAllText(backupPath, SecretProtector.ProtectJsonSecrets(json));
                                Logger.Log($"Created backup: {backupPath}");
                                
                                // Delete original JSON file to mark migration as complete
                                File.Delete(jsonPath);
                                Logger.Log($"Deleted original JSON file: {jsonPath}");
                                Logger.Log("Migration completed successfully!");
                            }
                            else
                            {
                                Logger.Log("JSON file is empty, skipping migration");
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.Log($"Migration failed: {ex.Message}");
                            Logger.Log($"Stack trace: {ex.StackTrace}");
                            Logger.Log("Will continue using SQLite with default values");
                        }
                    }
                    
                    return;
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"SQLite initialization failed: {ex.Message}, falling back to JSON");
            }

            // Fallback to JSON
            Logger.Log("Using JSON storage as fallback");
            _storage = new JSONSettingStorage(_path);
            _storage.Initialize(instanceId);
        }

        /// <summary>
        /// 读设置用。Newtonsoft 往已有对象里填充时默认往已有 List 里追加：构造时带默认项的列表
        /// （FloatingSidebar.EnabledButtons）每启动一次就多一份默认项，实机上已经叠到上百项，
        /// 重启后第一次保存也就永远"有改动"。列表改成整体替换，对象和字典照旧就地填充
        /// </summary>
        private static readonly JsonSerializerSettings PopulateSettings = new()
        {
            ContractResolver = new ReplaceListsContractResolver()
        };

        private sealed class ReplaceListsContractResolver : Newtonsoft.Json.Serialization.DefaultContractResolver
        {
            protected override Newtonsoft.Json.Serialization.JsonProperty CreateProperty(
                System.Reflection.MemberInfo member, MemberSerialization memberSerialization)
            {
                var property = base.CreateProperty(member, memberSerialization);
                if (property.PropertyType is { IsArray: false } type && typeof(System.Collections.IList).IsAssignableFrom(type))
                    property.ObjectCreationHandling = ObjectCreationHandling.Replace;
                return property;
            }
        }

        /// <summary>
        /// 以前每次启动都往 EnabledButtons 里追加一份默认按钮，已经叠出来的重复项在这里去掉
        /// </summary>
        private void DeduplicateSidebarButtons()
        {
            if (FloatingSidebar?.EnabledButtons is not { Count: > 0 } buttons)
                return;

            var uniqueButtons = buttons.Distinct().ToList();
            if (uniqueButtons.Count != buttons.Count)
            {
                Logger.Log($"Deduplicating FloatingSidebar.EnabledButtons: {buttons.Count} -> {uniqueButtons.Count}");
                FloatingSidebar.EnabledButtons = uniqueButtons;
            }
        }

        private void LoadSettings()
        {
            try
            {
                if (_storage == null)
                {
                    Logger.Log("Storage not initialized, using default settings");
                    return;
                }

                // For SQLite storage, we need to get the JSON string and use PopulateObject
                // to avoid calling the constructor
                if (_storage is SQLiteSettingStorage sqliteStorage)
                {
                    var json = sqliteStorage.LoadAsJson();
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        JsonConvert.PopulateObject(json, this, PopulateSettings);
                        DeduplicateSidebarButtons();

                        // Load provider nodes from provider_nodes table
                        LoadProviderNodes(sqliteStorage);
                        LoadModelCache(sqliteStorage);
                    }
                    else
                    {
                        // 库里一条设置都没有：全新安装（旧 JSON 迁移会先写进库，不会走到这里）
                        _freshInstall = true;
                    }
                }
                else
                {
                    // For JSON storage, use the normal Load method
                    var loadedSettings = _storage.Load<Setting>();
                    if (loadedSettings != null)
                    {
                        CopyPropertiesFrom(loadedSettings);
                        Logger.Log("Settings loaded successfully from JSON storage");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Failed to load settings: {ex.Message}");
                Logger.Log($"Stack trace: {ex.StackTrace}");
                // Continue with default values
            }
        }

        /// <summary>
        /// Load provider nodes from provider_nodes table
        /// </summary>
        private void LoadProviderNodes(SQLiteSettingStorage sqliteStorage)
        {
            try
            {
                var connection = sqliteStorage.GetConnection();
                if (connection == null)
                {
                    Logger.Log("Cannot load provider nodes: database connection is null");
                    return;
                }

                var nodeService = new ProviderNodeService(connection);

                // Load OpenAI nodes
                var openAINodeConfigs = nodeService.GetNodeConfigs<OpenAINodeSetting>("OpenAI", enabledOnly: false);
                if (openAINodeConfigs.Count > 0)
                {
                    OpenAI.OpenAINodes = openAINodeConfigs;
                }

                // Load Gemini nodes
                var geminiNodeConfigs = nodeService.GetNodeConfigs<GeminiNodeSetting>("Gemini", enabledOnly: false);
                if (geminiNodeConfigs.Count > 0)
                {
                    Gemini.GeminiNodes = geminiNodeConfigs;
                }

                _providerNodesLoaded = true;

                // Load plugin/tool data
                LoadPluginData(connection);
            }
            catch (Exception ex)
            {
                Logger.Log($"Failed to load provider nodes: {ex.Message}");
                Logger.Log($"Stack trace: {ex.StackTrace}");
                // Continue with nodes from settings table (backward compatibility)
            }
        }

        /// <summary>
        /// Load plugin/tool data from plugin_data table
        /// </summary>
        private void LoadPluginData(SqliteConnection connection)
        {
            try
            {
                var pluginService = new PluginDataService(connection);

                // Load tools
                var toolConfigs = pluginService.GetPluginConfigs<ToolSetting>("Tool", enabledOnly: false);
                if (toolConfigs.Count > 0)
                {
                    Tools = toolConfigs;
                    Logger.Log($"Loaded {toolConfigs.Count} tools from plugin_data table");
                }
                else
                {
                    Logger.Log("No tools found in plugin_data table, attempting recovery...");
                    
                    // Try to recover from JSON backup file
                    var jsonBackupPath = _path + ".backup";
                    if (File.Exists(jsonBackupPath))
                    {
                        Logger.Log($"Found JSON backup at {jsonBackupPath}, attempting to recover Tools data...");
                        
                        try
                        {
                            var jsonBackup = File.ReadAllText(jsonBackupPath);
                            var backupSettings = JsonConvert.DeserializeObject<Setting>(jsonBackup);
                            
                            if (backupSettings?.Tools != null && backupSettings.Tools.Count > 0)
                            {
                                Logger.Log($"Found {backupSettings.Tools.Count} tools in JSON backup, migrating to plugin_data table...");
                                
                                for (int i = 0; i < backupSettings.Tools.Count; i++)
                                {
                                    var tool = backupSettings.Tools[i];
                                    var pluginId = pluginService.AddPlugin(
                                        name: tool.Name,
                                        type: "Tool",
                                        config: tool,
                                        enabled: tool.IsEnabled,
                                        displayOrder: i
                                    );
                                    
                                    if (pluginId > 0)
                                    {
                                        Logger.Log($"Recovered tool '{tool.Name}' to plugin_data table (ID: {pluginId})");
                                    }
                                }
                                
                                // Reload tools from plugin_data table
                                Tools = pluginService.GetPluginConfigs<ToolSetting>("Tool", enabledOnly: false);
                                Logger.Log($"Successfully recovered {Tools.Count} tools from JSON backup");
                            }
                            else
                            {
                                Logger.Log("No tools found in JSON backup");
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.Log($"Failed to recover tools from JSON backup: {ex.Message}");
                        }
                    }
                    else
                    {
                        Logger.Log($"JSON backup not found at {jsonBackupPath}");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Failed to load plugin data: {ex.Message}");
                Logger.Log($"Stack trace: {ex.StackTrace}");
                // Continue with tools from settings table (backward compatibility)
            }
        }

        private void CopyPropertiesFrom(Setting source)
        {
            // Copy all public properties from source to this instance
            var properties = typeof(Setting).GetProperties();
            foreach (var property in properties)
            {
                if (property.CanRead && property.CanWrite && property.Name != "_path" && property.Name != "_storage" && property.Name != "_instanceId")
                {
                    try
                    {
                        var value = property.GetValue(source);
                        if (value != null)
                        {
                            property.SetValue(this, value);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"Failed to copy property {property.Name}: {ex.Message}");
                    }
                }
            }
        }

        private void EnsureDefaultValues()
        {
            if (Ollama is null)
            {
                Ollama = new OllamaSetting();
            }
            if (OpenAI is null)
            {
                OpenAI = new OpenAISetting();
            }
            if (Gemini is null)
            {
                Gemini = new GeminiSetting();
            }
            if (Free is null)
            {
                Free = new FreeSetting();
            }
            if (Proxy is null)
            {
                Proxy = new ProxySetting();
            }
            if (ModelCache is null)
            {
                ModelCache = new ModelCacheSetting();
            }
            if (PluginStore is null)
            {
                PluginStore = new PluginStoreSetting();
            }
            if (TTS is null)
            {
                TTS = new TTSSetting();
            }
            if (TouchFeedback is null)
            {
                TouchFeedback = new TouchFeedbackSettings();
            }
            if (Tools is null)
            {
                Tools = new List<ToolSetting>();
            }
            if (RateLimiter is null)
            {
                RateLimiter = new RateLimiterSetting();
            }
            if (ASR is null)
            {
                ASR = new ASRSetting();
            }
            if (Records is null)
            {
                Records = new RecordSettings();
            }
            if (MediaPlayback is null)
            {
                MediaPlayback = new MediaPlaybackSetting();
            }
            if (FloatingSidebar is null)
            {
                FloatingSidebar = new Configuration.FloatingSidebarSettings();
            }
            if (Screenshot is null)
            {
                Screenshot = new Configuration.ScreenshotSettings();
            }

            // 确保Screenshot的嵌套配置对象也被正确初始化
            if (Screenshot.OCR is null)
            {
                Screenshot.OCR = new Configuration.OCRSettings();
            }
            if (Screenshot.MultimodalProvider is null)
            {
                Screenshot.MultimodalProvider = new Configuration.MultimodalProviderConfig();
            }
            // 确保MultimodalProvider的SelectedNodes列表被正确初始化
            if (Screenshot.MultimodalProvider.SelectedNodes is null)
            {
                Screenshot.MultimodalProvider.SelectedNodes = new List<Configuration.VisionNodeIdentifier>();
            }

            // 旧版OpenAI单节点配置迁移到多节点结构，避免用户配置丢失
            if (OpenAI is null)
            {
                OpenAI = new OpenAISetting();
            }
            if (OpenAI.OpenAINodes is null)
            {
                OpenAI.OpenAINodes = new List<OpenAINodeSetting>();
            }
            // 若无多节点但旧字段存在，则创建默认节点承载旧配置
            bool hasLegacyOpenAI =
                !string.IsNullOrWhiteSpace(OpenAI.ApiKey) ||
                !string.IsNullOrWhiteSpace(OpenAI.Model) ||
                !string.IsNullOrWhiteSpace(OpenAI.Url) ||
                OpenAI.Temperature != 0.7 ||
                OpenAI.MaxTokens != 2048 ||
                OpenAI.EnableAdvanced ||
                !OpenAI.Enabled ||
                (OpenAI.Name is not null && OpenAI.Name != "OpenAI节点");

            // 渠道统一之后，节点列表就是唯一事实：用户删光了就是删光了。
            // 这里的"旧字段"判断包含 Url 非空，而 Url 有默认值 —— 不加这道闸，删掉最后一个
            // OpenAI 渠道后每次启动都会冒出一个没有 Key 的默认节点，混进路由里报错。
            if (!ChannelsUnified && OpenAI.OpenAINodes.Count == 0 && hasLegacyOpenAI)
            {
                OpenAI.OpenAINodes.Add(new OpenAINodeSetting
                {
                    ApiKey = OpenAI.ApiKey,
                    Model = OpenAI.Model,
                    Url = OpenAI.Url,
                    Temperature = OpenAI.Temperature,
                    MaxTokens = OpenAI.MaxTokens,
                    EnableAdvanced = OpenAI.EnableAdvanced,
                    Enabled = OpenAI.Enabled,
                    Name = string.IsNullOrWhiteSpace(OpenAI.Name) ? "OpenAI节点" : OpenAI.Name
                });
            }

            // 修复索引越界
            if (OpenAI.OpenAINodes.Count == 0)
            {
                OpenAI.CurrentNodeIndex = 0;
            }
            else if (OpenAI.CurrentNodeIndex < 0 || OpenAI.CurrentNodeIndex >= OpenAI.OpenAINodes.Count)
            {
                OpenAI.CurrentNodeIndex = 0;
            }

            // 旧版Gemini单节点配置迁移到多节点结构，避免用户配置丢失
            if (Gemini is null)
            {
                Gemini = new GeminiSetting();
            }
            if (Gemini.GeminiNodes is null)
            {
                Gemini.GeminiNodes = new List<GeminiNodeSetting>();
            }
            bool hasLegacyGemini =
                !string.IsNullOrWhiteSpace(Gemini.ApiKey) ||
                !string.IsNullOrWhiteSpace(Gemini.Model) ||
                !string.IsNullOrWhiteSpace(Gemini.Url) ||
                Gemini.Temperature != 0.7 ||
                Gemini.MaxTokens != 2048 ||
                Gemini.EnableAdvanced;

            if (!ChannelsUnified && Gemini.GeminiNodes.Count == 0 && hasLegacyGemini)
            {
                Gemini.GeminiNodes.Add(new GeminiNodeSetting
                {
                    ApiKey = Gemini.ApiKey,
                    Model = Gemini.Model,
                    Url = Gemini.Url,
                    Temperature = Gemini.Temperature,
                    MaxTokens = Gemini.MaxTokens,
                    EnableAdvanced = Gemini.EnableAdvanced,
                    EnableStreaming = Gemini.EnableStreaming,
                    Enabled = true,
                    Name = "Gemini节点"
                });
            }

            if (Gemini.GeminiNodes.Count == 0)
            {
                Gemini.CurrentNodeIndex = 0;
            }
            else if (Gemini.CurrentNodeIndex < 0 || Gemini.CurrentNodeIndex >= Gemini.GeminiNodes.Count)
            {
                Gemini.CurrentNodeIndex = 0;
            }
        }

        public void Save()
        {
            if (_isTransient)
                throw new InvalidOperationException("临时语音配置不能写入用户设置。");

            try
            {
                if (_storage != null)
                {
                    // 宿主约 2 分钟调一次；各部分都是先和库里比，没改动就不写
                    _storage.Save(this);

                    // Save provider nodes to provider_nodes table
                    if (_storage is SQLiteSettingStorage sqliteStorage)
                    {
                        SaveProviderNodes(sqliteStorage);
                        SaveModelCache(sqliteStorage);
                    }
                }
                else
                {
                    // Fallback to old JSON method
                    var json = JsonConvert.SerializeObject(this, Formatting.Indented);
                    File.WriteAllText(_path, json);
                    Logger.Log("Settings saved to JSON (fallback)");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Failed to save settings: {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// Save model cache to model_cache table
        /// </summary>
        private void SaveModelCache(SQLiteSettingStorage sqliteStorage)
        {
            try
            {
                var connection = sqliteStorage.GetConnection();
                if (connection == null)
                {
                    Logger.Log("Cannot save model cache: database connection is null");
                    return;
                }

                // 以前每次保存都把两张表清空再整表插回去；和库里一模一样就不动
                if (ModelCacheMatchesStored(connection))
                    return;

                sqliteStorage.BackupBeforeWrite();

                // Use SQL directly since we don't have a service for this
                using var transaction = connection.BeginTransaction();

                // First clear all existing cache entries
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM model_cache";
                    cmd.ExecuteNonQuery();
                }

                // Save each cache entry
                if (ModelCache?.Cache != null)
                {
                    foreach (var kvp in ModelCache.Cache)
                    {
                        var entry = kvp.Value;
                        var modelsJson = JsonConvert.SerializeObject(entry.Models);
                        var linkedChannelsJson = JsonConvert.SerializeObject(entry.LinkedChannels);

                        using (var cmd = connection.CreateCommand())
                        {
                            cmd.CommandText = @"
                                INSERT OR REPLACE INTO model_cache (cache_key, models_json, linked_channels_json, created_at, updated_at)
                                VALUES (@cacheKey, @modelsJson, @linkedChannelsJson, @createdAt, @updatedAt)";
                            cmd.Parameters.AddWithValue("@cacheKey", kvp.Key);
                            cmd.Parameters.AddWithValue("@modelsJson", modelsJson);
                            cmd.Parameters.AddWithValue("@linkedChannelsJson", linkedChannelsJson);
                            cmd.Parameters.AddWithValue("@createdAt", entry.CreatedAt.ToString("o"));
                            cmd.Parameters.AddWithValue("@updatedAt", entry.UpdatedAt.ToString("o"));
                            cmd.ExecuteNonQuery();
                        }
                    }
                    Logger.Log($"Saved {ModelCache.Cache.Count} model cache entries");
                }

                // Save channel-cache links
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM channel_cache_links";
                    cmd.ExecuteNonQuery();
                }

                if (ModelCache?.ChannelCacheLinks != null)
                {
                    foreach (var kvp in ModelCache.ChannelCacheLinks)
                    {
                        using (var cmd = connection.CreateCommand())
                        {
                            cmd.CommandText = @"
                                INSERT OR REPLACE INTO channel_cache_links (channel_id, cache_key)
                                VALUES (@channelId, @cacheKey)";
                            cmd.Parameters.AddWithValue("@channelId", kvp.Key);
                            cmd.Parameters.AddWithValue("@cacheKey", kvp.Value);
                            cmd.ExecuteNonQuery();
                        }
                    }
                    Logger.Log($"Saved {ModelCache.ChannelCacheLinks.Count} channel-cache links");
                }

                transaction.Commit();
            }
            catch (Exception ex)
            {
                Logger.Log($"Failed to save model cache: {ex.Message}");
            }
        }

        /// <summary>
        /// 库里的模型缓存和内存里是否完全一致：按写入时的同一套序列化方式逐行比
        /// </summary>
        private bool ModelCacheMatchesStored(SqliteConnection connection)
        {
            var cache = ModelCache?.Cache ?? new Dictionary<string, ModelCacheEntry>();
            var links = ModelCache?.ChannelCacheLinks ?? new Dictionary<string, string>();

            var storedCache = new Dictionary<string, string>();
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT cache_key, models_json, linked_channels_json, created_at, updated_at FROM model_cache";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    storedCache[reader.GetString(0)] = string.Join("\n", reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4));
            }

            if (storedCache.Count != cache.Count)
                return false;
            foreach (var kvp in cache)
            {
                var row = string.Join("\n",
                    JsonConvert.SerializeObject(kvp.Value.Models),
                    JsonConvert.SerializeObject(kvp.Value.LinkedChannels),
                    kvp.Value.CreatedAt.ToString("o"),
                    kvp.Value.UpdatedAt.ToString("o"));
                if (!storedCache.TryGetValue(kvp.Key, out var stored) || stored != row)
                    return false;
            }

            var storedLinks = new Dictionary<string, string>();
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT channel_id, cache_key FROM channel_cache_links";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    storedLinks[reader.GetString(0)] = reader.GetString(1);
            }

            return storedLinks.Count == links.Count
                && links.All(kvp => storedLinks.TryGetValue(kvp.Key, out var stored) && stored == kvp.Value);
        }

        /// <summary>
        /// Load model cache from database
        /// </summary>
        private void LoadModelCache(SQLiteSettingStorage sqliteStorage)
        {
            try
            {
                var connection = sqliteStorage.GetConnection();
                if (connection == null)
                {
                    Logger.Log("Cannot load model cache: database connection is null");
                    return;
                }

                ModelCache = new ModelCacheSetting();

                // Load cache entries
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT cache_key, models_json, linked_channels_json, created_at, updated_at FROM model_cache";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var cacheKey = reader.GetString(0);
                        var modelsJson = reader.GetString(1);
                        var linkedChannelsJson = reader.GetString(2);
                        var createdAt = DateTime.Parse(reader.GetString(3));
                        var updatedAt = DateTime.Parse(reader.GetString(4));

                        var entry = new ModelCacheEntry
                        {
                            CacheKey = cacheKey,
                            Models = JsonConvert.DeserializeObject<List<string>>(modelsJson) ?? new List<string>(),
                            LinkedChannels = JsonConvert.DeserializeObject<List<string>>(linkedChannelsJson) ?? new List<string>(),
                            CreatedAt = createdAt,
                            UpdatedAt = updatedAt
                        };
                        ModelCache.Cache[cacheKey] = entry;
                    }
                }

                // Load channel-cache links
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT channel_id, cache_key FROM channel_cache_links";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var channelId = reader.GetString(0);
                        var cacheKey = reader.GetString(1);
                        ModelCache.ChannelCacheLinks[channelId] = cacheKey;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Failed to load model cache: {ex.Message}");
                ModelCache = new ModelCacheSetting();
            }
        }

        /// <summary>
        /// Save provider nodes to provider_nodes table
        /// </summary>
        private void SaveProviderNodes(SQLiteSettingStorage sqliteStorage)
        {
            try
            {
                var connection = sqliteStorage.GetConnection();
                if (connection == null)
                {
                    Logger.Log("Cannot save provider nodes: database connection is null");
                    return;
                }

                var nodeService = new ProviderNodeService(connection);

                // Save OpenAI nodes
                // 空列表也要落库（删光渠道就是删光），但前提是启动时确实从表里读成功过 ——
                // 读失败时内存里的空列表不代表用户意图，拿它去覆盖会把表里的渠道全删掉。
                if (OpenAI?.OpenAINodes != null && (OpenAI.OpenAINodes.Count > 0 || _providerNodesLoaded))
                {
                    SyncNodes(nodeService, sqliteStorage, "OpenAI", OpenAI.OpenAINodes);
                }

                // Save Gemini nodes
                if (Gemini?.GeminiNodes != null && (Gemini.GeminiNodes.Count > 0 || _providerNodesLoaded))
                {
                    SyncNodes(nodeService, sqliteStorage, "Gemini", Gemini.GeminiNodes);
                }

                // Save plugin/tool data
                SavePluginData(sqliteStorage, connection);
            }
            catch (Exception ex)
            {
                Logger.Log($"Failed to save provider nodes: {ex.Message}");
                Logger.Log($"Stack trace: {ex.StackTrace}");
                // Continue anyway - nodes will remain in settings table for backward compatibility
            }
        }

        /// <summary>
        /// Save plugin/tool data to plugin_data table
        /// </summary>
        /// <summary>
        /// 按位置和表里现有的节点逐个比：序列化结果一样就跳过，变了才写，写之前按间隔备份一次
        /// </summary>
        private static void SyncNodes<T>(ProviderNodeService nodeService, SQLiteSettingStorage sqliteStorage, string providerType, List<T> nodes)
            where T : ChannelNodeBase
        {
            // Get existing nodes
            var existingNodes = nodeService.GetNodes(providerType, enabledOnly: false);
            var changed = 0;

            // Update or add nodes
            for (int i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                var nodeData = JsonConvert.SerializeObject(node);

                if (i < existingNodes.Count)
                {
                    if (existingNodes[i].NodeData == nodeData)
                        continue;
                    sqliteStorage.BackupBeforeWrite();
                    nodeService.UpdateNode(existingNodes[i].Id, nodeData);
                }
                else
                {
                    sqliteStorage.BackupBeforeWrite();
                    nodeService.AddNode(providerType, nodeData, node.Enabled);
                }
                changed++;
            }

            // Delete extra nodes if list was shortened
            for (int i = nodes.Count; i < existingNodes.Count; i++)
            {
                sqliteStorage.BackupBeforeWrite();
                nodeService.DeleteNode(existingNodes[i].Id);
                changed++;
            }

            if (changed > 0)
                Logger.Log($"Saved {nodes.Count} {providerType} nodes to provider_nodes table ({changed} changed)");
        }

        private void SavePluginData(SQLiteSettingStorage sqliteStorage, SqliteConnection connection)
        {
            try
            {
                var pluginService = new PluginDataService(connection);

                // Save tools
                if (Tools != null && Tools.Count > 0)
                {
                    // Get existing plugins
                    var existingPlugins = pluginService.GetPlugins("Tool", enabledOnly: false);
                    var changed = 0;

                    // Update or add tools；和节点一样，没变的不重写
                    for (int i = 0; i < Tools.Count; i++)
                    {
                        var tool = Tools[i];
                        var configData = JsonConvert.SerializeObject(tool);

                        if (i < existingPlugins.Count)
                        {
                            if (existingPlugins[i].ConfigData == configData)
                                continue;
                            sqliteStorage.BackupBeforeWrite();
                            pluginService.UpdatePlugin(existingPlugins[i].Id, configData);
                        }
                        else
                        {
                            sqliteStorage.BackupBeforeWrite();
                            pluginService.AddPlugin(tool.Name, "Tool", configData, tool.IsEnabled, i);
                        }
                        changed++;
                    }

                    // Delete extra tools if list was shortened
                    for (int i = Tools.Count; i < existingPlugins.Count; i++)
                    {
                        sqliteStorage.BackupBeforeWrite();
                        pluginService.DeletePlugin(existingPlugins[i].Id);
                        changed++;
                    }

                    if (changed > 0)
                        Logger.Log($"Saved {Tools.Count} tools to plugin_data table ({changed} changed)");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Failed to save plugin data: {ex.Message}");
                Logger.Log($"Stack trace: {ex.StackTrace}");
                // Continue anyway - tools will remain in settings table for backward compatibility
            }
        }

        public class OllamaNodeSetting : ChannelNodeBase
        {
            public OllamaNodeSetting()
            {
                Model = "";
                Name = "Ollama节点";
            }

            public string Url { get; set; } = "http://localhost:11434";

            [JsonIgnore] public override ChannelKind Kind => ChannelKind.Ollama;
            [JsonIgnore] public override string? Endpoint => Url;
        }

        public class OllamaSetting
        {
            public List<OllamaNodeSetting> OllamaNodes { get; set; } = new List<OllamaNodeSetting>();
            public int CurrentNodeIndex { get; set; } = 0;
            public bool EnableLoadBalancing { get; set; } = true;

            public string Url { get; set; } = "http://localhost:11434";
            public string? Model { get; set; }
            public double Temperature { get; set; } = 0.7;
            public int MaxTokens { get; set; } = 2048;
            public bool EnableAdvanced { get; set; } = false;
            public bool EnableStreaming { get; set; } = false;
            public bool EnableVision { get; set; } = false;
            /// <summary>本节点的模型是否支持原生工具调用。需与全局 EnableNativeToolCall 同时开启。</summary>
            public bool EnableToolCall { get; set; } = false;

            /// <summary>
            /// 按 Ollama 地址（<see cref="ContextKey"/>）记的上下文窗口，随请求作为 options.num_ctx 发送；
            /// 没记的地址不发送，用 Ollama 自己的默认值。在「一键化本地部署」里设。
            ///
            /// 为什么要有：Ollama 默认窗口常常只有 4096，而桌宠光系统提示词（角色设定+插件说明+记忆）
            /// 就可能超过，每次对话都报"上下文装不下"。它不像 LM Studio 能在加载模型时设，只能随请求带。
            /// 按地址而不是按渠道记：窗口是那台 Ollama 的属性，同一个 Ollama 下的渠道（含以后新建的）共用。
            /// 不去改 Ollama 自己的 OLLAMA_CONTEXT_LENGTH：要重启服务、影响别的软件、还会和 Ollama 设置页的滑块打架。
            ///
            /// 写入时整张表换新（见 <see cref="SetContextLength"/>），对话线程读到的总是一张完整的表。
            /// </summary>
            public Dictionary<string, int> ContextLengths { get; set; } = new();

            /// <summary>主机:端口，本机的几种写法算同一个。</summary>
            public static string ContextKey(string? url)
            {
                var raw = (url ?? "").Trim();
                if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return raw.TrimEnd('/').ToLowerInvariant();
                var host = uri.IsLoopback ? "localhost" : uri.Host.ToLowerInvariant();
                return $"{host}:{uri.Port}";
            }

            /// <summary>该地址的上下文窗口，0 = 没设（不发送）。</summary>
            public int GetContextLength(string? url)
                => ContextLengths is { } map && map.TryGetValue(ContextKey(url), out var tokens) && tokens > 0 ? tokens : 0;

            /// <summary><paramref name="tokens"/> &lt;= 0 表示恢复 Ollama 默认。</summary>
            public void SetContextLength(string? url, int tokens)
            {
                var next = new Dictionary<string, int>(ContextLengths ?? new Dictionary<string, int>());
                if (tokens > 0) next[ContextKey(url)] = tokens;
                else next.Remove(ContextKey(url));
                ContextLengths = next;
            }

            public OllamaNodeSetting? GetCurrentOllamaSetting(string? purpose = null, HashSet<int>? excludeIndices = null)
            {
                if (OllamaNodes.Count == 0)
                {
                    return new OllamaNodeSetting
                    {
                        Url = Url,
                        Model = Model,
                        Temperature = Temperature,
                        MaxTokens = MaxTokens,
                        EnableAdvanced = EnableAdvanced,
                        EnableStreaming = EnableStreaming,
                        Enabled = true,
                        Name = "Ollama节点"
                    };
                }

                var enabledNodes = OllamaNodes.Where(n => n.Enabled).ToList();
                if (enabledNodes.Count == 0)
                    return null;

                // 排除已失败的节点（用于负载均衡错误转移）
                if (excludeIndices is not null && excludeIndices.Count > 0)
                {
                    enabledNodes = enabledNodes.Where((node, idx) => !excludeIndices.Contains(OllamaNodes.IndexOf(node))).ToList();
                    if (enabledNodes.Count == 0)
                        return null; // 所有节点都已尝试失败
                }

                if (!string.IsNullOrEmpty(purpose))
                {
                    var filtered = enabledNodes.Where(n => IsNodeMatchingPurposes(n, purpose)).ToList();
                    if (filtered.Count == 0)
                        filtered = enabledNodes.Where(n => GetNodePurposes(n).Count == 0).ToList();
                    if (filtered.Count > 0)
                        enabledNodes = filtered;
                }

                if (EnableLoadBalancing)
                {
                    if (CurrentNodeIndex < 0 || CurrentNodeIndex >= enabledNodes.Count)
                        CurrentNodeIndex = 0;
                    var node = enabledNodes[CurrentNodeIndex];
                    CurrentNodeIndex = (CurrentNodeIndex + 1) % enabledNodes.Count;
                    return node;
                }

                if (CurrentNodeIndex < 0 || CurrentNodeIndex >= enabledNodes.Count)
                    CurrentNodeIndex = 0;
                return enabledNodes[CurrentNodeIndex];
            }

            public OllamaNodeSetting? GetNextUntriedNode(HashSet<int> triedIndices, string? purpose = null)
            {
                if (OllamaNodes.Count == 0)
                    return null;
                for (int i = 0; i < OllamaNodes.Count; i++)
                {
                    if (OllamaNodes[i].Enabled && !triedIndices.Contains(i))
                    {
                        if (!string.IsNullOrEmpty(purpose) &&
                            !IsNodeMatchingPurposes(OllamaNodes[i], purpose))
                            continue;
                        return OllamaNodes[i];
                    }
                }
                return null;
            }

            public int GetNodeIndex(OllamaNodeSetting node)
            {
                return OllamaNodes.IndexOf(node);
            }

            public int GetEnabledNodeCount()
            {
                return OllamaNodes.Count(n => n.Enabled);
            }
        }

        public class OpenAINodeSetting : ChannelNodeBase
        {
            public OpenAINodeSetting()
            {
                Model = "gpt-4";
                Name = "OpenAI节点";
            }

            [global::Newtonsoft.Json.JsonConverter(typeof(global::VPetLLM.Utils.Security.ProtectedStringConverter))]
            public string? ApiKey { get; set; }
            public string Url { get; set; } = "https://api.openai.com/v1";

            /// <summary>
            /// 请求协议：Chat Completions 或 Responses。显式选择，不再靠 URL 里有没有
            /// "/responses" 去猜 —— 两种协议的请求体、图片格式、流式事件全都不同，猜错就是 400。
            /// </summary>
            public OpenAIApiFormat ApiFormat { get; set; } = OpenAIApiFormat.ChatCompletions;

            [JsonIgnore]
            public override ChannelKind Kind => ApiFormat == OpenAIApiFormat.Responses
                ? ChannelKind.OpenAIResponses
                : ChannelKind.OpenAIChat;

            [JsonIgnore] public override string? Endpoint => Url;

            public OpenAISetting GetCurrentOpenAISetting()
            {
                return new OpenAISetting
                {
                    ApiKey = this.ApiKey,
                    Model = this.Model,
                    Url = this.Url,
                    Temperature = this.Temperature,
                    MaxTokens = this.MaxTokens,
                    EnableAdvanced = this.EnableAdvanced,
                    EnableStreaming = this.EnableStreaming,
                    Enabled = this.Enabled,
                    Name = this.Name,
                    OpenAINodes = new List<OpenAINodeSetting> { this }
                };
            }
        }

        public class OpenAISetting
        {
            public List<OpenAINodeSetting> OpenAINodes { get; set; } = new List<OpenAINodeSetting>();
            public int CurrentNodeIndex { get; set; } = 0;
            public bool EnableLoadBalancing { get; set; } = true;

            // 向后兼容的属性
            [global::Newtonsoft.Json.JsonConverter(typeof(global::VPetLLM.Utils.Security.ProtectedStringConverter))]
            public string? ApiKey { get; set; }
            public string? Model { get; set; }
            public string Url { get; set; } = "https://api.openai.com/v1";
            public double Temperature { get; set; } = 0.7;
            public int MaxTokens { get; set; } = 2048;
            public bool EnableAdvanced { get; set; } = false;
            public bool EnableStreaming { get; set; } = false;
            public bool Enabled { get; set; } = true;
            public string Name { get; set; } = "OpenAI节点";

            public OpenAINodeSetting? GetCurrentOpenAISetting(string? purpose = null, HashSet<int>? excludeIndices = null)
            {
                // 无节点时回退到兼容配置生成的默认节点（仅当启用时）
                if (OpenAINodes.Count == 0)
                {
                    // 如果兼容配置的节点未启用，返回 null
                    if (!Enabled)
                        return null;

                    return new OpenAINodeSetting
                    {
                        ApiKey = ApiKey,
                        Model = Model,
                        Url = Url,
                        Temperature = Temperature,
                        MaxTokens = MaxTokens,
                        EnableAdvanced = EnableAdvanced,
                        EnableStreaming = EnableStreaming,
                        Enabled = Enabled,
                        Name = Name
                    };
                }

                // 仅在启用的节点间进行选择/轮换
                var enabledNodes = OpenAINodes.Where(n => n.Enabled).ToList();
                if (enabledNodes.Count == 0)
                {
                    // 若没有启用的节点，返回 null 而不是回退到禁用节点
                    return null;
                }

                // 排除已失败的节点（用于负载均衡错误转移）
                if (excludeIndices is not null && excludeIndices.Count > 0)
                {
                    enabledNodes = enabledNodes.Where((node, idx) => !excludeIndices.Contains(OpenAINodes.IndexOf(node))).ToList();
                    if (enabledNodes.Count == 0)
                        return null; // 所有节点都已尝试失败
                }

                // Mode 过滤：三级回退策略
                if (!string.IsNullOrEmpty(purpose))
                {
                    var filtered = enabledNodes.Where(n => IsNodeMatchingPurposes(n, purpose)).ToList();
                    if (filtered.Count == 0)
                        filtered = enabledNodes.Where(n => GetNodePurposes(n).Count == 0).ToList();
                    if (filtered.Count > 0)
                        enabledNodes = filtered;
                }

                if (EnableLoadBalancing)
                {
                    // 轮换到下一个启用的节点
                    // 确保索引在有效范围内
                    if (CurrentNodeIndex < 0 || CurrentNodeIndex >= enabledNodes.Count)
                        CurrentNodeIndex = 0;

                    var node = enabledNodes[CurrentNodeIndex];
                    // 更新索引指向下一个节点（为下次调用准备）
                    CurrentNodeIndex = (CurrentNodeIndex + 1) % enabledNodes.Count;
                    return node;
                }

                // 非负载均衡：如果索引越界，则回退到第一个启用的节点
                if (CurrentNodeIndex < 0 || CurrentNodeIndex >= enabledNodes.Count)
                    CurrentNodeIndex = 0;
                return enabledNodes[CurrentNodeIndex];
            }

            /// <summary>
            /// 获取下一个未尝试过的启用节点（用于容灾）
            /// </summary>
            /// <param name="triedIndices">已尝试过的节点在 OpenAINodes 列表中的索引</param>
            /// <returns>下一个未尝试的启用节点，如果没有则返回 null</returns>
            public OpenAINodeSetting? GetNextUntriedNode(HashSet<int> triedIndices, string? purpose = null)
            {
                if (OpenAINodes.Count == 0)
                    return null;

                // 查找未尝试过且启用的节点
                for (int i = 0; i < OpenAINodes.Count; i++)
                {
                    if (OpenAINodes[i].Enabled && !triedIndices.Contains(i))
                    {
                        if (!string.IsNullOrEmpty(purpose) &&
                            !IsNodeMatchingPurposes(OpenAINodes[i], purpose))
                            continue;
                        return OpenAINodes[i];
                    }
                }
                return null;
            }

            /// <summary>
            /// 获取指定节点在 OpenAINodes 列表中的索引
            /// </summary>
            public int GetNodeIndex(OpenAINodeSetting node)
            {
                return OpenAINodes.IndexOf(node);
            }

            /// <summary>
            /// 获取所有启用节点的数量
            /// </summary>
            public int GetEnabledNodeCount()
            {
                return OpenAINodes.Count(n => n.Enabled);
            }
        }

        public class GeminiNodeSetting : ChannelNodeBase
        {
            public GeminiNodeSetting()
            {
                Model = "gemini-pro";
                Name = "Gemini节点";
            }

            [global::Newtonsoft.Json.JsonConverter(typeof(global::VPetLLM.Utils.Security.ProtectedStringConverter))]
            public string? ApiKey { get; set; }
            public string Url { get; set; } = "https://generativelanguage.googleapis.com/v1beta";
            public bool UseOpenAIAuth { get; set; } = false;

            [JsonIgnore] public override ChannelKind Kind => ChannelKind.Gemini;
            [JsonIgnore] public override string? Endpoint => Url;
        }

        public class GeminiSetting
        {
            public List<GeminiNodeSetting> GeminiNodes { get; set; } = new List<GeminiNodeSetting>();
            public int CurrentNodeIndex { get; set; } = 0;
            public bool EnableLoadBalancing { get; set; } = true;

            // 向后兼容的属性（用于旧版自动迁移/回退）
            [global::Newtonsoft.Json.JsonConverter(typeof(global::VPetLLM.Utils.Security.ProtectedStringConverter))]
            public string? ApiKey { get; set; }
            public string Model { get; set; } = "gemini-pro";
            public string Url { get; set; } = "https://generativelanguage.googleapis.com/v1beta";
            public double Temperature { get; set; } = 0.7;
            public int MaxTokens { get; set; } = 2048;
            public bool EnableAdvanced { get; set; } = false;
            public bool EnableStreaming { get; set; } = false;

            public GeminiNodeSetting? GetCurrentGeminiSetting(string? purpose = null, HashSet<int>? excludeIndices = null)
            {
                // 无节点时回退到兼容配置生成的默认节点
                if (GeminiNodes.Count == 0)
                {
                    return new GeminiNodeSetting
                    {
                        ApiKey = ApiKey,
                        Model = Model,
                        Url = Url,
                        Temperature = Temperature,
                        MaxTokens = MaxTokens,
                        EnableAdvanced = EnableAdvanced,
                        EnableStreaming = EnableStreaming,
                        Enabled = true,
                        Name = "Gemini节点"
                    };
                }

                // 仅在启用的节点间进行选择/轮换
                var enabledNodes = GeminiNodes.Where(n => n.Enabled).ToList();
                if (enabledNodes.Count == 0)
                {
                    // 若没有启用的节点，返回 null 而不是回退到禁用节点
                    return null;
                }

                // 排除已失败的节点（用于负载均衡错误转移）
                if (excludeIndices is not null && excludeIndices.Count > 0)
                {
                    enabledNodes = enabledNodes.Where((node, idx) => !excludeIndices.Contains(GeminiNodes.IndexOf(node))).ToList();
                    if (enabledNodes.Count == 0)
                        return null; // 所有节点都已尝试失败
                }

                // Mode 过滤：三级回退策略
                if (!string.IsNullOrEmpty(purpose))
                {
                    var filtered = enabledNodes.Where(n => IsNodeMatchingPurposes(n, purpose)).ToList();
                    if (filtered.Count == 0)
                        filtered = enabledNodes.Where(n => GetNodePurposes(n).Count == 0).ToList();
                    if (filtered.Count > 0)
                        enabledNodes = filtered;
                }

                if (EnableLoadBalancing)
                {
                    // 轮换到下一个启用的节点
                    // 确保索引在有效范围内
                    if (CurrentNodeIndex < 0 || CurrentNodeIndex >= enabledNodes.Count)
                        CurrentNodeIndex = 0;

                    var node = enabledNodes[CurrentNodeIndex];
                    // 更新索引指向下一个节点（为下次调用准备）
                    CurrentNodeIndex = (CurrentNodeIndex + 1) % enabledNodes.Count;
                    return node;
                }

                // 非负载均衡：如果索引越界，则回退到第一个启用的节点
                if (CurrentNodeIndex < 0 || CurrentNodeIndex >= enabledNodes.Count)
                    CurrentNodeIndex = 0;
                return enabledNodes[CurrentNodeIndex];
            }

            /// <summary>
            /// 获取下一个未尝试过的启用节点（用于容灾）
            /// </summary>
            /// <param name="triedIndices">已尝试过的节点在 GeminiNodes 列表中的索引</param>
            /// <returns>下一个未尝试的启用节点，如果没有则返回 null</returns>
            public GeminiNodeSetting? GetNextUntriedNode(HashSet<int> triedIndices, string? purpose = null)
            {
                if (GeminiNodes.Count == 0)
                    return null;

                // 查找未尝试过且启用的节点
                for (int i = 0; i < GeminiNodes.Count; i++)
                {
                    if (GeminiNodes[i].Enabled && !triedIndices.Contains(i))
                    {
                        if (!string.IsNullOrEmpty(purpose) &&
                            !IsNodeMatchingPurposes(GeminiNodes[i], purpose))
                            continue;
                        return GeminiNodes[i];
                    }
                }
                return null;
            }

            /// <summary>
            /// 获取指定节点在 GeminiNodes 列表中的索引
            /// </summary>
            public int GetNodeIndex(GeminiNodeSetting node)
            {
                return GeminiNodes.IndexOf(node);
            }

            /// <summary>
            /// 获取所有启用节点的数量
            /// </summary>
            public int GetEnabledNodeCount()
            {
                return GeminiNodes.Count(n => n.Enabled);
            }
        }

        public class FreeNodeSetting : ChannelNodeBase
        {
            public FreeNodeSetting()
            {
                Model = null;
                Name = "Free";
            }

            [JsonIgnore] public override ChannelKind Kind => ChannelKind.Free;
        }

        public class FreeSetting
        {
            public List<FreeNodeSetting> FreeNodes { get; set; } = new List<FreeNodeSetting>();
            public int CurrentNodeIndex { get; set; } = 0;
            public bool EnableLoadBalancing { get; set; } = true;

            public string? Model { get; set; }
            /// <summary>当前 Free 节点的思考强度（由 UI 从选中节点同步过来，供 FreeChatCore 读取）。</summary>
            public ThinkingEffort ThinkingEffort { get; set; } = ThinkingEffort.Default;
            public double Temperature { get; set; } = 0.7;
            public int MaxTokens { get; set; } = 2048;
            public bool EnableAdvanced { get; set; } = false;
            public bool EnableStreaming { get; set; } = false;
            public bool EnableVision { get; set; } = false;
            /// <summary>本节点的模型是否支持原生工具调用。需与全局 EnableNativeToolCall 同时开启。</summary>
            public bool EnableToolCall { get; set; } = false;
        }

        public class LMStudioNodeSetting : ChannelNodeBase
        {
            public LMStudioNodeSetting()
            {
                Model = "";
                Name = "LM Studio节点";
            }

            public string Url { get; set; } = "http://localhost:1234";

            [JsonIgnore] public override ChannelKind Kind => ChannelKind.LMStudio;
            [JsonIgnore] public override string? Endpoint => Url;
        }

        public class LMStudioSetting
        {
            public List<LMStudioNodeSetting> LMStudioNodes { get; set; } = new List<LMStudioNodeSetting>();
            public int CurrentNodeIndex { get; set; } = 0;
            public bool EnableLoadBalancing { get; set; } = true;

            public string Url { get; set; } = "http://localhost:1234";
            public string? Model { get; set; }
            public double Temperature { get; set; } = 0.7;
            public int MaxTokens { get; set; } = 2048;
            public bool EnableAdvanced { get; set; } = false;
            public bool EnableStreaming { get; set; } = false;
            public bool EnableVision { get; set; } = false;
            /// <summary>本节点的模型是否支持原生工具调用。需与全局 EnableNativeToolCall 同时开启。</summary>
            public bool EnableToolCall { get; set; } = false;

            public LMStudioNodeSetting? GetCurrentLMStudioSetting(string? purpose = null, HashSet<int>? excludeIndices = null)
            {
                if (LMStudioNodes.Count == 0)
                {
                    return new LMStudioNodeSetting
                    {
                        Url = Url,
                        Model = Model,
                        Temperature = Temperature,
                        MaxTokens = MaxTokens,
                        EnableAdvanced = EnableAdvanced,
                        EnableStreaming = EnableStreaming,
                        Enabled = true,
                        Name = "LM Studio节点"
                    };
                }

                var enabledNodes = LMStudioNodes.Where(n => n.Enabled).ToList();
                if (enabledNodes.Count == 0)
                    return null;

                // 排除已失败的节点（用于负载均衡错误转移）
                if (excludeIndices is not null && excludeIndices.Count > 0)
                {
                    enabledNodes = enabledNodes.Where((node, idx) => !excludeIndices.Contains(LMStudioNodes.IndexOf(node))).ToList();
                    if (enabledNodes.Count == 0)
                        return null; // 所有节点都已尝试失败
                }

                if (!string.IsNullOrEmpty(purpose))
                {
                    var filtered = enabledNodes.Where(n => IsNodeMatchingPurposes(n, purpose)).ToList();
                    if (filtered.Count == 0)
                        filtered = enabledNodes.Where(n => GetNodePurposes(n).Count == 0).ToList();
                    if (filtered.Count > 0)
                        enabledNodes = filtered;
                }

                if (EnableLoadBalancing)
                {
                    if (CurrentNodeIndex < 0 || CurrentNodeIndex >= enabledNodes.Count)
                        CurrentNodeIndex = 0;
                    var node = enabledNodes[CurrentNodeIndex];
                    CurrentNodeIndex = (CurrentNodeIndex + 1) % enabledNodes.Count;
                    return node;
                }

                if (CurrentNodeIndex < 0 || CurrentNodeIndex >= enabledNodes.Count)
                    CurrentNodeIndex = 0;
                return enabledNodes[CurrentNodeIndex];
            }

            public LMStudioNodeSetting? GetNextUntriedNode(HashSet<int> triedIndices, string? purpose = null)
            {
                if (LMStudioNodes.Count == 0)
                    return null;
                for (int i = 0; i < LMStudioNodes.Count; i++)
                {
                    if (LMStudioNodes[i].Enabled && !triedIndices.Contains(i))
                    {
                        if (!string.IsNullOrEmpty(purpose) &&
                            !IsNodeMatchingPurposes(LMStudioNodes[i], purpose))
                            continue;
                        return LMStudioNodes[i];
                    }
                }
                return null;
            }

            public int GetNodeIndex(LMStudioNodeSetting node)
            {
                return LMStudioNodes.IndexOf(node);
            }

            public int GetEnabledNodeCount()
            {
                return LMStudioNodes.Count(n => n.Enabled);
            }
        }

        public class ProviderFallbackConfig
        {
            public string ProviderType { get; set; } = "";
            public bool IsEnabled { get; set; } = false;
            public int Priority { get; set; } = 0;
        }

        public class ToolSetting
        {
            public string Name { get; set; } = "";
            public string Url { get; set; } = "";
            [global::Newtonsoft.Json.JsonConverter(typeof(global::VPetLLM.Utils.Security.ProtectedStringConverter))]
            public string ApiKey { get; set; } = "";
            public string Description { get; set; } = "";
            public bool IsEnabled { get; set; } = true;
        }
        public enum LLMType
        {
            Ollama,
            OpenAI,
            Gemini,
            Free,
            LMStudio,
            ChatVPet
        }

        public enum CompressionTriggerMode
        {
            MessageCount,  // 按消息数量触发
            TokenCount,    // 按Token数量触发
            Both           // 两者任一达到阈值即触发
        }

        /// <summary>
        /// 上下文溢出模式
        /// </summary>
        /// <summary>
        /// 向量检索配置。作为记忆检索 RRF 融合的第三路，与 BM25、覆盖率并列。
        /// 关闭或后端不可用时该路自动退出，检索仍然工作（只是没有语义召回）。
        /// </summary>
        /// <summary>向量来源：用云端免费 embedding 端点，还是用户自配端点。</summary>
        public enum EmbeddingSourceMode
        {
            Free,    // 云端下发的免费 embedding 端点（协议/地址/模型由云配置决定）
            Custom   // 用户自配端点
        }

        /// <summary>自配端点的协议。Free 来源的协议由云配置内部决定，不看此项。</summary>
        public enum EmbeddingProtocol
        {
            OpenAI,  // OpenAI 兼容 /embeddings（OpenAI、DashScope 兼容模式、vLLM、LM Studio、各类网关）
            Ollama,  // Ollama 原生 /api/embed
            Gemini   // Google Generative Language :batchEmbedContents
        }

        public class EmbeddingSetting
        {
            /// <summary>
            /// 属性默认关闭：需要一个可用的 embedding 端点，且会产生 API 调用。
            /// 全新安装由 <see cref="ApplyNewUserDefaults"/> 显式打开（走 Free 来源）。
            /// </summary>
            public bool Enable { get; set; } = false;

            /// <summary>
            /// 向量来源。默认 Free：优先用云端下发的免费端点；云端未提供该配置时优雅降级
            /// （向量路缺席，检索退化为关键词两路）。用户可切到 Custom 用自己的端点。
            /// </summary>
            public EmbeddingSourceMode Source { get; set; } = EmbeddingSourceMode.Free;

            /// <summary>自配端点使用的协议（Source=Custom 时生效）。</summary>
            public EmbeddingProtocol Protocol { get; set; } = EmbeddingProtocol.OpenAI;

            /// <summary>自配端点 base url。含义随协议而变，见各 Provider 注释。</summary>
            public string Url { get; set; } = "";

            [global::Newtonsoft.Json.JsonConverter(typeof(global::VPetLLM.Utils.Security.ProtectedStringConverter))]
            public string? ApiKey { get; set; }

            /// <summary>Qwen3-Embedding-0.6B 输出 1024 维。</summary>
            public string Model { get; set; } = "Qwen3-Embedding-0.6B";

            /// <summary>单次请求最多嵌入多少条文本。</summary>
            public int MaxBatchSize { get; set; } = 32;

            /// <summary>
            /// 每轮检索后最多为多少条缺向量的文档补齐向量。控制冷启动时的 API 用量：
            /// 不做启动时全量回填，而是让常被检索到的文档先获得向量。
            /// </summary>
            public int MaxBackfillPerRound { get; set; } = 64;

            public int TimeoutSeconds { get; set; } = 10;
        }

        public enum ContextOverflowMode
        {
            Compression,  // 有损压缩（旧机制，默认）
            Overflow      // 溢出模式（新机制：不压缩，超出阈值的聊天内容挤出并总结为记忆点）
        }

        /// <summary>
        /// 推理模型的思考强度（reasoning effort / thinking budget）。
        ///
        /// <see cref="Default"/> = 不发送任何思考相关参数，完全交给服务端/模型默认行为
        /// （即改动前的现状）。其余档位按各家 API 的字段翻译：
        ///   OpenAI/LMStudio/Free → reasoning_effort: minimal|low|medium|high
        ///   OpenAI Responses     → reasoning.effort
        ///   Gemini               → generationConfig.thinkingConfig.thinkingBudget
        ///   Ollama               → think: low|medium|high（老版本只认 bool，字符串对它等价于 true）
        /// 见 <see cref="Utils.Common.ReasoningEffortHelper"/>。
        /// </summary>
        public enum ThinkingEffort
        {
            Default = 0,
            Minimal = 1,
            Low = 2,
            Medium = 3,
            High = 4
        }

        public enum ChannelMode
        {
            Unrestricted = 0,      // 无限制（默认）
            ChatOnly = 1,          // 仅聊天
            CompressionOnly = 2,   // 仅聊天压缩
            MemoryOnly = 3,        // 仅记忆（记忆整理等后台总结）
            DiaryOnly = 4,         // 仅日记
            PluginDefined = 100    // 插件自定义（预留）
        }

        /// <summary>
        /// 渠道代理模式
        /// </summary>
        public enum ChannelProxyMode
        {
            FollowDefault = 0,    // 跟随默认设置
            Direct = 1,           // 直连（不使用代理）
            ForceProxy = 2        // 强制代理（前提：全局代理已启用）
        }

        /// <summary>节点的生效用途集：显式 Purposes 优先，旧数据从 Mode 推导。</summary>
        public static List<string> GetNodePurposes(ChannelNodeBase node)
            => node is ChatVPetNodeSetting ? new() { "Chat" } : node.Purposes ?? PurposesFromMode(node.Mode, node.PluginModeId);

        /// <summary>旧版单选用途折算成用途集。PluginModeId 为空的 PluginDefined 折算成空集（无限制）。</summary>
        public static List<string> PurposesFromMode(ChannelMode mode, string? pluginModeId) => mode switch
        {
            ChannelMode.ChatOnly => new List<string> { "Chat" },
            ChannelMode.CompressionOnly => new List<string> { "Compression" },
            ChannelMode.MemoryOnly => new List<string> { "Memory" },
            ChannelMode.DiaryOnly => new List<string> { "Diary" },
            ChannelMode.PluginDefined => string.IsNullOrEmpty(pluginModeId) ? new List<string>() : new List<string> { pluginModeId },
            _ => new List<string>()
        };

        /// <summary>
        /// 渠道是否服务给定用途：空集 = 无限制（服务一切）；非空 = 集合包含才服务。
        /// "Overflow" 是 "Compression" 的别名（长上下文溢出总结与压缩同路）。
        /// </summary>
        public static bool IsNodeMatchingPurposes(ChannelNodeBase node, string? purpose)
        {
            if (string.IsNullOrEmpty(purpose)) return true;
            if (purpose == "Overflow") purpose = "Compression";
            var purposes = GetNodePurposes(node);
            return purposes.Count == 0 || purposes.Contains(purpose);
        }

        /// <summary>
        /// 写渠道的用途集，并同步 Mode/PluginModeId 影子 —— 旧宿主（不认识 Purposes）回滚时路由尽量不变：
        /// 单个内置用途折算回对应枚举，单个插件用途折算成 PluginDefined+标识，多选用途旧宿主表示不了（退化成最后备选）。
        /// </summary>
        public static void ApplyPurposes(ChannelNodeBase node, IReadOnlyList<string> purposes)
        {
            node.Purposes = purposes.Distinct().ToList();
            node.PluginModeId = null;
            if (node.Purposes.Count == 0)
            {
                node.Mode = ChannelMode.Unrestricted;
                return;
            }
            if (node.Purposes.Count > 1)
            {
                node.Mode = ChannelMode.PluginDefined; // 多选：旧宿主推导成空集=无限制，只会当最后备选，可接受的降级
                return;
            }
            var single = node.Purposes[0];
            node.Mode = single switch
            {
                "Chat" => ChannelMode.ChatOnly,
                "Compression" => ChannelMode.CompressionOnly,
                "Memory" => ChannelMode.MemoryOnly,
                "Diary" => ChannelMode.DiaryOnly,
                _ => ChannelMode.PluginDefined
            };
            if (node.Mode == ChannelMode.PluginDefined)
                node.PluginModeId = single; // 单个插件用途：旧宿主靠 PluginModeId 匹配，影子必须带上
        }
        public class ProxySetting
        {
            public bool IsEnabled { get; set; } = false;
            public bool FollowSystemProxy { get; set; } = false;
            public string Protocol { get; set; } = "http";
            public string Address { get; set; } = "127.0.0.1:8080";
            public bool ForAllAPI { get; set; } = false;
            public bool ForOllama { get; set; } = false;
            public bool ForOpenAI { get; set; } = false;
            public bool ForGemini { get; set; } = false;
            public bool ForFree { get; set; } = false;
            public bool ForTTS { get; set; } = false;
            public bool ForASR { get; set; } = false;
            public bool ForMcp { get; set; } = false;
            public bool ForPlugin { get; set; } = false;
        }

        public class PluginStoreSetting
        {
            public bool UseProxy { get; set; } = true;
            public string ProxyUrl { get; set; } = "https://ghfast.top";

            /// <summary>
            /// 用户是否手动关闭过插件商店代理。为 true 时启动优化不再自动建议开启代理，
            /// 以尊重用户的显式选择（"用户主动关闭即不启动"）。
            /// </summary>
            public bool UserProxyOverride { get; set; } = false;
        }

        public class TTSSetting
        {
            public bool IsEnabled { get; set; } = false;
            public string Provider { get; set; } = "URL";
            public bool OnlyPlayAIResponse { get; set; } = true;
            public bool AutoPlay { get; set; } = true;
            public double Volume { get; set; } = 100; // 基础音量百分比，范围0-100%
            public double Speed { get; set; } = 1.0;
            public double VolumeGain { get; set; } = 0.0; // 音量增益，单位dB，直接传递给mpv的--af=volume参数
            public bool UseQueueDownload { get; set; } = false; // 是否使用队列下载模式（适用于无法并发请求的接口）

            /// <summary>
            /// 使用 VPet 宿主播放器（Main.PlayVoice）播放 TTS。
            /// 宿主会在语音播放期间自动保持说话动画和气泡（与 EdgeTTS 插件同机制）；
            /// 代价：不支持音量增益，单通道播放。false = 使用 mpv。
            /// </summary>
            public bool UseHostPlayer { get; set; } = false;

            /// <summary>
            /// TTS 请求超时时间（秒），0 表示使用默认值（30秒）
            /// </summary>
            public int RequestTimeoutSeconds { get; set; } = 30;

            // URL TTS 设置
            public URLTTSSetting URL { get; set; } = new URLTTSSetting();

            // OpenAI TTS 设置 (fish.audio)
            public OpenAITTSSetting OpenAI { get; set; } = new OpenAITTSSetting();

            // DIY TTS 设置
            public DIYTTSSetting DIY { get; set; } = new DIYTTSSetting();

            // GPT-SoVITS TTS 设置
            public GPTSoVITSTTSSetting GPTSoVITS { get; set; } = new GPTSoVITSTTSSetting();

            // Free TTS 设置（无需配置，使用固定参数）
            public FreeTTSSetting Free { get; set; } = new FreeTTSSetting();
        }

        public class URLTTSSetting
        {
            public string BaseUrl { get; set; } = "https://www.example.com";
            public string Voice { get; set; } = "36";
            public string Method { get; set; } = "GET"; // GET 或 POST
        }

        public class OpenAITTSSetting
        {
            [global::Newtonsoft.Json.JsonConverter(typeof(global::VPetLLM.Utils.Security.ProtectedStringConverter))]
            public string ApiKey { get; set; } = "";
            public string BaseUrl { get; set; } = "https://api.fish.audio/v1";
            public string Model { get; set; } = "tts-1";
            public string Voice { get; set; } = "alloy";
            public string Format { get; set; } = "mp3";
        }

        public class DIYTTSSetting
        {
            public string BaseUrl { get; set; } = "https://api.example.com/tts";
            public string Method { get; set; } = "POST"; // GET 或 POST
            public string ContentType { get; set; } = "application/json";
            public string RequestBody { get; set; } = "{\n  \"text\": \"{text}\",\n  \"voice\": \"default\",\n  \"format\": \"mp3\"\n}";
            public List<CustomHeader> CustomHeaders { get; set; } = new List<CustomHeader>();
            public string ResponseFormat { get; set; } = "mp3"; // 响应音频格式
        }

        public class CustomHeader
        {
            public string Key { get; set; } = "";
            public string Value { get; set; } = "";
            public bool IsEnabled { get; set; } = true;
        }

        /// <summary>
        /// GPT-SoVITS API 模式枚举
        /// </summary>
        public enum GPTSoVITSApiMode
        {
            /// <summary>
            /// 整合包网页模式 - 使用 /infer_single 端点
            /// </summary>
            WebUI,
            /// <summary>
            /// API v2 模式 - 使用 /tts 端点
            /// </summary>
            ApiV2
        }

        public class GPTSoVITSTTSSetting
        {
            // 通用设置
            public string BaseUrl { get; set; } = "http://127.0.0.1:9880";
            public GPTSoVITSApiMode ApiMode { get; set; } = GPTSoVITSApiMode.WebUI; // API 模式选择

            // WebUI 模式专用设置（整合包网页）
            public string Version { get; set; } = "v4"; // API版本
            public string ModelName { get; set; } = ""; // 模型名称
            public string Emotion { get; set; } = "默认"; // 情感
            public string ReferWavPath { get; set; } = "";
            public string PromptText { get; set; } = "";
            public string PromptLanguage { get; set; } = "中文"; // 固定为中文（向后兼容保留字段）
            public string TextLanguage { get; set; } = "中文"; // 使用完整语言名称
            public string TextSplitMethod { get; set; } = "按标点符号切"; // 文本切分方法
            public string CutPunc { get; set; } = "";

            // 通用推理参数
            public int TopK { get; set; } = 15;
            public double TopP { get; set; } = 1.0;
            public double Temperature { get; set; } = 1.0;
            public double Speed { get; set; } = 1.0;

            // API v2 模式专用设置
            public string RefAudioPath { get; set; } = "";           // 参考音频路径（API v2 必需）
            public string PromptTextV2 { get; set; } = "";           // 提示文本
            public string PromptLangV2 { get; set; } = "zh";         // 提示语言 (zh/en/ja/ko/yue/auto)
            public string TextLangV2 { get; set; } = "zh";           // 合成文本语言
            public string TextSplitMethodV2 { get; set; } = "cut5";  // 文本切分方法 (cut0-cut5)
            public int BatchSize { get; set; } = 1;                  // 批处理大小
            public int StreamingMode { get; set; } = 0;              // 流式模式 (0: 禁用, 1: 最佳质量, 2: 中等, 3: 快速)
            public int SampleSteps { get; set; } = 32;               // 采样步数
            public double RepetitionPenalty { get; set; } = 1.35;    // 重复惩罚
            public bool SuperSampling { get; set; } = false;         // 超采样
            public string MediaType { get; set; } = "wav";           // 输出格式 (wav/ogg/aac/raw)

            // 模型权重路径（可选，用于动态切换模型）
            public string GptWeightsPath { get; set; } = "";
            public string SovitsWeightsPath { get; set; } = "";
        }

        public class FreeTTSSetting
        {
            // Free TTS 使用固定参数，无需用户配置
        }

        public class RateLimiterSetting
        {
            public bool EnableToolRateLimit { get; set; } = true;
            public int ToolMaxCount { get; set; } = 5;
            public int ToolWindowMinutes { get; set; } = 2;

            public bool EnablePluginRateLimit { get; set; } = true;
            public int PluginMaxCount { get; set; } = 5;
            public int PluginWindowMinutes { get; set; } = 2;

            public bool LogRateLimitEvents { get; set; } = true;
        }

        public class ASRSetting
        {
            internal const string DefaultHotkeyModifiers = "Ctrl+Alt";
            internal const string DefaultHotkeyKey = "V";

            public bool IsEnabled { get; set; } = false;
            public string Provider { get; set; } = "OpenAI";
            public string HotkeyModifiers { get; set; } = DefaultHotkeyModifiers;
            public string HotkeyKey { get; set; } = DefaultHotkeyKey;
            public string Language { get; set; } = "zh";
            public bool AutoSend { get; set; } = true;
            public bool ShowTranscriptionWindow { get; set; } = true;
            public int RecordingDeviceNumber { get; set; } = 0; // 录音设备编号，0 = 默认设备

            // OpenAI Whisper 设置
            public OpenAIASRSetting OpenAI { get; set; } = new OpenAIASRSetting();

            // Soniox 设置
            public SonioxASRSetting Soniox { get; set; } = new SonioxASRSetting();

            // Free 设置
            public FreeASRSetting Free { get; set; } = new FreeASRSetting();
        }

        public class OpenAIASRSetting
        {
            [global::Newtonsoft.Json.JsonConverter(typeof(global::VPetLLM.Utils.Security.ProtectedStringConverter))]
            public string ApiKey { get; set; } = "";
            public string BaseUrl { get; set; } = "https://api.openai.com/v1";
            public string Model { get; set; } = "whisper-1";
        }

        public class SonioxASRSetting
        {
            [global::Newtonsoft.Json.JsonConverter(typeof(global::VPetLLM.Utils.Security.ProtectedStringConverter))]
            public string ApiKey { get; set; } = "";
            public string BaseUrl { get; set; } = "https://api.soniox.com";
            public string Model { get; set; } = "stt-rt-v3";
            public bool EnablePunctuation { get; set; } = true;
            public bool EnableProfanityFilter { get; set; } = false;
        }

        public class FreeASRSetting
        {
            // Free ASR 使用固定配置，不需要用户输入
        }

        public class SonioxModelInfo
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "";
            public string TranscriptionMode { get; set; } = "";
            public List<SonioxLanguageInfo> Languages { get; set; } = new List<SonioxLanguageInfo>();
        }

        public class SonioxLanguageInfo
        {
            public string Code { get; set; } = "";
            public string Name { get; set; } = "";
        }

        public class RecordSettings
        {
            /// <summary>
            /// Enable/disable the important records system
            /// </summary>
            public bool EnableRecords { get; set; } = true;

            /// <summary>
            /// Maximum number of records to inject into context
            /// </summary>
            public int MaxRecordsInContext { get; set; } = 20;

            /// <summary>
            /// Whether to decrement weights on every conversation turn
            /// </summary>
            public bool AutoDecrementWeights { get; set; } = true;

            /// <summary>
            /// Maximum content length for a single record
            /// </summary>
            public int MaxRecordContentLength { get; set; } = 500;

            /// <summary>
            /// Whether to inject records into summary module context
            /// </summary>
            public bool InjectIntoSummary { get; set; } = false;

            /// <summary>
            /// Number of conversation turns required to decrease weight by 1
            /// Default: 1 (weight decreases by 1 every conversation)
            /// Example: 3 means weight decreases by 1/3 every conversation (takes 3 conversations to lose 1 weight)
            /// </summary>
            public int WeightDecayTurns { get; set; } = 1;

            /// <summary>
            /// 召回强化：被记忆检索命中过的记录，权重衰减最多减半。
            /// 关闭后所有记录以相同速度衰减（改动前的行为）。
            /// </summary>
            public bool ReinforceOnRecall { get; set; } = true;

            /// <summary>
            /// 「最近被召回」的判定窗口（天）。窗口内召回过的记录抗衰减效果翻倍。
            /// </summary>
            public double AccessWindowDays { get; set; } = 30.0;

            /// <summary>
            /// access_count 的饱和点：召回次数达到该值后不再进一步减缓衰减。
            /// </summary>
            public double AccessSaturationCount { get; set; } = 10.0;

            /// <summary>
            /// Maximum number of records to keep in database
            /// When exceeded, records with lowest weight will be automatically removed
            /// If weights are equal, older records are removed first
            /// Default: 10, Range: 1-100
            /// </summary>
            public int MaxRecordsLimit { get; set; } = 10;
        }

        /// <summary>
        /// 媒体播放设置
        /// </summary>
        public class MediaPlaybackSetting
        {
            /// <summary>
            /// 默认音量 (0-100)
            /// </summary>
            public int DefaultVolume { get; set; } = 100;

            /// <summary>
            /// 是否监控窗口可见性
            /// </summary>
            public bool MonitorWindowVisibility { get; set; } = true;

            /// <summary>
            /// 窗口可见性检查间隔（毫秒）
            /// </summary>
            public int WindowCheckIntervalMs { get; set; } = 1000;

            /// <summary>
            /// mpv.exe 路径（留空则使用插件目录下的 mpv.exe）
            /// </summary>
            public string MpvPath { get; set; } = "";
        }

        /// <summary>
        /// 模型缓存设置 - 用于缓存从API获取的模型列表
        /// </summary>
        public class ModelCacheSetting
        {
            /// <summary>
            /// 模型缓存表 - Key为缓存的唯一标识(通常是URL host的hash)
            /// </summary>
            public Dictionary<string, ModelCacheEntry> Cache { get; set; } = new Dictionary<string, ModelCacheEntry>();

            /// <summary>
            /// 渠道与缓存的关联表 - Key为"渠道类型.NodeId"，Value为缓存Key
            /// </summary>
            public Dictionary<string, string> ChannelCacheLinks { get; set; } = new Dictionary<string, string>();
        }

        /// <summary>
        /// 模型缓存条目
        /// </summary>
        public class ModelCacheEntry
        {
            /// <summary>
            /// 缓存唯一标识(基于URL host生成)
            /// </summary>
            public string CacheKey { get; set; } = "";

            /// <summary>
            /// 缓存的模型列表
            /// </summary>
            public List<string> Models { get; set; } = new List<string>();

            /// <summary>
            /// 关联的渠道列表("渠道类型.NodeId")
            /// </summary>
            public List<string> LinkedChannels { get; set; } = new List<string>();

            /// <summary>
            /// 缓存创建时间
            /// </summary>
            public DateTime CreatedAt { get; set; } = DateTime.Now;

            /// <summary>
            /// 最后更新时间
            /// </summary>
            public DateTime UpdatedAt { get; set; } = DateTime.Now;
        }

    }
}
