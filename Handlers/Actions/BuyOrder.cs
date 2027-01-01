using System.Globalization;

namespace VPetLLM.Handlers.Actions;

internal readonly record struct BuyOrder(string Name, int Quantity, bool Store)
{
    // 只有裸名称沿用旧协议。带分隔符的错误参数不能交给模糊搜索，否则可能误买一件。
    public static BuyOrder? Parse(string command)
    {
        var parts = command.Split('|', StringSplitOptions.TrimEntries);
        if (parts[0].Length == 0 || parts.Length > 3) return null;
        int quantity = 1;
        if (parts.Length > 1 && (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out quantity)
            || quantity <= 0)) return null;
        var mode = parts.Length == 3 ? parts[2].ToLowerInvariant() : "use";
        return mode is "use" or "store" ? new BuyOrder(parts[0], quantity, mode == "store") : null;
    }

    public int Limit(double strengthMax, bool separateLimits)
    {
        // winBetterBuy 的旧版和 Avalonia 共用一个数量框。11088 起 WPF 分别限制使用和入库。
        double limit = Math.Max(2, strengthMax / 100) * (separateLimits ? (Store ? 20 : 2) : 1);
        return double.IsFinite(limit) ? (int)Math.Min(Quantity, limit) : 0;
    }
}
