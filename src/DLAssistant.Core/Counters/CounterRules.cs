namespace DLAssistant.Core.Counters;

public enum RulePriority { Required, Recommended, Backup, Disabled }

/// <summary>SelfId identifies the source. Built-ins use -1, global edits 0, personal edits a hero ID.</summary>
public sealed record CounterRule(int SelfId, int EnemyId, string ItemId, RulePriority Priority, string Reason);

/// <summary>Stores only explicit edits. Inheritance is resolved when reading, including disabled pairs.</summary>
public sealed partial class CounterRules
{
    private readonly Dictionary<(int Self, int Enemy, string Item), CounterRule> entries = new();
    public IReadOnlyCollection<CounterRule> Overrides => entries.Values;

    public CounterRule? Resolve(int selfId, int enemyId, string itemId)
    {
        if (selfId > 0 && entries.TryGetValue((selfId, enemyId, itemId), out var personal)) return personal;
        if (selfId >= 0 && entries.TryGetValue((0, enemyId, itemId), out var global)) return global;
        return CounterCatalog.BuiltInByPair.GetValueOrDefault((enemyId, itemId));
    }

    public void Set(CounterRule rule)
    {
        if (rule is null || rule.SelfId != 0 && !CounterCatalog.HeroById.ContainsKey(rule.SelfId) ||
            !CounterCatalog.HeroById.ContainsKey(rule.EnemyId) || string.IsNullOrEmpty(rule.ItemId) ||
            !CounterCatalog.ItemById.ContainsKey(rule.ItemId) || !Enum.IsDefined(rule.Priority))
            throw new InvalidDataException("反制规则中的英雄、装备或优先级无效。");
        if (rule.Reason is null || rule.Reason.Length > 14 ||
            rule.Reason.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            throw new InvalidDataException("反制理由请使用不超过 14 字的单行文字。");
        var reason = rule.Reason.Trim();
        if (reason.Length == 0)
            reason = Resolve(rule.SelfId == 0 ? -1 : 0, rule.EnemyId, rule.ItemId)?.Reason ?? "按需选购";
        entries[(rule.SelfId, rule.EnemyId, rule.ItemId)] = rule with { Reason = reason };
    }

    public void Reset(int selfId, int enemyId, string itemId) => entries.Remove((selfId, enemyId, itemId));

    public void ResetScope(int selfId)
    {
        foreach (var key in entries.Keys.Where(key => key.Self == selfId).ToArray()) entries.Remove(key);
    }

    public CounterRules Clone()
    {
        var copy = new CounterRules();
        foreach (var entry in entries) copy.entries.Add(entry.Key, entry.Value);
        return copy;
    }

    public IReadOnlyList<CounterTip> Recommend(int selfId, params int[] enemies)
    {
        if (enemies.Length != 6 || enemies.Any(id => id <= 0) || enemies.Distinct().Count() != 6) return [];
        var remaining = enemies.Where(CounterCatalog.HeroById.ContainsKey).ToHashSet();
        // Start with the original tie order. New item/target pairs are independent
        // of insertion order and of the order the enemies appear on the HUD.
        var edits = Overrides.Where(r => r.SelfId == 0 || r.SelfId == selfId)
            .OrderBy(r => r.ItemId, StringComparer.Ordinal).ThenBy(r => r.EnemyId);
        var options = CounterCatalog.BuiltIns.Concat(edits)
            .Where(r => remaining.Contains(r.EnemyId))
            .Select(r => (r.EnemyId, r.ItemId)).Distinct()
            .Select(pair => Resolve(selfId, pair.EnemyId, pair.ItemId)!)
            .Where(r => r.Priority != RulePriority.Disabled)
            // Knockdown, for example, has different reasons for flyers and channels.
            .GroupBy(r => (r.ItemId, r.Priority, r.Reason))
            .Select(group => new
            {
                group.Key.ItemId, group.Key.Priority, group.Key.Reason,
                Source = group.Max(r => r.SelfId),
                Targets = group.Select(r => r.EnemyId).ToArray()
            }).ToList();

        var tips = new List<CounterTip>(3);
        while (tips.Count < 3)
        {
            var choice = options.Select(option => new
                {
                    Option = option,
                    Uncovered = option.Targets.Where(remaining.Contains).ToArray()
                })
                // Keep the original built-in behavior. Explicit edits can
                // recommend multiple distinct items for the same opponent.
                .Where(c => c.Uncovered.Length > 0 || c.Option.Source >= 0)
                .OrderBy(c => c.Option.Priority)
                .ThenByDescending(c => c.Uncovered.Length)
                .ThenByDescending(c => c.Option.Source)
                .FirstOrDefault();
            if (choice == null) break;
            var selected = choice.Option;
            var hits = selected.Source >= 0 ? selected.Targets : choice.Uncovered;
            string targets = string.Join("、", hits.Select(id => CounterCatalog.HeroById[id].Name));
            if (targets.Length > 12)
                targets = string.Join("、", hits.Take(2).Select(id => CounterCatalog.HeroById[id].Name)) + $"等{hits.Length}人";
            tips.Add(new(CounterCatalog.ItemById[selected.ItemId].Name, targets, selected.Reason));
            remaining.ExceptWith(hits);
            options.RemoveAll(option => option.ItemId == selected.ItemId);
        }
        return tips;
    }
}
