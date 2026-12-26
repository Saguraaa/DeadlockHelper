namespace DLAssistant.Core;

/// <summary>Track a running HUD clock using only current and earlier frames.
/// A monotonic capture timestamp can bridge a gap, never start a clock.</summary>
public sealed class GameClock
{
    public const double MaxEstimateSeconds = 12;
    private readonly Queue<(double Time, int Seconds)> candidates = new();
    private double? origin;
    private double lastRead = double.NegativeInfinity;
    private double changedAt;
    private int last, advances;
    private bool paused;

    public string Status { get; private set; } = "等待读数";
    public double? AgeSeconds { get; private set; }

    public (int? seconds, string? source) Update(double t, string? text, bool header)
    {
        AgeSeconds = origin.HasValue ? Math.Round(t - lastRead, 2) : null;
        while (candidates.TryPeek(out var old) && t - old.Time > 5) candidates.Dequeue();
        if (!header)
        {
            Status = "无顶栏";
            return (null, null);
        }

        Status = "未读到数字";
        if (Parse(text) is int value)
        {
            double expected = t - origin.GetValueOrDefault() - .5;
            bool running = origin.HasValue && t - lastRead <= MaxEstimateSeconds && !paused;
            if (running && value == last && t - changedAt >= 1.6 && t - lastRead <= 1.5)
            {
                paused = true;
                candidates.Clear();
            }
            if (paused && value == last)
            {
                Status = "时钟停滞";
                candidates.Clear();
                return (null, null);
            }
            if (running && !paused && value >= last && Math.Abs(value - expected) <= 1.15)
            {
                if (value != last)
                {
                    advances++;
                    changedAt = t;
                    origin = .75 * origin + .25 * (t - value - .35);
                }
                return Accept(t, value, "读数通过");
            }

            // Require a fresh progression after a pause, seek or discontinuity.
            // A single OCR outlier must not reset the session.
            bool resuming = paused && value == last + 1;
            bool consistent = candidates.Any(c => value > c.Seconds &&
                Math.Abs(value - c.Seconds - (t - c.Time)) <= 1.01);
            if (resuming || consistent)
            {
                origin = t - value - .5;
                changedAt = t;
                advances = 1;
                return Accept(t, value, paused ? "暂停恢复" : "递增确认");
            }
            candidates.Enqueue((t, value));
            Status = !origin.HasValue ? "等待递增" : "读数不连续";
        }

        if (!origin.HasValue || paused) return (null, null);
        if (t - lastRead > (advances >= 2 ? MaxEstimateSeconds : 2.5))
        {
            Status = "推算超时";
            return (null, null);
        }
        return (Math.Max(last, (int)Math.Floor(t - origin.Value)), "estimate");
    }

    private (int, string) Accept(double t, int value, string status)
    {
        candidates.Clear();
        paused = false;
        lastRead = t;
        last = value;
        Status = status;
        AgeSeconds = 0;
        return (value, "ocr");
    }

    private static int? Parse(string? text)
    {
        if (text is not { Length: 4 or 5 } || text[^3] != ':') return null;
        int value = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (i == text.Length - 3) continue;
            if (!char.IsAsciiDigit(text[i])) return null;
            value = value * 10 + text[i] - '0';
        }
        return value % 100 < 60 ? value / 100 * 60 + value % 100 : null;
    }
}
