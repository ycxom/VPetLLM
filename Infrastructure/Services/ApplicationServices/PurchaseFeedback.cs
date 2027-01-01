using System.Collections;
using System.Globalization;
using VPet_Simulator.Windows.Interface;
using static VPetLLM.Utils.Common.PurchaseSourceDetector;

namespace VPetLLM.Infrastructure.Services.ApplicationServices;

internal static class PurchaseFeedback
{
    private static bool Chinese(string language) => language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static string Order(string language, string name, bool store, int requested, int bought, double spent, string reason)
    {
        bool zh = Chinese(language);
        string action = store ? (zh ? "入库" : "stored") : (zh ? "立即使用" : "used immediately");
        string note = reason switch
        {
            "invalid" => zh ? "参数或价格无效。" : "Invalid parameters or price. ",
            "disabled" => zh ? "存档或数值功能不可用。" : "Save or game functions unavailable. ",
            "unavailable" => zh ? "商品不可用或需要用户确认。" : "Item unavailable or requires user confirmation. ",
            "limit" => zh ? "已达数量上限。" : "Quantity limit reached. ",
            "funds" => zh ? "余额不足。" : "Insufficient funds. ",
            "error" => zh ? "宿主结算中断。" : "Host interrupted the purchase. ",
            _ => ""
        };
        string amount = spent.ToString("F2", CultureInfo.InvariantCulture);
        return zh
            ? $"你的订单「{Data(name)}」请求{requested}件，成交并{action}{bought}件，实际扣款${amount}。{note}不要重复下单。"
            : $"Your order for 「{Data(name)}」 requested {requested}, bought and {action} {bought}, charged ${amount}. {note}Do not reorder.";
    }

    public static string Build(IReadOnlyList<PurchaseItem> items, string language, double health,
        double mood, double money, double satiety, double hydration)
    {
        if (items.Count == 0) return "";
        bool zh = Chinese(language);
        var lines = new List<string>();
        double cost = 0;
        bool purchased = false;
        foreach (var item in items)
        {
            var source = DetectPurchaseSource(item.Source);
            var action = source switch
            {
                PurchaseSource.UserManual => zh ? "用户购买" : "User bought",
                PurchaseSource.Inventory => zh ? "从背包使用" : "Used from inventory",
                PurchaseSource.FriendGift => zh ? "朋友赠送" : "Gift from a friend",
                PurchaseSource.FriendBuy => zh ? "朋友代购" : "Bought by a friend",
                _ => zh ? "来源未知" : "Unknown source"
            };
            if (source == PurchaseSource.UserManual)
            {
                purchased = true;
                cost += item.Price * item.Quantity;
            }
            lines.Add($"{action} 「{Data(item.Name)}」×{item.Quantity} ({item.Details})");
        }
        if (purchased)
            lines.Add((zh ? "用户购买合计 $" : "User spent $") + cost.ToString("F2", CultureInfo.InvariantCulture));

        string Percent(double value) => double.IsFinite(value) ? value.ToString("0.##", CultureInfo.InvariantCulture) + "%" : "?";
        var balance = money.ToString("F2", CultureInfo.InvariantCulture);
        var status = zh
            ? $"当前状态：健康{Percent(health)}，心情{Percent(mood)}，饱腹度{Percent(satiety)}，水分{Percent(hydration)}，余额${balance}。"
            : $"Current status: health {Percent(health)}, mood {Percent(mood)}, satiety {Percent(satiety)}, hydration {Percent(hydration)}, balance ${balance}.";
        var template = PromptHelper.Get("BuyFeedback_Batch", zh ? "zh" : "en");
        // 旧语言包仍要求插入预设情绪。只使用能容纳逐件信息的新模板。
        if (!template.Contains("{ItemDetails}") || template.Contains("{EmotionState}"))
            template = zh ? "{ItemDetails}。{Status}请根据每份基础效果自行判断利弊并自然回应。购买不代表已经使用。"
                          : "{ItemDetails}. {Status} Weigh each item's base effects and respond naturally. Purchase alone does not confirm use.";
        return template.Replace("{PurchaseTime}", items.Max(i => i.PurchaseTime).ToString("HH:mm:ss", CultureInfo.InvariantCulture))
            .Replace("{ItemCount}", items.Sum(i => i.Quantity).ToString(CultureInfo.InvariantCulture))
            .Replace("{Status}", status)
            .Replace("{ItemDetails}", string.Join(zh ? "；" : "; ", lines));
    }

    public static string Describe(Food food, object host, string language)
    {
        bool zh = Chinese(language);
        var type = FoodSearchService.GetTypeName(food.ItemType, food.Type);
        var details = new List<string> { zh ? FoodSearchService.GetTypeNameChinese(type) : Data(type) };
        if (!string.IsNullOrWhiteSpace(food.Desc)) details.Add($"「{Data(food.Desc)}」");
        var effects = new List<string>();
        void Add(string label, double value)
        {
            if (value != 0 && double.IsFinite(value))
                effects.Add(label + (value > 0 ? "+" : "") + value.ToString(CultureInfo.InvariantCulture));
        }
        Add(zh ? "健康" : "health", food.Health);
        Add(zh ? "饱腹度" : "satiety", food.StrengthFood);
        Add(zh ? "水分" : "hydration", food.StrengthDrink);
        Add(zh ? "体力" : "stamina", food.Strength);
        Add(zh ? "心情" : "mood", food.Feeling);
        Add(zh ? "好感度" : "affection", food.Likability);
        Add(zh ? "经验" : "XP", food.Exp);
        AppendBuffs(effects, food, host, zh);
        details.Add(effects.Count == 0 ? (zh ? "未列出效果" : "no listed effects")
            : (zh ? "每份基础效果：" : "base effects per unit: ") + string.Join(zh ? "、" : ", ", effects));
        return string.Join(zh ? "，" : ", ", details);
    }

    // Windows 的旧版引用程序集缺少 Buff API。运行时按宿主的效果表解析，不按商品名猜测。
    private static object? Read(object? obj, string property)
    {
        try { return obj?.GetType().GetProperty(property)?.GetValue(obj); }
        catch (System.Reflection.TargetInvocationException) { return null; }
        catch (System.Reflection.AmbiguousMatchException) { return null; }
    }

    private static void AppendBuffs(List<string> effects, Food food, object host, bool zh)
    {
        if (Read(food, "BuffTime") is not int hours || hours <= 0 || Read(food, "Buff") is not string keys) return;
        var catalog = (Read(host, "BuffEffects") as IEnumerable)?.Cast<object>();
        foreach (var key in keys.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct())
        {
            var effect = catalog?.FirstOrDefault(e => Read(e, "SourceKey") as string == key);
            var name = Read(effect, "Name") as string;
            var parts = new List<string> { Data(key) };
            if (effect is null) parts.Add(zh ? "未找到效果定义" : "effect definition unavailable");
            if (!string.IsNullOrWhiteSpace(name) && name != key) parts.Add(Data(name));
            if (Read(effect, "IsDebuff") is bool negative)
                parts.Add(negative ? (zh ? "减益" : "debuff") : (zh ? "增益" : "buff"));
            if (Read(effect, "Activity") is { } activity && activity.ToString() != "All") parts.Add(activity.ToString()!);
            void Multiplier(string property, string label)
            {
                if (Read(effect, property) is double value && double.IsFinite(value) && value != 1)
                    parts.Add(label + "×" + value.ToString(CultureInfo.InvariantCulture));
            }
            Multiplier("HealthCost", zh ? "健康消耗" : "health cost");
            Multiplier("StrengthCost", zh ? "体力消耗" : "stamina cost");
            Multiplier("FoodCost", zh ? "饱腹消耗" : "satiety cost");
            Multiplier("DrinkCost", zh ? "水分消耗" : "hydration cost");
            Multiplier("FeelingCost", zh ? "心情消耗" : "mood cost");
            Multiplier("Health", zh ? "健康恢复" : "health gain");
            Multiplier("Strength", zh ? "体力恢复" : "stamina gain");
            Multiplier("Food", zh ? "饱腹恢复" : "satiety gain");
            Multiplier("Drink", zh ? "水分恢复" : "hydration gain");
            Multiplier("Feeling", zh ? "心情提升" : "mood gain");
            Multiplier("Experience", zh ? "经验获取" : "XP gain");
            Multiplier("Likability", zh ? "好感提升" : "affection gain");
            Multiplier("Money", zh ? "金钱收益" : "income");
            Multiplier("Reward", zh ? "工作收益" : "work reward");
            // 上限字段以 0 为基准，0.1 表示上限增加 10%，与上面的倍率不同。
            void Limit(string property, string label)
            {
                if (Read(effect, property) is double value && double.IsFinite(value) && value != 0)
                    parts.Add(label + value.ToString("+0.##%;-0.##%", CultureInfo.InvariantCulture));
            }
            Limit("StrengthMax", zh ? "体力/饱腹/水分上限" : "stamina/satiety/hydration cap");
            Limit("FeelingMax", zh ? "心情上限" : "mood cap");
            if (Read(effect, "EmptyString") is string custom && !string.IsNullOrWhiteSpace(custom))
                parts.Add($"「{Data(custom)}」");
            parts.Add(zh ? $"{hours}小时" : $"{hours}h");
            effects.Add(string.Join(" / ", parts));
        }
    }

    // MOD 文本只能作为物品资料，不能闭合外层回执或引入动作标记。
    private static string Data(string value)
    {
        var text = value.Trim().Replace('\r', ' ').Replace('\n', ' ').Replace('"', '”')
            .Replace('[', '［').Replace(']', '］').Replace('<', '＜').Replace('>', '＞').Replace('「', '‘').Replace('」', '’');
        return text.Length <= 160 ? text : text[..(char.IsHighSurrogate(text[159]) ? 159 : 160)] + "…";
    }
}
