using DLAssistant.Core.Alerts;

namespace DLAssistant.Core.Sessions;

public static class RiskModels
{
    public const string A1 = "st-fight-v2-182-a1-20261220-1227";
    public const string A2 = "a2-map1-500-1222-r1";

    public static string Variant(string model) => model switch
    {
        A1 => "a1",
        A2 => "a2",
        _ => throw new InvalidDataException("不支持的风险模型版本。")
    };
}

public sealed record Slot(int? Id, bool? Alive, bool? Visible, double? X, double? Y,
                          double? Health, string? Souls);

public sealed record Decision(int Second, InputState State, int Samples, double? Score,
    int? ClockS, int? SelfSlot, double? ModelMs, int Camps, int Fronts, Slot[] Players,
    double? GankProbability = null);

public sealed record Recording(string Schema, string Session, string Model, string Device,
                              string Subject, Decision[] Ticks)
{
    public AlertFrame[] Evaluate(Thresholds profile)
    {
        var policy = new AlertPolicy(profile);
        return Ticks.Select(t => policy.Step(t.Second, t.State, t.Score, t.Samples, t.GankProbability)).ToArray();
    }

    public void Validate()
    {
        if (Schema != "dlassistant.playback.v1" || string.IsNullOrWhiteSpace(Session) ||
            Model is not (RiskModels.A1 or RiskModels.A2) || string.IsNullOrWhiteSpace(Subject) ||
            string.IsNullOrWhiteSpace(Device) || Ticks is not { Length: > 0 and <= 21600 })
            throw new InvalidDataException("回放格式或时间范围无效。");
        var validator = new DecisionValidator(Model);
        for (int i = 0; i < Ticks.Length; ++i) validator.Accept(Ticks[i], i);
    }
}

/// <summary>Session-local continuity checks shared by file playback and the live pipe.</summary>
public sealed class DecisionValidator(string model)
{
    private int? observer;
    private readonly int?[] roster = new int?[12];

    public void Accept(Decision tick, int i)
    {
        if (tick is null || tick.Second != i || tick.Players is not { Length: 12 } ||
            tick.Camps is < 0 or > 44 || tick.Fronts is < 0 or > 6 ||
            !Enum.IsDefined(tick.State) || tick.ClockS < 0 || tick.SelfSlot is < 0 or > 5 ||
            tick.ModelMs < 0 || !double.IsFinite(tick.ModelMs ?? 0) ||
            tick.Samples is < 0 or > 60 || tick.Samples > 2*i+1 ||
            (model == RiskModels.A2 && tick.State == InputState.Ready) != tick.GankProbability.HasValue ||
            tick.GankProbability is < 0 or > 1 || !double.IsFinite(tick.GankProbability ?? 0) ||
            (tick.State == InputState.Ready) != tick.Score.HasValue ||
            tick.Score.HasValue && (!double.IsFinite(tick.Score.Value) || tick.Samples != 60))
            throw new InvalidDataException($"第 {i} 秒的数据或时间顺序无效。");
        if (tick.SelfSlot.HasValue)
        {
            observer ??= tick.SelfSlot;
            if (observer != tick.SelfSlot) throw new InvalidDataException("回放中途变更了玩家。");
        }
        for (int j = 0; j < 12; ++j)
        {
            Slot slot = tick.Players[j];
            if (slot is null || slot.Id is <= 0 or > 1024 || slot.Health is < 0 or > 1 ||
                !double.IsFinite(slot.X ?? 0) || !double.IsFinite(slot.Y ?? 0) ||
                !double.IsFinite(slot.Health ?? 0) || slot.Alive == false && slot.Visible == true ||
                slot.X.HasValue != slot.Y.HasValue || slot.X.HasValue && slot.Alive != true ||
                j >= 6 && (slot.X.HasValue && slot.Visible != true || slot.Health.HasValue || slot.Souls != null))
                throw new InvalidDataException($"第 {i} 秒包含无效的英雄信息。");
            roster[j] ??= slot.Id;
            if (slot.Id.HasValue && roster[j] != slot.Id)
                throw new InvalidDataException("回放中途变更了阵容。");
        }
        var self = tick.SelfSlot is int index ? tick.Players[index] : null;
        if (tick.State == InputState.Ready && (self?.X == null || tick.ClockS == null ||
                tick.Players.Any(p => p.Id == null)) ||
            tick.State == InputState.Dead && self?.Alive != false ||
            self?.Alive == false && tick.State is not (InputState.Dead or InputState.Inactive))
            throw new InvalidDataException($"第 {i} 秒的玩家状态和推理状态冲突。");
        var ids = roster.OfType<int>().ToArray();
        if (ids.Distinct().Count() != ids.Length)
            throw new InvalidDataException("英雄身份重复。");
    }
}
