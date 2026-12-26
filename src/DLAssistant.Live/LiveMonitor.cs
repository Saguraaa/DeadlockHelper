using System.Diagnostics;
using DLAssistant.Core.Alerts;
using DLAssistant.Core.Sessions;
using DLAssistant.Capture;
using DLAssistant.Core;
using DLAssistant.Infrastructure.Inference;
using DLAssistant.Infrastructure.Playback;
using DLAssistant.Live.Diagnostics;
using DLAssistant.Vision;

namespace DLAssistant.Live;

public enum MonitorPhase { Waiting, Loading, Sampling, Retrying, Stopped }

// These are observations from the current frame, independent of the 1 Hz model tick.
public sealed record HudProgress(int? SelfSlot, int? Hero, int Known, int? ClockS, string? ClockText, bool MapValid,
    bool Spectating = false, int Team = 0, string? ClockSource = null, string? ClockStatus = null,
    double? ClockAgeS = null, string? EnemyLife = null, bool? SelfMarker = null, string? SelfDetection = null)
{
    public static HudProgress From(Reading hud) => new(hud.SelfSlot,
        hud.SelfSlot is int slot ? hud.Players[slot].HeroId : null,
        hud.Players.Count(p => p.HeroId.HasValue), hud.ClockS, hud.ClockText, hud.Map.map_valid,
        hud.Spectating, hud.Map.observer_team, hud.ClockSource, hud.ClockStatus, hud.ClockAgeS,
        LifeFlags(hud.Players.Skip(6).Select(p => p.Alive)),
        hud.SelfSlot is int me ? hud.Players[me].Marker != null : null, hud.SelfDetection);

    public static string LifeFlags(IEnumerable<bool?> alive) =>
        new(alive.Select(x => x switch { true => 'A', false => 'D', null => '?' }).ToArray());
}

public sealed record LiveStatus(MonitorPhase Phase, string Message, GameWindow? Target = null,
    AlertFrame Badge = default, Decision? Tick = null, string Device = "", double? AgeMs = null,
    double? HudMs = null, double? DecisionMs = null, int Received = 0, int Missed = 0,
    ScreenRatio AppliedRatio = ScreenRatio.Auto, bool HeaderVisible = false, HudProgress? Progress = null,
    LiveSummary Summary = default, int Segment = 0, bool CaptureGap = false)
{
    public long UpdatedAt { get; } = Stopwatch.GetTimestamp();

    // The UI's independent watchdog also handles a blocked IPC request.
    public AlertFrame Display(TimeSpan silent)
    {
        if (Phase != MonitorPhase.Sampling) return default;
        if (Badge.State == Indicator.Hidden)
            return HeaderVisible ? new(Indicator.Unavailable) : default;
        if (silent.TotalSeconds >= 3) return new(Indicator.Unavailable);
        // Capture can still publish status while waiting for a new image. Do not
        // present a previous decision as current during that gap or a pipe stall.
        if (silent.TotalSeconds >= 1 || Badge.Probability.HasValue &&
            (Tick?.State != InputState.Ready || Tick.GankProbability != Badge.Probability))
            return Badge.Expanded ? new(Indicator.Interrupted, Badge.Level) : new(Indicator.Unavailable);
        return Badge;
    }
}

/// <summary>One owner thread for all capture resources. No video writer, frame queue or disk cache.</summary>
public sealed class LiveMonitor(string root, Profile profile, Sensitivity level, string device,
    ScreenRatio ratio = ScreenRatio.Auto, DiagnosticLog? log = null)
{
    private LiveStatus latest = Waiting();
    private int started;
    private int segment;
    private readonly MatchRoster roster = new();
    private readonly Stopwatch uptime = Stopwatch.StartNew();
    private string stage = "窗口检测";
    public LiveStatus Latest => Volatile.Read(ref latest);
    private void Publish(LiveStatus status) => Volatile.Write(ref latest, status);
    private static LiveStatus Waiting() => new(MonitorPhase.Waiting, "等待 Deadlock 切到前台");
    private static bool Delay(CancellationToken stop, int ms) => stop.WaitHandle.WaitOne(ms);

    public Task RunAsync(CancellationToken stop)
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("同一监测实例不能重复启动。");
        return Task.Factory.StartNew(() => Run(stop), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private void Run(CancellationToken stop)
    {
        PredictionPipe? worker = null;
        long? idle = null;
        int failures = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    stage = "窗口检测";
                    var target = GameWindow.Find(ratio);
                    if (target == null)
                    {
                        if (Latest.Phase != MonitorPhase.Waiting) Publish(Waiting());
                        idle ??= Stopwatch.GetTimestamp();
                        if (worker != null && (!worker.Running || Stopwatch.GetElapsedTime(idle.Value).TotalSeconds > 15))
                        {
                            worker.Dispose();
                            worker = null;
                        }
                        Delay(stop, 200);
                        continue;
                    }
                    idle = null;
                    if (worker == null)
                    {
                        stage = "启动模型服务";
                        log?.Write(new("loading", Reason: stage));
                        Publish(new(MonitorPhase.Loading, $"正在加载头像模型和 ST {RiskModels.Variant(profile.Model).ToUpperInvariant()}"));
                        worker = PredictionPipe.StartAsync(root, device, profile.Model, stop).GetAwaiter().GetResult();
                    }
                    if (!target.IsForeground()) continue;
                    Publish(new(MonitorPhase.Loading, "正在连接游戏窗口", Device: worker.Device));
                    segment++;
                    log?.Write(new("segment_start", segment)
                        { Device = worker.Device, Width = target.Width, Height = target.Height });
                    string end = "采集中断";
                    try { end = Sample(target, worker, stop); }
                    finally
                    {
                        if (end is not ("失去前台" or "窗口变化")) roster.Clear();
                        var last = Latest;
                        log?.Write(new("segment_end", segment, stop.IsCancellationRequested ? "停止采集" : end)
                        {
                            Received = last.Segment == segment ? last.Received : 0,
                            Missed = last.Segment == segment ? last.Missed : 0
                        });
                    }
                    Publish(Waiting());
                    stop.ThrowIfCancellationRequested();
                    stage = "重置模型服务";
                    worker.ResetAsync(stop).GetAwaiter().GetResult();
                    failures = 0;
                }
                catch (Exception ex) when (!stop.IsCancellationRequested)
                {
                    var reason = worker?.LastError ?? ex.Message;
                    if (ex is OperationCanceledException) reason = "推理响应超时";
                    if (reason.Contains("requires CUDA")) reason = "头像识别需要可用的 CUDA 环境";
                    // The raw error can include a local path or pipe identifier.
                    string category = ex switch
                    {
                        _ when reason == "头像识别需要可用的 CUDA 环境" => "CUDA 不可用",
                        OperationCanceledException => "响应超时",
                        InvalidOperationException when stage == "窗口检测" => "请使用无边框全屏",
                        ArgumentException when stage == "窗口检测" => "不支持的分辨率或画面比例",
                        _ => ex.GetType().Name
                    };
                    log?.Write(new("retry", Reason: stage + " · " + category));
                    Publish(new(MonitorPhase.Retrying, reason));
                    worker?.Dispose();
                    worker = null;
                    // Bound automatic restart attempts when a required dependency is missing.
                    Delay(stop, Math.Min(15, 2 + failures++ * 3) * 1000);
                }
            }
        }
        catch (Exception) when (stop.IsCancellationRequested) { }
        finally
        {
            Publish(new(MonitorPhase.Stopped, "实时助手已停止"));
            log?.Finish();
            worker?.Dispose();
        }
    }

    private string Sample(GameWindow target, PredictionPipe worker, CancellationToken stop)
    {
        stage = "加载识别模板";
        using var reader = new LiveHud(Path.Combine(root, "artifacts", "templates"), ratio);
        if (!target.IsForeground()) return "失去前台";
        stage = "连接采集窗口";
        using var source = new WindowCapture(target.Handle);
        var alerts = new LiveAlerts(profile.Levels[level]);
        var clock = Stopwatch.StartNew();
        int last = -1, received = 0, lastValid = 0, lastHeader = -1;
        int? gameSeconds = null;
        int? lockedAt = null;
        bool seenMap = false;
        bool rebuildingAfterDeath = false;
        Decision? tick = null;
        double? decisionMs = null;
        while (!stop.IsCancellationRequested && target.IsForeground())
        {
            var ms = clock.ElapsedMilliseconds;
            // 按单调时钟划分 200 毫秒的采样间隔。处理超时时跳过错过的帧，避免用同一张画面补齐历史。
            int index = last < 0 ? 0 : (int)(ms / 200);
            if (index <= last)
            {
                Delay(stop, (int)Math.Clamp((last+1)*200L-ms, 1, 40));
                continue;
            }
            stage = "窗口检测";
            if (index % 5 == 0 && GameWindow.Find(ratio) != target) return "窗口变化";
            stage = last < 0 ? "等待首帧" : "窗口取帧";
            if (!source.TryRead(out var frame) || frame.AgeMs >= 200)
            {
                if (last < 0)
                {
                    if (ms >= 5000) throw new IOException("窗口未返回首帧");
                    Delay(stop, 20);
                    continue;
                }
                last = index;
                alerts.Advance(clock.ElapsedMilliseconds);
                log?.Write(new("gap", segment, frame == null ? "画面未到" : "画面过期")
                    { FrameIndex = index, Received = received, Missed = alerts.Missed, AgeMs = frame?.AgeMs });
                Publish(new(MonitorPhase.Sampling, "等待新画面", target, alerts.Frame,
                    Device: worker.Device, Received: received, Missed: alerts.Missed, AppliedRatio: reader.AppliedRatio,
                    Summary: alerts.Summary, Segment: segment, CaptureGap: true));
                if (index - lastValid >= 25) throw new IOException("窗口连续 5 秒没有新画面");
                continue;
            }
            if (frame.Width != target.Width || frame.Height != target.Height) return "窗口变化";
            if (!target.IsForeground()) return "失去前台";
            if (last < 0) clock.Restart();
            last = index;
            lastValid = index;
            stage = "识别 HUD";
            var start = Stopwatch.GetTimestamp();
            // The pipe request completes on this thread before another capture reuses the crops.
            var observation = reader.ReadCaptured(frame.Bgra, frame.Width, frame.Height, index);
            var hudMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var hud = observation.Hud;
            if (hud.Header || hud.Shop && lastHeader >= 0) lastHeader = index;
            // Do not carry locked heroes or a risk state into another match.
            if (lastHeader >= 0 && index - lastHeader >= 75) return "顶栏消失";
            if (hud.ClockS is int seconds && gameSeconds is int prior && prior - seconds > 8) return "时钟回退";
            int restored = reader.SyncRoster(roster, hud, target.Pid, uptime.Elapsed);
            if (restored > 0)
                log?.Write(new("roster_restored", segment) { ClockS = hud.ClockS, Known = 12 - restored, FrameIndex = index });
            gameSeconds = hud.ClockS ?? gameSeconds;
            // 生死状态随每一帧更新，阵亡时立即撤下提示，无需等到下一次整秒评分。
            bool wasDead = alerts.Dead;
            if (hud.Spectating) alerts.ObserveLife(false);
            else if (hud.SelfSlot is int slot) alerts.ObserveLife(hud.Players[slot].Alive);
            if (!wasDead && alerts.Dead)
            {
                rebuildingAfterDeath = true;
                log?.Write(new("history_reset", segment, hud.Spectating ? "本人观战" : "本人阵亡")
                    { ClockS = hud.ClockS, FrameIndex = index });
            }
            if (alerts.Dead || hud.Spectating)
            {
                tick = null;
                Publish(new(MonitorPhase.Sampling, hud.Spectating ? "阵亡观战，等待复活" : "本人阵亡",
                    target, Device: worker.Device, HudMs: hudMs, Received: received, Missed: alerts.Missed,
                    AppliedRatio: reader.AppliedRatio, HeaderVisible: hud.Header && !hud.Shop,
                    Progress: hud.Header ? HudProgress.From(hud) : null, Summary: alerts.Summary, Segment: segment));
            }
            if (!target.IsForeground()) return "失去前台";
            stage = "推理管道";
            var request = Stopwatch.GetTimestamp();
            // 逐帧向推理进程发送结构化观测和小地图，只有需要复核血条时才请求附带顶栏。
            var result = worker.SendAsync(index, hud, observation.Minimap, observation.Top, stop,
                                         requireTop: LiveObservation.RequiresTop(hud))
                               .GetAwaiter().GetResult();
            var pipeMs = Stopwatch.GetElapsedTime(request).TotalMilliseconds;
            if (!target.IsForeground() || stop.IsCancellationRequested) return "失去前台";
            received++;
            long elapsed = clock.ElapsedMilliseconds;
            // 按收到回复的实际时间推进告警时钟，先标记超时缺口，再接受仍在时限内的决策。
            alerts.Advance(elapsed);
            int warnings = alerts.Summary.Warnings;
            stage = "处理决策";
            if (result != null)
            {
                decisionMs = clock.Elapsed.TotalMilliseconds - 200d * index;
                tick = alerts.Submit(result, elapsed) && !alerts.Dead && !hud.Spectating ? result : null;
            }
            if (tick != null && elapsed >= 1000L * (tick.Second+1) + LiveAlerts.DeadlineMs)
                tick = null;
            var progress = HudProgress.From(hud);
            int known = progress.Known;
            // Recovery in the worker can confirm a map even when the first pass misses it.
            if (!progress.MapValid && result?.State is InputState.Warming or InputState.Ready)
                progress = progress with { MapValid = true };
            seenMap |= progress.MapValid;
            if (known == 12 && hud.SelfSlot.HasValue) lockedAt ??= index;
            if (tick?.State == InputState.Ready) rebuildingAfterDeath = false;
            var badge = lastHeader < 0 || hud.Spectating ? default : alerts.Frame;
            if (badge.State == Indicator.Warming)
            {
                // 60 elapsed samples alone may still include incomplete lineups.
                double complete = lockedAt.HasValue ? (index - lockedAt.Value) / 150d : 0;
                badge = new(Indicator.Warming, Math.Min(badge.Level, complete));
            }
            var status = new LiveStatus(MonitorPhase.Sampling,
                hud.Spectating ? "阵亡观战，等待复活" :
                alerts.Dead ? "本人阵亡" : hud.Shop ? "商店已打开" : !hud.Header ? "等待顶部栏" :
                hud.SelfSlot == null ? "正在确认本人" :
                !seenMap ? "已确认本人，等待小地图" :
                hud.ClockStatus == "时钟停滞" && tick?.ClockS == null ? "时钟停滞，等待恢复" :
                hud.ClockStatus == "推算超时" && tick?.ClockS == null ? "时钟断读，等待校准" :
                known < 12 ? $"正在确认阵容  {known} / 12" : tick?.State switch
                {
                    InputState.Ready => "实时监测中",
                    InputState.Warming when tick.Samples == 60 => "正在积累完整阵容历史",
                    InputState.Warming when rebuildingAfterDeath => $"复活后重新积累  {tick.Samples} / 60",
                    InputState.Warming => "正在积累历史",
                    InputState.Inactive => "等待对局时钟",
                    InputState.Missing when tick.ClockS == null => "等待对局时钟",
                    InputState.Missing when !hud.Map.map_valid => "等待小地图",
                    InputState.Missing => "等待本人位置",
                    _ => "等待有效观测"
                }, target, badge, tick, worker.Device, frame.AgeMs, hudMs,
                decisionMs, received, alerts.Missed, reader.AppliedRatio, hud.Header && !hud.Shop,
                hud.Header && !hud.Shop ? progress : null, alerts.Summary, segment);
            if (result != null)
                log?.Decision(segment, index, status, progress, hud.Shop, result, tick != null,
                              profile.Levels[level].Trigger, warnings, pipeMs);
            Publish(status);
        }
        return "失去前台";
    }
}
