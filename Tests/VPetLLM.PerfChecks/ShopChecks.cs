using System.Reflection;
using VPet_Simulator.Windows.Interface;
using VPetLLM.Utils.Common;

namespace VPetLLM.PerfChecks;

public class ShopChecks : DispatchProxy
{
    private readonly List<Food> foods = [];
    private readonly List<Item> items = [];

    protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
    {
        "get_Foods" => foods,
        "get_Items" => items,
        _ => throw new InvalidOperationException(method?.Name)
    };

    public static int Run()
    {
        var window = Create<IMainWindow, ShopChecks>();
        var host = (ShopChecks)window;
        foreach (var name in new[] { "mint_cake", "mint_tea", "bread", "melon", "apple", "toast", "rice" })
            host.foods.Add(new Food { Name = name, Type = Food.FoodType.Food });
        var shop = new FoodSearchService(window);
        var grouped = shop.GetFoodsByType();
        string expected = "mint_cake,mint_tea,bread,melon,apple...(2 more)";
        if (shop.GetSimplifiedFoodListPrompt("en") != grouped.Keys.Single() + ":" + expected ||
            !shop.GetSimplifiedFoodListPrompt().EndsWith(":" + expected, StringComparison.Ordinal))
            throw new Exception("shop prompt order or count changed");
        grouped.Values.Single().Clear();
        if (shop.GetItemsByType().Values.Single().Count != 7 ||
            shop.SearchFood(" MINT_TEA ") != host.foods[1] || shop.SearchFood("mint") != host.foods[0] ||
            shop.SearchFood("brexd") != host.foods[2] || shop.SearchFood("rixx") != null ||
            shop.SearchFoodByType("brexd", host.foods[2].ItemType) != host.foods[2] || shop.SearchFoodByType("bread", "missing") != null)
            throw new Exception("shop search precedence, tie, type or similarity changed");

        host.items.Add(new Food { Name = "apple", Count = 2 });
        if (!shop.GetInventorySummary().EndsWith("x2")) throw new Exception("initial quantity");
        host.items[0].Count = 9;
        if (!shop.GetInventorySummary().EndsWith("x9")) throw new Exception("stale quantity");
        host.items.Clear();
        if (shop.GetInventorySummary("en") != "Inventory is empty") throw new Exception("stale inventory");

        var meal = new Food { Name = "毒马铃薯", Type = Food.FoodType.Meal, Count = 1 };
        var drink = new Food { Name = "茶", Type = Food.FoodType.Drink, Count = 2 };
        host.items.AddRange([meal, drink]);
        host.foods.AddRange([meal, drink]);
        shop.RefreshCache();
        if (!shop.GetSimplifiedFoodListPrompt().Contains("正餐:毒马铃薯; 饮料:茶") ||
            !shop.GetInventorySummary().Contains("正餐:") || !shop.GetInventorySummary("en").Contains("drink:"))
            throw new Exception("food subtypes missing from shop or inventory");
        host.foods.RemoveRange(7, 2);

        for (int i = host.foods.Count; i < 1000; i++)
            host.foods.Add(new Food { Name = $"shop_{i:D4}", Type = Food.FoodType.Food });
        shop.RefreshCache();
        if (shop.GetTotalFoodCount() != 1000 || !shop.GetSimplifiedFoodListPrompt().EndsWith("(995 more)") ||
            !shop.GetSimplifiedFoodListPrompt("en").EndsWith("(995 more)")) throw new Exception("refresh missed a language");
        Console.WriteLine("shop: OK (ordering, exact, tie, fuzzy, refresh, live inventory)");
        ChatBench.Measure("shop prompt/1000", 250, () => shop.GetSimplifiedFoodListPrompt().Length);
        ChatBench.Measure("shop keyword/1000", 12, () => shop.SearchFood("mint").Name.Length);
        ChatBench.Measure("shop fuzzy/1000", 12, () => shop.SearchFood("brexd").Name.Length);
        return 0;
    }
}
