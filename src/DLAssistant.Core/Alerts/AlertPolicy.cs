namespace DLAssistant.Core.Alerts;

public enum Sensitivity { Conservative, Standard, Sensitive }
public enum InputState { Inactive, Warming, Ready, Missing, Dead }
public enum Indicator { Hidden, Warming, Idle, Warning, Critical, Interrupted, Unavailable }

public sealed record Thresholds(double? Release, double Trigger, double? Critical, int Confirmations = 2)
{
    // A2 has one frozen reference line. Sensitivity controls only the confirmation streak.
    public void Validate()
    {
        if (!double.IsFinite(Trigger) || Confirmations is < 1 or > 3 ||
            Release.HasValue != Critical.HasValue ||
            Release is double low && (!double.IsFinite(low) || low >= Trigger) ||
            Critical is double high && (!double.IsFinite(high) || high <= Trigger))
            throw new ArgumentException("Invalid model thresholds.");
    }

    // Legacy A1 only. A2 uses the calibrated value supplied by the runtime.
    public double Gauge(double score) => Math.Clamp(score < Trigger
        ? .5 * (score - Release!.Value) / (Trigger - Release.Value)
        : .5 + .5 * (score - Trigger) / (Critical!.Value - Trigger), 0, 1);
}

// Level can represent warm-up progress or an A1 gauge. Only a fresh A2 result
// has a probability, including decisions below the alert threshold.
public readonly record struct AlertFrame(Indicator State, double Level = 0, double? Probability = null)
{
    public bool Expanded => State is Indicator.Warning or Indicator.Critical or Indicator.Interrupted;
}

/// <summary>One ordered tick per second, including gaps. One instance per session and profile.</summary>
public sealed class AlertPolicy
{
    private readonly Thresholds thresholds;
    private int previous = -1;
    private int above, below, missed;
    private AlertFrame frame;

    public AlertPolicy(Thresholds thresholds)
    {
        thresholds.Validate();
        this.thresholds = thresholds;
    }

    // A public death can be read on any 5 Hz frame, between model decisions.
    public void Clear()
    {
        above = below = missed = 0;
        frame = default;
    }

    public AlertFrame Step(int second, InputState state, double? logit, int samples, double? probability = null)
    {
        // 每秒消费一次输入。缺测也占一个时间位置，防止把间隔数秒的高分误计为连续达线。
        if (second != previous + 1 || !Enum.IsDefined(state) || samples is < 0 or > 60 ||
            (state == InputState.Ready) != logit.HasValue ||
            (state == InputState.Ready && thresholds.Critical is null) != probability.HasValue ||
            probability is < 0 or > 1 || !double.IsFinite(probability ?? 0) ||
            logit.HasValue && (!double.IsFinite(logit.Value) || samples != 60))
            throw new InvalidDataException("Expected an ordered one-second observation or explicit gap.");
        previous = second;
        if (state != InputState.Ready)
        {
            // 缺测会中断连续计数。已展开的提示最多保留两秒中断状态，期间不显示旧概率。
            above = below = 0;
            missed = state == InputState.Missing ? missed + 1 : 0;
            return frame = state switch
            {
                InputState.Warming => new(Indicator.Warming, samples / 60.0),
                InputState.Missing when frame.Expanded && missed <= 2 => new(Indicator.Interrupted, frame.Level),
                InputState.Missing => new(Indicator.Unavailable),
                _ => new(Indicator.Hidden)
            };
        }

        missed = 0;
        // 触发阈值按原始分数设定。A2 只在显示时使用校准概率，灵敏度控制连续达线秒数。
        double score = logit!.Value;
        above = score >= thresholds.Trigger ? above + 1 : 0;
        below = score < (thresholds.Release ?? thresholds.Trigger) ? below + 1 : 0;
        bool critical = thresholds.Critical is double high && score >= high;
        // A1 的紧急档可立即触发。持续有评分时，已展开的提示需连续三秒低于解除线才收起，以减少闪烁。
        bool visible = critical || above >= thresholds.Confirmations || (frame.Expanded && below < 3);
        return frame = visible
            ? new(critical ? Indicator.Critical : Indicator.Warning, probability ?? thresholds.Gauge(score), probability)
            : new(Indicator.Idle, Probability: probability);
    }
}
