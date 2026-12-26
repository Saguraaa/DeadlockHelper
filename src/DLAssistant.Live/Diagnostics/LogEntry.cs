namespace DLAssistant.Live.Diagnostics;

// Only diagnostic fields go to disk. Never serialize a GameWindow, frame, player
// array, exception text, or a full Decision / LiveStatus.
public sealed record LogEntry(string Kind, int Segment = 0, string? Reason = null)
{
    public long Ms { get; init; }
    public int? Second { get; init; }
    public int? ClockS { get; init; }
    public string? ClockText { get; init; }
    public string? ClockSource { get; init; }
    public string? ClockStatus { get; init; }
    public double? ClockAgeS { get; init; }
    public string? Model { get; init; }
    public string? Device { get; init; }
    public string? Ratio { get; init; }
    public string? Sensitivity { get; init; }
    public int? Confirmations { get; init; }
    public double? Trigger { get; init; }
    public int? DeadlineMs { get; init; }
    public double? Scale { get; init; }
    public double? Opacity { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public int? Received { get; init; }
    public int? Missed { get; init; }
    public int? FrameIndex { get; init; }
    public bool? Header { get; init; }
    public bool? Shop { get; init; }
    public bool? MapValid { get; init; }
    public bool? Spectating { get; init; }
    public int? Known { get; init; }
    public int? SelfHero { get; init; }
    public int? Team { get; init; }
    public int? Samples { get; init; }
    public int? Fronts { get; init; }
    public int? Camps { get; init; }
    public int? VisibleEnemies { get; init; }
    public int? LocatedEnemies { get; init; }
    public string? HudEnemyLife { get; init; }
    public string? EnemyLife { get; init; }
    public int? DeadEnemies { get; init; }
    public int? UnknownEnemies { get; init; }
    public bool? SelfMarker { get; init; }
    public string? SelfDetection { get; init; }
    public bool? SelfPosition { get; init; }
    public bool? SelfAlive { get; init; }
    public int? AdviceItems { get; init; }
    public double? AgeMs { get; init; }
    public double? HudMs { get; init; }
    public double? PipeMs { get; init; }
    public double? DecisionMs { get; init; }
    public double? ModelMs { get; init; }
    public string? State { get; init; }
    public bool? Accepted { get; init; }
    public double? Score { get; init; }
    public double? Probability { get; init; }
    public bool? Above { get; init; }
    public string? Badge { get; init; }
    public int? WarningId { get; init; }
    public int? Dropped { get; init; }
}
