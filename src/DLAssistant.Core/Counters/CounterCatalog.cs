namespace DLAssistant.Core.Counters;

public sealed record CounterTip(string Item, string Targets, string Reason);
public sealed record CounterHero(int Id, string Name, string English, string Asset);
public sealed record ShopItem(string Id, string Name, string English, string Asset, int Tier);

/// <summary>Offline, matchup-specific suggestions based on the bundled hero and item catalogs.</summary>
public static class CounterCatalog
{
    private sealed record Rule(string Item, string Reason, int[] Heroes);

    public static IReadOnlyList<CounterHero> Heroes { get; } = Array.AsReadOnly(
        ReadTable("DLAssistant.HeroNames").Select(row =>
            new CounterHero(int.Parse(row[0]), row[4], row[3], row[1])).ToArray());
    public static IReadOnlyList<ShopItem> Items { get; } = Array.AsReadOnly(
        ReadTable("DLAssistant.ShopItems").Select(row =>
            new ShopItem(row[2], row[1], row[3], row[0], int.Parse(row[4]))).ToArray());
    public static IReadOnlyList<string> ItemNames { get; } =
        Array.AsReadOnly(Items.Select(item => item.Name).ToArray());
    internal static readonly IReadOnlyDictionary<int, CounterHero> HeroById = Heroes.ToDictionary(hero => hero.Id);
    internal static readonly IReadOnlyDictionary<string, ShopItem> ItemById = Items.ToDictionary(item => item.Id);

    private static IEnumerable<string[]> ReadTable(string name)
    {
        using var input = typeof(CounterCatalog).Assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(input);
        reader.ReadLine();
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var fields = line.Split('\t');
            if (fields.Length != 5) throw new InvalidDataException($"Invalid row in {name}.");
            yield return fields;
        }
    }

    // Stable tie order. Only public hero identities are used, even when the hero
    // is out of sight. Never infer a specific build, lane or current cooldown.
    private static readonly Rule[] Rules =
    [
        new("减速魔咒", "先手限制位移技能", [77,16,63,80,64,79,11,19,1]),
        new("不治魔咒", "用元灵伤害压低治疗", [6,12,66,87,18,72]),
        new("猎怪弹", "用枪快速清理召唤物", [76,8,79]),
        new("应急屏障", "被控时获得护盾", [15,35,60,72,76]),
        new("天锤压顶", "延迟击晕，空中效果更强", [3,17,78,81]),
        new("天锤压顶", "提前施放，打断引导", [2,15]),
        new("铜皮铁骨", "近身时短暂免疫子弹", [13,58]),
        new("驱散魔法", "清除自身非大招减益", [1,2,19,25,27,52,64,67,85,86,88]),
        new("法术反制", "技能命中前格挡", [31,69,20,50,14,67,17]),
        new("沉默之潮", "先手沉默再近身", [4,11,79]),
        new("缴械魔咒", "限制目标开枪", [7,58,3]),
        new("减益缩短", "缩短受控时间", [6,14,12,18]),
        new("元灵护体", "降低元灵爆发伤害", [10,16,2]),
        new("传送石", "闪现拉开距离", [65,72,25,18,6]),
        new("衰变", "按生命值造成持续伤害", [84,6,18]),
    ];

    internal static readonly CounterRule[] BuiltIns = ExpandRules();
    internal static readonly IReadOnlyDictionary<(int Enemy, string Item), CounterRule> BuiltInByPair =
        BuiltIns.ToDictionary(rule => (rule.EnemyId, rule.ItemId));

    private static CounterRule[] ExpandRules()
    {
        var ids = Items.ToDictionary(item => item.Name, item => item.Id);
        return Rules.SelectMany(rule => rule.Heroes.Select(hero =>
            new CounterRule(-1, hero, ids[rule.Item], RulePriority.Recommended, rule.Reason))).ToArray();
    }

    public static IReadOnlyList<CounterTip> Recommend(params int[] enemies) =>
        new CounterRules().Recommend(0, enemies);
}
