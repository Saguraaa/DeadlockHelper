using DLAssistant.Core.Sessions;

namespace DLAssistant.Core.Alerts;

public readonly record struct LiveSummary(int Predictions, double? Peak, int Warnings);

/// <summary>Translate a monotonic capture clock to explicit, non-replayable decision slots.</summary>
public sealed class LiveAlerts(Thresholds thresholds)
{
    public const int DeadlineMs = 350;
    private readonly AlertPolicy policy = new(thresholds);
    private int next;
    public bool Dead { get; private set; }
    public AlertFrame Frame { get; private set; }
    public int Missed { get; private set; }
    public LiveSummary Summary { get; private set; }

    public void ObserveLife(bool? alive)
    {
        if (alive == null) return;
        Dead = !alive.Value;
        if (!Dead) return;
        policy.Clear();
        Frame = default;
    }

    public void Advance(long elapsedMs)
    {
        // 整秒后预留 350 毫秒给采集与推理。超时后立即推进到下一秒，迟到的结果不能再改写已显示的提醒。
        while (elapsedMs >= next * 1000L + DeadlineMs)
        {
            Frame = policy.Step(next++, Dead ? InputState.Dead : InputState.Missing, null, 0);
            Missed++;
        }
    }

    public bool Submit(Decision tick, long elapsedMs)
    {
        if (tick.Second * 1000L > elapsedMs)
            throw new InvalidDataException("决策时间晚于当前采样。");
        Advance(elapsedMs);
        if (tick.Second != next) return false;
        if (tick.State == InputState.Dead) ObserveLife(false);
        bool wasExpanded = Frame.Expanded;
        Frame = Dead ? policy.Step(next++, InputState.Dead, null, 0)
                     : policy.Step(next++, tick.State, tick.Score, tick.Samples, tick.GankProbability);
        // 按有概率的有效秒统计覆盖量，只在提示由收起转为展开时计一次告警。
        if (Frame.Probability is double probability)
            Summary = new(Summary.Predictions + 1, Math.Max(Summary.Peak ?? 0, probability),
                Summary.Warnings + (!wasExpanded && Frame.Expanded ? 1 : 0));
        return true;
    }
}
