using System.Reflection;
using VPet_Simulator.Windows.Interface;
using VPetLLM.Infrastructure.Services.ApplicationServices;

namespace VPetLLM.Handlers.Actions
{
    /// <summary>
    /// 购买处理器 - 直接使用 Food.ItemType 属性和 IMainWindow.TakeItemHandle 方法
    /// 使用向量检索和模糊搜索优化
    /// </summary>
    public class BuyHandler : IActionHandler
    {
        public string Keyword => "buy";
        public ActionType ActionType => ActionType.State;
        public ActionCategory Category => ActionCategory.StateBased;
        public string Description => PromptHelper.Get("Handler_Buy_Description", VPetLLM.Instance.Settings.PromptLanguage);

        private const string VPetLLMSource = "vpetllm";
        private const string FriendGiftSource = "friendgift";

        // 物品搜索服务（延迟初始化）
        private FoodSearchService? _foodSearchService;
        private CancellationToken _round;
        private readonly HashSet<(string Name, bool Store)> _orders = new();

        /// <summary>
        /// 获取或创建物品搜索服务
        /// </summary>
        private FoodSearchService GetFoodSearchService(IMainWindow mainWindow)
        {
            if (_foodSearchService is null)
            {
                _foodSearchService = new FoodSearchService(mainWindow);
            }
            return _foodSearchService;
        }

        public async Task Execute(string itemName, IMainWindow mainWindow)
        {
            var round = InterruptManager.Token;
            try
            {
                string? receipt = null;
                Food? used = null;
                // 在同一段 UI 调度内检查余额、结算并通知。动画和回执都在结算之后，不能重试扣款。
                await mainWindow.Dispatcher.InvokeAsync(() =>
                {
                    var plugin = VPetLLM.Instance;
                    if (plugin?.IsVPetLLMDefaultPlugin() != true || !plugin.Settings.EnableAction || !plugin.Settings.EnableBuy
                        || round != InterruptManager.Token || round.IsCancellationRequested || InterruptManager.IsInterrupted) return;
                    receipt = Purchase(mainWindow, itemName, plugin.Settings.PromptLanguage, round, out used);
                });
                if (receipt is not null)
                {
                    Logger.Log($"BuyHandler: {receipt}");
                    if (VPetLLM.Instance?.Settings.EnableBuyFeedback == true && round == InterruptManager.Token)
                        ResultAggregator.Enqueue($"[System.BuyFeedback: \"{receipt}\"]");
                }
                if (used is not null) await PlayBuyAnimationAsync(mainWindow, used, used.ItemType);
            }
            catch (Exception ex)
            {
                Logger.Log($"BuyHandler: 购买处理异常: {ex.Message}");
            }
        }

        internal string? Purchase(IMainWindow host, string command, string language, CancellationToken round, out Food? used)
        {
            used = null;
            var order = BuyOrder.Parse(command);
            var food = order is { } request ? GetFoodSearchService(host).SearchFood(request.Name) : null;
            // 回执续聊沿用当前令牌。按匹配后的商品防止模型换个别名重复下单。
            if (_round != round)
            {
                _orders.Clear();
                _round = round;
            }
            if (round.CanBeCanceled && !_orders.Add((food?.Name ?? "", order?.Store == true))) return null;

            var save = host.Core?.Save;
            int bought = 0;
            double spent = 0;
            string Receipt(string reason) => PurchaseFeedback.Order(language, food?.Name ?? order?.Name ?? "",
                order?.Store == true, order?.Quantity ?? 0, bought, spent, reason);
            if (order is not { } purchase) return Receipt("invalid");
            if (save is null || host.Set?.EnableFunction != true) return Receipt("disabled");
            if (food is null || !food.CanUse || (host.HashCheck && food.IsOverLoad()) || !InSeason(host, food))
                return Receipt("unavailable");
            double price = food.Price;
            if (!double.IsFinite(price) || price < 0 || !double.IsFinite(save.Money)) return Receipt("invalid");
#if VPET_AVALONIA
            const bool separateLimits = false;
#else
            bool separateLimits = host.version >= 11088;
#endif
            int limit = purchase.Limit(save.StrengthMax, separateLimits);
            string reason = limit < purchase.Quantity ? "limit" : "";
            try
            {
                // 数值以 double 保存，按十进制计算余额，避免 0.30 买不到三件 0.10 的商品。
                decimal unit = (decimal)price;
                if (price > 0 && unit == 0) return Receipt("invalid");
                if (purchase.Store)
                {
                    var current = host.Items.FirstOrDefault(i => i.Name == food.Name);
                    int capacity = int.MaxValue - Math.Max(0, current?.Count ?? 0);
                    if (capacity < limit) { limit = capacity; reason = "limit"; }
                    if (limit == 0) return Receipt(reason);
                    decimal balance = (decimal)save.Money;
                    if (balance < unit) return Receipt("funds");
                    int count = unit * limit <= balance ? limit : (int)(balance / unit);
                    if (count < limit) reason = "funds";
                    var item = food.Clone();
                    item.Count = count;
                    host.ItemsAdd(item);
                    bought = count;
                    spent = (double)(unit * count);
                    save.Money = (double)(balance - unit * count);
                }
                else
                {
                    while (bought < limit)
                    {
                        // TakeItem 会触发宿主事件，下一件必须重新检查当前余额。AI 不使用商店赊账。
                        decimal remaining = (decimal)save.Money - unit;
                        if (remaining < 0) { reason = "funds"; break; }
                        save.Money = (double)remaining;
                        try { host.TakeItem(food); }
                        catch { save.Money += price; throw; }
                        bought++;
                        spent += price;
                        used = food;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"BuyHandler: 宿主结算中断: {ex.Message}");
                reason = "error";
            }
            if (bought > 0)
            {
                // 来源仍为 vpetllm，PurchaseService 会忽略此事件，避免回执重复。
                try { host.TakeItemHandle(food, bought, VPetLLMSource); }
                catch (Exception ex) { Logger.Log($"BuyHandler: 成交通知异常: {ex.Message}"); }
                if (purchase.Store) RefreshInventory(host);
            }
            return Receipt(reason);
        }

        private static bool InSeason(IMainWindow host, Food food)
        {
            // WPF 的旧引用没有 Holiday，运行时沿用宿主的节日判定。
            var holiday = typeof(Food).GetProperty("Holiday")?.GetValue(food);
            if (holiday is null || Convert.ToInt32(holiday) == 0) return true;
            var check = typeof(Photo.UnlockCondition).GetMethod("GetHolidayCheck");
            return check?.Invoke(null, [holiday, 30, host.GameSavesData]) is true;
        }

        private static void RefreshInventory(IMainWindow host)
        {
            // winInventory 不在 IMainWindow 上，旧版 Avalonia 的 UpdateList 是私有方法。
            try
            {
                var window = host.GetType().GetProperty("winInventory")?.GetValue(host);
                if (window?.GetType().GetProperty("IsVisible")?.GetValue(window) is not true) return;
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                window.GetType().GetMethod("UpdateList", flags, [typeof(bool)])?.Invoke(window, [false]);
            }
            catch (Exception ex) { Logger.Log($"BuyHandler: 刷新仓库失败: {ex.Message}"); }
        }

        /// <summary>
        /// 获取物品栏摘要（供 AI 使用）
        /// </summary>
        public string GetInventorySummary(IMainWindow mainWindow, string language = "zh")
        {
            var searchService = GetFoodSearchService(mainWindow);
            return searchService.GetInventorySummary(language);
        }

        /// <summary>
        /// 检查桌宠是否拥有某物品
        /// </summary>
        public bool HasItemInInventory(IMainWindow mainWindow, string itemName)
        {
            var searchService = GetFoodSearchService(mainWindow);
            return searchService.HasItemInInventory(itemName);
        }

        /// <summary>
        /// 朋友赠送物品：朋友出东西，桌宠白拿。不扣任何人的钱，但物品要真的生效。
        /// </summary>
        public async Task ExecuteFriendGift(string itemName, IMainWindow mainWindow, string friendName = "朋友")
        {
            Logger.Log($"BuyHandler: 开始处理朋友赠送请求 - 物品: {itemName}, 赠送者: {friendName}");
            await ApplyItemAsync(itemName, mainWindow, FriendGiftSource,
                $"朋友赠送完成 - {{0}} (来自 {friendName}), 不扣金钱");
        }

        /// <summary>
        /// 朋友代为购买：由朋友付款，所以不动本机存档的钱，但物品同样要真的生效。
        /// </summary>
        public async Task ExecuteFriendBuy(string itemName, IMainWindow mainWindow, string friendName = "朋友")
        {
            Logger.Log($"BuyHandler: 开始处理朋友代购请求 - 物品: {itemName}, 代购者: {friendName}");
            await ApplyItemAsync(itemName, mainWindow, $"friendbuy_{friendName}",
                $"朋友代购完成 - {{0}} (由 {friendName} 支付), 不扣当前用户金钱");
        }

        /// <summary>
        /// 「别人送的东西」的公共落地流程：查物品 → 校验 → 播动画 → 真正使用 → 通知宿主。
        ///
        /// 抽出来是因为这两条路原本各写一遍，而且都漏掉了最关键的 <c>TakeItem</c> ——
        /// 只播动画 + 抛事件，桌宠一点属性都拿不到，AI 却会收到"你收到了 X"的反馈，
        /// 于是道谢道得很开心，饱食度纹丝不动。共用一份就不会再各自走偏。
        /// </summary>
        /// <param name="source">传给宿主的来源标记，PurchaseSourceDetector 据此分类。</param>
        /// <param name="successLogFormat">成功日志模板，{0} 会被替换成物品名。</param>
        private async Task ApplyItemAsync(string itemName, IMainWindow mainWindow, string source, string successLogFormat)
        {
            // 与 Execute 一致：非默认插件时不动手，避免多实例重复消耗同一件物品
            if (VPetLLM.Instance?.IsVPetLLMDefaultPlugin() != true)
            {
                Logger.Log("BuyHandler: VPetLLM不是默认插件，忽略本次物品发放");
                return;
            }

            try
            {
                var searchService = GetFoodSearchService(mainWindow);
                var food = searchService.SearchFood(itemName);

                if (food is null)
                {
                    Logger.Log($"BuyHandler: 物品未找到: {itemName}");
                    return;
                }

                if (!food.CanUse)
                {
                    Logger.Log($"BuyHandler: 物品不可用: {itemName}");
                    return;
                }

                if (mainWindow.Core?.Save is null)
                {
                    Logger.Log("BuyHandler: 存档不可用，取消本次物品发放");
                    return;
                }

                string itemType = food.ItemType;

                await PlayBuyAnimationAsync(mainWindow, food, itemType);

                // 关键的一步：TakeItem 才会真正结算属性。只调 TakeItemHandle 的话
                // 那只是抛一个通知事件，什么也不会改变。
                mainWindow.TakeItem(food);
                mainWindow.TakeItemHandle(food, 1, source);

                Logger.Log("BuyHandler: " + string.Format(successLogFormat, food.Name) + $" (type: {itemType})");
            }
            catch (Exception ex)
            {
                Logger.Log($"BuyHandler: 物品发放处理异常: {ex.Message}");
            }
        }

        /// <summary>
        /// 播放购买动画（根据物品类型选择动画）
        /// </summary>
        private async Task PlayBuyAnimationAsync(IMainWindow mainWindow, Food food, string itemType)
        {
            try
            {
                Logger.Log($"BuyHandler: 开始播放购买动画 - 物品: {food.Name}, 类型: {itemType}");

                await mainWindow.Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        // 根据物品类型选择动画
                        string graphName;
                        if (itemType == "Food" || itemType.StartsWith("Food_", StringComparison.Ordinal))
                        {
                            // 食物类型使用原生的 GetGraph 方法
                            graphName = food.GetGraph();
                        }
                        else
                        {
                            // 其他类型（Tool, Toy, Item）使用礼物动画
                            graphName = "gift";
                        }

                        Logger.Log($"BuyHandler: 调用DisplayFoodAnimation - 动画: {graphName}");
                        mainWindow.DisplayFoodAnimation(graphName, food.ImageSource);
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"BuyHandler: 播放购买动画失败: {ex.Message}");
                    }
                });

                // 短暂延迟，让动画开始播放
                await Task.Delay(100);
            }
            catch (Exception ex)
            {
                Logger.Log($"BuyHandler: 播放购买动画异常: {ex.Message}");
            }
        }

        public Task Execute(int value, IMainWindow mainWindow)
        {
            return Task.CompletedTask;
        }

        public Task Execute(IMainWindow mainWindow)
        {
            return Task.CompletedTask;
        }

        public int GetAnimationDuration(string animationName) => 0;
    }
}
