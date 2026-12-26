using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using DLAssistant.Core;
using DLAssistant.Core.Alerts;
using DLAssistant.Core.Sessions;

namespace DLAssistant.Live.Diagnostics;

/// <summary>One local log per activation. The capture and UI threads never write to disk.</summary>
public sealed class DiagnosticLog
{
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private readonly Channel<LogEntry> pending = Channel.CreateBounded<LogEntry>(
        new BoundedChannelOptions(256) { SingleReader = true });
    private int dropped, closed;
    private long queued, written;
    private volatile string? error;
    public string? Error => error;
    public string FilePath { get; }
    public Task Completion { get; }
    public static string DirectoryFor(string root) => Path.Combine(root, "artifacts", "live-logs");

    public DiagnosticLog(string root, string model, Thresholds thresholds, Sensitivity level, string device,
        ScreenRatio ratio, double scale, double opacity)
    {
        var now = DateTimeOffset.Now;
        FilePath = Path.Combine(DirectoryFor(root), $"live-{now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.jsonl");
        Write(new("start", Reason: now.ToString("O"))
        {
            Model = model, Device = device, Ratio = ratio.ToString(), Sensitivity = level.ToString(),
            Trigger = thresholds.Trigger, Confirmations = thresholds.Confirmations,
            DeadlineMs = LiveAlerts.DeadlineMs, Scale = scale, Opacity = opacity
        });
        Completion = Task.Run(DrainAsync);
    }

    public void Write(LogEntry entry)
    {
        if (error != null || Volatile.Read(ref closed) != 0) return;
        if (pending.Writer.TryWrite(entry with { Ms = elapsed.ElapsedMilliseconds }))
            Interlocked.Increment(ref queued);
        else Interlocked.Increment(ref dropped);
    }

    public void Finish()
    {
        if (Interlocked.Exchange(ref closed, 1) == 0) pending.Writer.TryComplete();
    }

    // A live export waits for entries already queued, never for the next capture.
    public async Task FlushAsync()
    {
        long target = Interlocked.Read(ref queued);
        while (Interlocked.Read(ref written) < target && !Completion.IsCompleted)
            await Task.Delay(15).ConfigureAwait(false);
        if (Volatile.Read(ref closed) != 0) await Completion.ConfigureAwait(false);
    }

    private async Task DrainAsync()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            using var stream = new FileStream(FilePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            await foreach (var entry in pending.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (stream.Position >= LogArchive.MaxBytes - 8192)
                {
                    error = "本次日志已达到 32 MB 上限";
                    writer.WriteLine(LogArchive.Encode(new("limit") { Ms = elapsed.ElapsedMilliseconds }));
                    return;
                }
                writer.WriteLine(LogArchive.Encode(entry));
                Interlocked.Increment(ref written);
            }
            writer.WriteLine(LogArchive.Encode(new("stop")
                { Ms = elapsed.ElapsedMilliseconds, Dropped = Volatile.Read(ref dropped) }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                    or System.Text.Json.JsonException or NotSupportedException)
        {
            error = "日志写入失败，请检查磁盘空间和目录权限";
        }
    }

    public void Decision(int segment, int index, LiveStatus status, HudProgress hud, bool shop,
        Decision result, bool accepted, double trigger, int previousWarnings, double pipeMs)
    {
        bool valid = accepted && result.State == InputState.Ready;
        var enemies = result.Players.Skip(6);
        var self = result.SelfSlot is int slot ? result.Players[slot] : null;
        string life = HudProgress.LifeFlags(enemies.Select(p => p.Alive));
        Write(new("decision", segment, accepted ? status.Message :
            status.DecisionMs >= LiveAlerts.DeadlineMs ? "决策超时" : "阵亡或观战")
        {
            FrameIndex = index, Second = result.Second, ClockS = result.ClockS, Ratio = status.AppliedRatio.ToString(),
            ClockText = hud.ClockText, ClockSource = hud.ClockSource, ClockStatus = hud.ClockStatus, ClockAgeS = hud.ClockAgeS,
            Received = status.Received, Missed = status.Missed, Header = status.HeaderVisible, Shop = shop,
            Spectating = hud.Spectating, MapValid = hud.MapValid, Known = hud.Known, SelfHero = hud.Hero,
            Team = hud.Team, Samples = result.Samples, Fronts = result.Fronts, Camps = result.Camps,
            VisibleEnemies = enemies.Count(p => p.Visible == true), LocatedEnemies = enemies.Count(p => p.X.HasValue),
            HudEnemyLife = hud.EnemyLife, EnemyLife = life, DeadEnemies = life.Count(c => c == 'D'),
            UnknownEnemies = life.Count(c => c == '?'), SelfMarker = hud.SelfMarker, SelfAlive = self?.Alive,
            SelfPosition = self == null ? null : self.X.HasValue && self.Y.HasValue,
            SelfDetection = hud.SelfDetection,
            AgeMs = Round(status.AgeMs), HudMs = Round(status.HudMs), DecisionMs = Round(status.DecisionMs),
            ModelMs = Round(result.ModelMs), PipeMs = Round(pipeMs), Accepted = accepted,
            State = result.State.ToString(), Score = valid ? result.Score : null,
            Probability = valid ? result.GankProbability : null, Above = valid ? result.Score >= trigger : null,
            Badge = status.Badge.State.ToString(),
            WarningId = valid && status.Summary.Warnings > previousWarnings ? status.Summary.Warnings : null
        });
    }

    private static double? Round(double? ms) => ms is double n && double.IsFinite(n) ? Math.Round(n, 2) : null;
}
