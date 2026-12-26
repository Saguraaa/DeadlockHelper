using DLAssistant.Core.Alerts;
using DLAssistant.Core.Sessions;

namespace DLAssistant.Core.Counters;

/// <summary>One transient card per opening. Lifetime uses a monotonic clock, not frame count.</summary>
public sealed class OpeningAdvice
{
    public const int OpeningSeconds = 90;
    public const int DurationSeconds = 12;
    private TimeSpan shownAt;
    private TimeSpan lastConfirmed;
    private readonly CounterRules rules;
    private int lastSelf;
    private int[]? lastLineup;
    private Decision? latest;
    private IReadOnlyList<CounterTip>? visible;

    public OpeningAdvice() : this(new CounterRules()) { }
    public OpeningAdvice(CounterRules rules) => this.rules = rules;

    // Losing focus, opening the shop or seeing an alert dismisses the card.
    // Remember the lineup across capture restarts in the same opening.
    public void Dismiss() => visible = null;

    public IReadOnlyList<CounterTip>? Update(Decision? tick, AlertFrame badge, TimeSpan now, bool captureGap = false)
    {
        // The roster is still useful while waiting for a map point. A missed
        // capture should neither erase a confirmed card nor hold a stale risk.
        if (captureGap && !badge.Expanded && badge.State != Indicator.Hidden && visible != null &&
            now - lastConfirmed < TimeSpan.FromSeconds(1.5) && now - shownAt < TimeSpan.FromSeconds(DurationSeconds))
            return visible;
        if (badge.State is not (Indicator.Warming or Indicator.Idle or Indicator.Unavailable) ||
            tick is not { State: InputState.Warming or InputState.Ready or InputState.Missing, ClockS: >= 0 and < OpeningSeconds,
                          SelfSlot: int self, Players.Length: 12 } ||
            self is < 0 or >= 6 || tick.Players[self].Alive != true ||
            tick.Players.Any(player => player.Id is not > 0))
        {
            Dismiss();
            return null;
        }

        lastConfirmed = now;
        if (ReferenceEquals(latest, tick))
        {
            if (now - shownAt >= TimeSpan.FromSeconds(DurationSeconds)) Dismiss();
            return visible;
        }
        latest = tick;
        var ids = tick.Players.Select(p => p.Id!.Value).ToArray();
        if (ids.Distinct().Count() != 12)
        {
            Dismiss();
            return null;
        }
        // SelfSlot addresses the original HUD order, not the sorted lineup key.
        int selfId = ids[self];
        Array.Sort(ids, 0, 6);
        Array.Sort(ids, 6, 6);
        if (lastSelf == selfId && lastLineup != null && ids.AsSpan().SequenceEqual(lastLineup) &&
            now - shownAt < TimeSpan.FromMinutes(3))
        {
            if (now - shownAt >= TimeSpan.FromSeconds(DurationSeconds)) Dismiss();
            return visible;
        }
        shownAt = now;
        lastSelf = selfId;
        lastLineup = ids;
        var tips = rules.Recommend(selfId, ids[6..]);
        return visible = tips.Count == 0 ? null : tips;
    }
}
