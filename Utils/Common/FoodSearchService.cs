using VPet_Simulator.Windows.Interface;

namespace VPetLLM.Utils.Common
{
    /// <summary>
    /// 物品搜索服务 - 使用 VPet 原生 Item API（通过反射保持向后兼容）
    /// 使用向量检索和模糊搜索优化购物逻辑
    /// 减少token使用，提高搜索准确性
    /// </summary>
    public class FoodSearchService
    {
        private readonly IMainWindow _mainWindow;
        // 一次发布整份商店目录，防止并发读取刷新到一半的清单。背包数量仍从宿主实时读取。
        private sealed record Catalog(List<ItemInfo> Items, DateTime Updated, string ChinesePrompt, string DefaultPrompt);
        private volatile Catalog _catalog = null!;
        private static readonly TimeSpan CacheExpiration = TimeSpan.FromMinutes(5);

        /// <summary>
        /// 物品信息（使用原生 Item API）
        /// </summary>
        public class ItemInfo
        {
            public string Name { get; set; }
            public string TranslateName { get; set; }
            public string ItemType { get; set; }  // 直接使用 Item.ItemType
            public Food.FoodType? FoodType { get; set; }  // 食物子类型
            public double Price { get; set; }
            public Food OriginalFood { get; set; }  // 原始食物引用
            public object OriginalItem { get; set; }  // 原始物品引用（使用 object 保持兼容性）
            public bool CanUse { get; set; } = true;  // 直接使用 Item.CanUse
            public int Count { get; set; } = 1;  // 物品数量

            // 用于向量检索的特征
            public string[] Keywords { get; set; }
            public string TypeName { get; set; }
        }

        /// <summary>
        /// 物品栏物品信息（桌宠拥有的物品）- 保持向后兼容
        /// </summary>
        public class InventoryItemInfo
        {
            public string Name { get; set; }
            public string TranslateName { get; set; }
            public string ItemType { get; set; }
            public double Price { get; set; }
            public bool CanUse { get; set; } = true;
            public int Count { get; set; } = 1;
            public object OriginalItem { get; set; }  // 原始 Item 引用
        }

        // 向后兼容的别名
        public class FoodItem : ItemInfo { }

        public FoodSearchService(IMainWindow mainWindow)
        {
            _mainWindow = mainWindow;
            RefreshCache();
        }

        /// <summary>
        /// 刷新物品缓存（直接使用原生 Item API）
        /// </summary>
        public void RefreshCache()
        {
            var foods = _mainWindow.Foods;
            var items = new List<ItemInfo>(foods.Count);

            // 添加所有 Food 物品（商店物品）
            foreach (var food in foods)
            {
                items.Add(new ItemInfo
                {
                    Name = food.Name,
                    TranslateName = food.TranslateName,
                    ItemType = food.ItemType,  // 直接访问 Item 基类属性
                    FoodType = food.Type,
                    Price = food.Price,
                    OriginalFood = food,
                    OriginalItem = food,
                    CanUse = food.CanUse,  // 直接访问 Item 基类属性
                    Count = food.Count,    // 直接访问 Item 基类属性
                    Keywords = ExtractKeywords(food.Name, food.TranslateName),
                    TypeName = GetTypeName(food.ItemType, food.Type)
                });
            }

            var groups = GroupNames(items);
            _catalog = new Catalog(items, DateTime.Now, BuildPrompt(groups, true), BuildPrompt(groups, false));
            Logger.Log($"FoodSearchService: 缓存已刷新，共 {items.Count} 个物品");
        }

        /// <summary>
        /// 获取物品栏中的物品列表（桌宠拥有的物品）- 直接使用 IMainWindow.Items
        /// </summary>
        public List<InventoryItemInfo> GetInventoryItems()
        {
            var inventoryItems = new List<InventoryItemInfo>();

            try
            {
                // 直接使用 IMainWindow.Items 属性（新版本 API）
                var items = _mainWindow.Items;
                if (items is null || !items.Any())
                {
                    return inventoryItems;
                }

                foreach (var item in items)
                {
                    // 检查 Visibility 属性（使用反射保持兼容性，因为该属性可能在某些版本中不存在）
                    var visibilityProperty = item.GetType().GetProperty("Visibility");
                    if (visibilityProperty is not null)
                    {
                        var visibilityValue = visibilityProperty.GetValue(item);
                        if (visibilityValue is bool visibility && !visibility)
                        {
                            continue; // 跳过不可见的物品
                        }
                    }

                    inventoryItems.Add(new InventoryItemInfo
                    {
                        Name = item.Name,
                        TranslateName = item.TranslateName,
                        ItemType = item.ItemType,
                        Price = item.Price,
                        Count = item.Count,
                        CanUse = item.CanUse,
                        OriginalItem = item
                    });
                }

                Logger.Log($"FoodSearchService: 获取物品栏成功，共 {inventoryItems.Count} 个物品");
            }
            catch (Exception ex)
            {
                Logger.Log($"FoodSearchService: 获取物品栏失败: {ex.Message}");
            }

            return inventoryItems;
        }

        /// <summary>
        /// 在物品栏中查找物品
        /// </summary>
        public InventoryItemInfo FindItemInInventory(string itemName)
        {
            var items = GetInventoryItems();
            return items.FirstOrDefault(i =>
                string.Equals(i.Name, itemName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(i.TranslateName, itemName, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 获取物品栏摘要（用于 AI 提示）- 使用反射保持向后兼容
        /// </summary>
        public string GetInventorySummary(string language = "zh")
        {
            var items = GetInventoryItems();
            if (!items.Any())
            {
                return language == "zh" ? "物品栏为空" : "Inventory is empty";
            }

            var itemsByType = items.GroupBy(i => i.OriginalItem is Food food
                ? GetTypeName(i.ItemType, food.Type) : i.ItemType).ToList();
            var parts = new List<string>();

            foreach (var group in itemsByType)
            {
                var typeName = language == "zh" ? GetTypeNameChinese(group.Key.ToLower()) : group.Key;
                var itemNames = string.Join(", ", group.Select(i =>
                    $"{(!string.IsNullOrEmpty(i.TranslateName) ? i.TranslateName : i.Name)}x{i.Count}").Take(5));
                var more = group.Count() > 5 ? $"...({group.Count() - 5} more)" : "";
                parts.Add($"{typeName}: {itemNames}{more}");
            }

            return string.Join("; ", parts);
        }

        /// <summary>
        /// 检查物品是否可用 - 使用反射保持向后兼容
        /// </summary>
        public bool CheckItemCanUse(string itemName)
        {
            // 先检查商店物品缓存
            var item = GetCatalog().Items.FirstOrDefault(i =>
                string.Equals(i.Name, itemName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(i.TranslateName, itemName, StringComparison.OrdinalIgnoreCase));

            if (item is not null)
            {
                return item.CanUse;
            }

            // 再检查物品栏
            var inventoryItem = FindItemInInventory(itemName);
            return inventoryItem?.CanUse ?? true;
        }

        /// <summary>
        /// 检查桌宠是否拥有某物品 - 使用反射保持向后兼容
        /// </summary>
        public bool HasItemInInventory(string itemName)
        {
            return FindItemInInventory(itemName) is not null;
        }

        /// <summary>
        /// 检查缓存是否过期
        /// </summary>
        private Catalog GetCatalog()
        {
            var catalog = _catalog;
            if (DateTime.Now - catalog.Updated <= CacheExpiration) return catalog;
            RefreshCache();
            return _catalog;
        }

        /// <summary>
        /// 提取关键词用于搜索
        /// </summary>
        private string[] ExtractKeywords(string name, string translateName)
        {
            var keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrEmpty(name))
            {
                keywords.Add(name.ToLower());
                // 分词（简单实现）
                foreach (var word in SplitWords(name))
                {
                    keywords.Add(word.ToLower());
                }
            }

            if (!string.IsNullOrEmpty(translateName))
            {
                keywords.Add(translateName.ToLower());
                foreach (var word in SplitWords(translateName))
                {
                    keywords.Add(word.ToLower());
                }
            }

            return keywords.ToArray();
        }

        /// <summary>
        /// 简单分词
        /// </summary>
        private static string[] SplitWords(string text)
        {
            // 按空格、下划线、连字符分割
            return text.Split(new[] { ' ', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>
        /// 获取类型名称（支持通用 Item 系统）
        /// </summary>
        internal static string GetTypeName(string itemType, Food.FoodType? foodType)
        {
            // 同一份正餐在旧版宿主为 Food，在新版为 Food_Meal。优先使用实际子类型。
            if (foodType.HasValue && foodType != Food.FoodType.Food && foodType != Food.FoodType.Star)
                return foodType.Value.ToString().ToLowerInvariant();
            var key = itemType?.ToLowerInvariant() ?? "item";
            return key switch
            {
                "food_other" => "food",
                _ when key.StartsWith("food_", StringComparison.Ordinal) => key[5..],
                _ => key
            };
        }

        /// <summary>
        /// 模糊搜索食物（主要方法）
        /// </summary>
        public Food SearchFood(string query)
        {
            var items = GetCatalog().Items;

            if (string.IsNullOrWhiteSpace(query))
                return null;

            query = query.Trim();
            Logger.Log($"FoodSearchService: 搜索物品 '{query}'");

            // 1. 精确匹配（最高优先级）
            var exactMatch = items.FirstOrDefault(f =>
                string.Equals(f.Name, query, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(f.TranslateName, query, StringComparison.OrdinalIgnoreCase));

            if (exactMatch is not null)
            {
                Logger.Log($"FoodSearchService: 精确匹配 '{exactMatch.Name}' (type: {exactMatch.ItemType})");
                return exactMatch.OriginalFood;
            }

            // 2. 关键词匹配
            var words = SplitWords(query.ToLower());
            ItemInfo? best = null;
            int bestScore = 0;
            foreach (var item in items)
            {
                int score = CalculateKeywordScore(words, item.Keywords);
                if (score <= bestScore) continue; // 同分时保持原目录顺序
                best = item;
                bestScore = score;
            }
            if (best is not null)
            {
                Logger.Log($"FoodSearchService: 关键词匹配 '{best.Name}' (得分: {bestScore}, type: {best.ItemType})");
                return best.OriginalFood;
            }

            // 3. 模糊匹配（编辑距离）
            var (match, similarity) = FindFuzzyMatch(items, query);
            if (match is not null)
            {
                Logger.Log($"FoodSearchService: 模糊匹配 '{match.Name}' (相似度: {similarity:F2}, type: {match.ItemType})");
                return match.OriginalFood;
            }

            Logger.Log($"FoodSearchService: 未找到匹配的物品 '{query}'");
            return null;
        }

        /// <summary>
        /// 按类型搜索食物
        /// </summary>
        public Food SearchFoodByType(string query, string itemType)
        {
            var items = GetCatalog().Items;

            if (string.IsNullOrWhiteSpace(query))
                return null;

            query = query.Trim();
            var filteredCache = items.Where(i =>
                string.Equals(i.ItemType, itemType, StringComparison.OrdinalIgnoreCase)).ToList();

            if (!filteredCache.Any())
            {
                Logger.Log($"FoodSearchService: 没有找到类型为 '{itemType}' 的物品");
                return null;
            }

            // 精确匹配
            var exactMatch = filteredCache.FirstOrDefault(f =>
                string.Equals(f.Name, query, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(f.TranslateName, query, StringComparison.OrdinalIgnoreCase));

            if (exactMatch is not null)
            {
                return exactMatch.OriginalFood;
            }

            // 模糊匹配
            return FindFuzzyMatch(filteredCache, query).Item?.OriginalFood;
        }

        /// <summary>
        /// 计算关键词匹配得分
        /// </summary>
        private static int CalculateKeywordScore(string[] queryWords, string[] keywords)
        {
            int score = 0;

            foreach (var keyword in keywords)
            {
                foreach (var queryWord in queryWords)
                {
                    if (keyword.Contains(queryWord))
                    {
                        score += queryWord.Length; // 匹配长度越长得分越高
                    }
                    if (queryWord.Contains(keyword))
                    {
                        score += keyword.Length;
                    }
                }
            }

            return score;
        }

        /// <summary>
        /// 计算模糊匹配得分（基于编辑距离）
        /// </summary>
        private static (ItemInfo? Item, double Score) FindFuzzyMatch(List<ItemInfo> items, string query)
        {
            query = query.ToLower();
            ItemInfo? best = null;
            double bestScore = 0.5;
            foreach (var item in items)
            {
                var score = CalculateSimilarity(query, item.Name);
                if (item.TranslateName != item.Name)
                    score = Math.Max(score, CalculateSimilarity(query, item.TranslateName));
                if (score <= bestScore) continue;
                bestScore = score;
                best = item;
            }
            return (best, bestScore);
        }

        /// <summary>
        /// 计算字符串相似度（Levenshtein距离）
        /// </summary>
        private static double CalculateSimilarity(string s1, string s2)
        {
            if (string.IsNullOrEmpty(s1) || string.IsNullOrEmpty(s2))
                return 0;

            s2 = s2.ToLower();
            int maxLength = Math.Max(s1.Length, s2.Length);
            // 长度差已使相似度不可能超过 0.5，无需计算编辑距离。
            if (Math.Min(s1.Length, s2.Length) <= maxLength / 2) return 0;
            int distance = LevenshteinDistance(s1, s2);
            return 1.0 - (double)distance / maxLength;
        }

        /// <summary>
        /// Levenshtein编辑距离算法
        /// </summary>
        private static int LevenshteinDistance(string s1, string s2)
        {
            if (s2.Length > s1.Length) (s1, s2) = (s2, s1);
            Span<int> row = s2.Length < 256 ? stackalloc int[s2.Length + 1] : new int[s2.Length + 1];
            for (int j = 0; j < row.Length; j++) row[j] = j;

            for (int i = 1; i <= s1.Length; i++)
            {
                int diagonal = row[0];
                row[0] = i;
                for (int j = 1; j <= s2.Length; j++)
                {
                    int cost = (s1[i - 1] == s2[j - 1]) ? 0 : 1;
                    int above = row[j];
                    row[j] = Math.Min(Math.Min(above, row[j - 1]) + 1, diagonal + cost);
                    diagonal = above;
                }
            }

            return row[^1];
        }

        /// <summary>
        /// 按类型获取物品列表（用于生成简化的提示）
        /// </summary>
        public Dictionary<string, List<string>> GetFoodsByType()
        {
            return GetItemsByType();
        }

        /// <summary>
        /// 按类型获取物品列表（通用方法）
        /// </summary>
        public Dictionary<string, List<string>> GetItemsByType()
        {
            return GroupNames(GetCatalog().Items);
        }

        private static Dictionary<string, List<string>> GroupNames(List<ItemInfo> items)
        {
            return items
                .GroupBy(f => f.TypeName)
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(f => f.Name).ToList()
                );
        }

        /// <summary>
        /// 获取简化的食物列表提示（减少token）
        /// </summary>
        public string GetSimplifiedFoodListPrompt(string language = "zh")
        {
            return GetSimplifiedItemListPrompt(language);
        }

        /// <summary>
        /// 获取简化的物品列表提示（通用方法）
        /// </summary>
        public string GetSimplifiedItemListPrompt(string language = "zh")
        {
            var catalog = GetCatalog();
            return language == "zh" ? catalog.ChinesePrompt : catalog.DefaultPrompt;
        }

        private static string BuildPrompt(Dictionary<string, List<string>> itemsByType, bool chinese)
        {
            var parts = new List<string>(itemsByType.Count);
            foreach (var kvp in itemsByType)
            {
                var typeName = chinese ? GetTypeNameChinese(kvp.Key) : kvp.Key;
                var items = string.Join(",", kvp.Value.Take(5)); // 每类只显示前5个
                var more = kvp.Value.Count > 5 ? $"...({kvp.Value.Count - 5} more)" : "";
                parts.Add($"{typeName}:{items}{more}");
            }

            return string.Join("; ", parts);
        }

        /// <summary>
        /// 获取中文类型名称
        /// </summary>
        internal static string GetTypeNameChinese(string typeKey)
        {
            return typeKey switch
            {
                "food" => "食物",
                "meal" => "正餐",
                "snack" => "零食",
                "functional" => "功能性食品",
                "drink" => "饮料",
                "drug" => "药品",
                "gift" => "礼物",
                "tool" => "道具",
                "toy" => "玩具",
                "item" => "物品",
                _ => "其他"
            };
        }

        /// <summary>
        /// 获取所有食物数量
        /// </summary>
        public int GetTotalFoodCount()
        {
            return GetTotalItemCount();
        }

        /// <summary>
        /// 获取所有物品数量
        /// </summary>
        public int GetTotalItemCount()
        {
            return GetCatalog().Items.Count;
        }

        /// <summary>
        /// 获取指定类型的物品数量
        /// </summary>
        public int GetItemCountByType(string itemType)
        {
            return GetCatalog().Items.Count(i =>
                string.Equals(i.ItemType, itemType, StringComparison.OrdinalIgnoreCase));
        }
    }
}
