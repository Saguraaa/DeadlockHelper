using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DLAssistant.Core;
using DLAssistant.Core.Alerts;
using DLAssistant.Core.Counters;
using DLAssistant.Core.Sessions;
using DLAssistant.Desktop.Overlay;
using DLAssistant.Infrastructure;
using DLAssistant.Infrastructure.Playback;
using DLAssistant.Live;
using DLAssistant.Live.Diagnostics;

namespace DLAssistant.Desktop.Controls;

public partial class LivePanel : UserControl
{
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private CancellationTokenSource? cancellation;
    private LiveMonitor? monitor;
    private DiagnosticLog? log;
    private OpeningAdvice opening = new();
    private CounterRules rules = new();
    private readonly Stopwatch uptime = Stopwatch.StartNew();
    private LiveStatus? rendered;
    private EdgeWindow? edge;
    private GameWindow? target;
    private string? lastSession;
    private string? lastHeader;
    private LiveSummary? lastSummary;
    private (int Width, int Height)? monitorSize;

    public LivePanel()
    {
        InitializeComponent();
        foreach (var option in new[] { RatioAuto, RatioWide, RatioTall })
            option.Checked += (_, _) => UpdateFormat();
        ScalePreview();
        Standby();
        refresh.Tick += (_, _) => Refresh();
    }

    public Sensitivity Level
    {
        get => Low.IsChecked == true ? Sensitivity.Conservative :
               High.IsChecked == true ? Sensitivity.Sensitive : Sensitivity.Standard;
        set => (value == Sensitivity.Conservative ? Low : value == Sensitivity.Sensitive ? High : Medium).IsChecked = true;
    }

    public string Device
    {
        get => GPU.IsChecked == true ? "cuda" : CPU.IsChecked == true ? "cpu" : "auto";
        set => (value == "cuda" ? GPU : value == "cpu" ? CPU : Auto).IsChecked = true;
    }

    public ScreenRatio Ratio
    {
        get => RatioWide.IsChecked == true ? ScreenRatio.Ratio16x9 :
               RatioTall.IsChecked == true ? ScreenRatio.Ratio16x10 : ScreenRatio.Auto;
        set => (value == ScreenRatio.Ratio16x9 ? RatioWide :
                value == ScreenRatio.Ratio16x10 ? RatioTall : RatioAuto).IsChecked = true;
    }

    public bool ShowCounters
    {
        get => AutoCounters.IsChecked == true;
        set => AutoCounters.IsChecked = value;
    }

    private void PreviewCounters(object sender, RoutedEventArgs e) =>
        ShowSample(Emblem.Visibility == Visibility.Visible);

    public void UseCounterRules(CounterRules next)
    {
        rules = next;
        opening = new OpeningAdvice(next);
        ShowSample(false);
    }

    private void ShowSample(bool show)
    {
        var tips = show ? rules.Recommend(7, 76, 80, 87, 63, 64, 72) : null;
        if (tips != null) SampleCard.SetAdvice(tips);
        EmptySample.Visibility = tips is { Count: 0 } ? Visibility.Visible : Visibility.Collapsed;
        SampleCard.Visibility = tips is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        Emblem.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        CounterPreview.Content = show ? "收起" : "示例";
    }

    public void SetMonitorSize((int Width, int Height)? size)
    {
        if (monitorSize == size) return;
        monitorSize = size;
        UpdateFormat();
    }

    private void UpdateFormat()
    {
        if (rendered is { Target: { } game } status)
        {
            var actual = ScreenRatios.Describe(game.Width, game.Height);
            var applied = status.AppliedRatio switch
            {
                ScreenRatio.Ratio16x9 => "16:9",
                ScreenRatio.Ratio16x10 => "16:10",
                _ => "检测中"
            };
            Format.Text = $"游戏 {game.Width} × {game.Height}（{actual}）    ·    识别 {applied}    ·    {status.Device.ToUpperInvariant()}    ·    每秒 5 帧";
            return;
        }
        string display = monitorSize is { } size
            ? $"当前屏幕 {size.Width} × {size.Height}（{ScreenRatios.Describe(size.Width, size.Height)}）"
            : "无边框全屏";
        string choice = Ratio switch
        {
            ScreenRatio.Ratio16x9 => "按 16:9 居中识别",
            ScreenRatio.Ratio16x10 when monitorSize is { } current &&
                ScreenRatios.Detect(current.Width, current.Height) != ScreenRatio.Ratio16x10 =>
                "手动 16:10 需同宽高比的游戏窗口",
            ScreenRatio.Ratio16x10 => "按 16:10 全屏识别",
            _ => "自动跟随游戏窗口"
        };
        Format.Text = $"{display}    ·    {choice}";
    }

    private void Standby(string? error = null)
    {
        PreviewTitle.Text = "悬浮球示例";
        PreviewEmpty.Visibility = Visibility.Collapsed;
        Preview.IsExample = true;
        PreviewToggle.Visibility = Visibility.Visible;
        ShowExample(false);
        DisplaySummary(false);
        lastSession = null;
        lastHeader = null;
        Recognition.Visibility = Visibility.Collapsed;
        Recognition.Text = "";
        Options.IsEnabled = true;
        AutoCounters.IsEnabled = CounterPreview.IsEnabled = true;
        Options.Opacity = 1;
        Toggle.Content = "启动实时助手";
        Toggle.Background = (Brush)FindResource("Teal");
        Toggle.Foreground = (Brush)FindResource("Dark");
        Dot.Fill = (Brush)FindResource(error == null ? "Sub" : "Hot");
        RunState.Text = "未启动";
        Headline.Text = error == null ? "等待启动" : "实时助手已停止";
        Detail.Text = error ?? "启动后切回 Deadlock，助手只在游戏位于前台时采集画面";
        UpdateFormat();
        Probability.Text = "—";
        History.Text = "— / 60";
        Latency.Text = "— ms";
        Missed.Text = "—";
    }

    internal void ShowRunningControls()
    {
        PreviewTitle.Text = "当前悬浮球";
        Preview.IsExample = false;
        PreviewToggle.Visibility = Visibility.Collapsed;
        Preview.SetLiveFrame(default, null);
        ShowSample(false);
        AutoCounters.IsEnabled = CounterPreview.IsEnabled = false;
        Options.IsEnabled = false;
        Options.Opacity = .65;
        Toggle.Content = "停止实时助手";
        Toggle.Background = (Brush)FindResource("Background");
        Toggle.Foreground = (Brush)FindResource("Hot");
    }

    private async void ToggleRun(object sender, RoutedEventArgs e)
    {
        if (cancellation != null) { Stop(); return; }
        using var source = new CancellationTokenSource();
        cancellation = source;
        string? error = null;
        try
        {
            PythonRuntime.Resolve(App.Root);
            ClientLayout.RequireTemplates(App.Root);
            var profile = ReplayFiles.ProfileFor(RiskModels.A2, AppContext.BaseDirectory);
            log = new DiagnosticLog(App.Root, profile.Model, profile.Levels[Level], Level,
                Device, Ratio, SizeSlider.Value, AlphaSlider.Value);
            LogCaption.Text = "导出日志";
            monitor = new LiveMonitor(App.Root, profile, Level, Device, Ratio, log);
            ShowRunningControls();
            refresh.Start();
            Refresh();
            await monitor.RunAsync(source.Token);
        }
        catch (Exception ex) { error = ex.Message; }
        finally
        {
            if (cancellation == source) Stop(error);
        }
    }

    public void Stop(string? error = null)
    {
        refresh.Stop();
        CloseBadge();
        var source = cancellation;
        cancellation = null;
        monitor = null;
        rendered = null;
        source?.Cancel();
        Standby(error);
    }

    private void OpenLogs(object sender, RoutedEventArgs e) =>
        new LogExportWindow(log) { Owner = Window.GetWindow(this) }.ShowDialog();

    // Shutdown is the only time we wait on the UI thread, with a hard limit.
    internal void FinishLogs()
    {
        if (log != null) Task.WhenAny(log.Completion, Task.Delay(TimeSpan.FromSeconds(2))).Wait();
    }

    private void Refresh()
    {
        if (monitor == null) return;
        if (log?.Error != null) LogCaption.Text = "日志异常";
        var status = monitor.Latest;
        var silence = Stopwatch.GetElapsedTime(status.UpdatedAt);
        var badge = status.Display(silence);
        string pending = silence.TotalSeconds >= 1 ? "数据中断" : status.Message;
        var game = status.Target;
        if (game != target || game == null || !game.IsForeground() || badge.State == Indicator.Hidden)
            CloseBadge();
        if (game != null && badge.State != Indicator.Hidden && game.IsForeground())
        {
            try
            {
                if (edge == null)
                {
                    target = game;
                    edge = new EdgeWindow(live: true, log);
                    edge.Apply(SizeSlider.Value, AlphaSlider.Value);
                }
                var decision = ShowCounters && status.HeaderVisible && silence.TotalSeconds < 1
                    ? status.Tick : null;
                // After a missed 1 Hz decision, fresh HUD frames can arrive
                // before the next decision. Keep the card through that gap.
                bool gap = ShowCounters && silence.TotalSeconds < 1 &&
                    (status.CaptureGap || status.Tick == null && status.HeaderVisible &&
                     status.Progress is { Spectating: false, Known: 12 } &&
                     status.Badge.State != Indicator.Hidden);
                edge.Present(badge, game, opening.Update(decision, badge, uptime.Elapsed, gap), pending, status);
            }
            catch (Exception ex)
            {
                log?.Write(new("overlay_error", status.Segment, ex.GetType().Name) { Second = status.Tick?.Second });
                Stop(ex.Message);
                return;
            }
        }
        if (rendered == status)
        {
            if (game != null && silence.TotalSeconds >= 1)
            {
                Dot.Fill = (Brush)FindResource("Gold");
                Headline.Text = "等待新的观测";
                Preview.SetLiveFrame(badge, pending);
                Probability.Text = "—";
                RunState.Text = "数据中断";
            }
            return;
        }
        RenderStatus(status, silence);
    }

    internal void RenderStatus(LiveStatus status, TimeSpan silence)
    {
        var game = status.Target;
        rendered = status;
        if (status.Phase == MonitorPhase.Loading)
        {
            lastHeader = null;
            lastSession = null;
        }
        if (status.Progress is { } progress) lastHeader = Describe(progress);
        Recognition.Text = status.Phase switch
        {
            MonitorPhase.Sampling when status.Progress != null => lastHeader,
            MonitorPhase.Waiting when lastHeader != null => "上次识别  " + lastHeader,
            _ => ""
        };
        Recognition.Visibility = string.IsNullOrEmpty(Recognition.Text) ? Visibility.Collapsed : Visibility.Visible;
        bool retry = status.Phase == MonitorPhase.Retrying;
        Dot.Fill = (Brush)FindResource(retry ? "Hot" : status.Phase == MonitorPhase.Sampling ? "Teal" : "Gold");
        RunState.Text = status.Phase switch
        {
            MonitorPhase.Waiting => "等待窗口",
            MonitorPhase.Loading => "连接中",
            MonitorPhase.Sampling => "已连接",
            MonitorPhase.Retrying => "正在重试",
            _ => "已停止"
        };
        Headline.Text = retry ? "暂时无法连接" : status.Message;
        var badge = status.Display(silence);
        PreviewEmpty.Visibility = badge.State == Indicator.Hidden ? Visibility.Visible : Visibility.Collapsed;
        Preview.SetLiveFrame(badge, silence.TotalSeconds >= 1 ? "数据中断" : status.Message);
        Probability.Text = badge.Probability is double p ? EdgeBadge.Percent(p) : "—";
        bool sampling = status.Phase == MonitorPhase.Sampling;
        if (sampling) lastSummary = status.Summary;
        DisplaySummary(sampling);
        Detail.Text = status.Phase switch
        {
            MonitorPhase.Waiting => lastSession ?? "从确认阵容起积累约 30 秒历史，切出游戏后会重新开始",
            MonitorPhase.Loading => "首次加载需要一点时间，请保持游戏在前台",
            MonitorPhase.Sampling => $"已处理 {status.Received} 帧    ·    画面帧龄 {Ms(status.AgeMs)}    ·    HUD 识别 {Ms(status.HudMs)}",
            _ => status.Message
        };
        UpdateFormat();
        if (game != null)
        {
            lastSession = $"上次状态「{status.Message}」  ·  回到游戏后重新积累历史";
            History.Text = (status.Tick?.Samples.ToString() ?? "—") + " / 60";
            Latency.Text = Ms(status.DecisionMs);
            Missed.Text = status.Missed.ToString();
        }
    }

    private void DisplaySummary(bool sampling)
    {
        if (lastSummary is not { } summary) return;
        string peak = summary.Peak is double p ? EdgeBadge.Percent(p) : "—";
        Summary.Text = $"{(sampling ? "本段" : "上段")}有效预测 {summary.Predictions} 次    ·    最高风险 {peak}    ·    触发预警 {summary.Warnings} 次";
        Summary.Visibility = Visibility.Visible;
    }

    private static string Describe(HudProgress hud)
    {
        string? hero = CounterCatalog.Heroes.FirstOrDefault(h => h.Id == hud.Hero)?.Name;
        string self = hud.SelfSlot is int slot ? $"{hero ?? "英雄待确认"}（己方第 {slot + 1} 格）" :
            hud.Spectating ? "复活后确认本人" : "本人待确认";
        string time = hud.ClockS is int seconds ? $"{(hud.ClockSource == "estimate" ? "推算" : "时钟")} {seconds / 60}:{seconds % 60:00}" :
            hud.ClockText is { } digits ? $"时钟 {digits} {hud.ClockStatus ?? "待确认"}" : hud.ClockStatus ?? "未读到时钟";
        string map = !hud.MapValid ? "未见小地图" : hud.Team switch
        {
            3 => "蓝方小地图",
            2 => "橙方小地图",
            _ => "已见小地图"
        };
        return $"{self}  ·  阵容 {hud.Known}/12  ·  {time}  ·  {map}";
    }

    private static string Ms(double? value) => (value?.ToString("0") ?? "—") + " ms";

    private void CloseBadge()
    {
        opening.Dismiss();
        edge?.Close();
        edge = null;
        target = null;
    }

    private void PreviewClick(object sender, RoutedEventArgs e) => ShowExample(!Preview.Frame.Expanded);

    private void ShowExample(bool expanded)
    {
        Preview.SetLiveFrame(expanded ? new(Indicator.Warning, .36, .36) : new(Indicator.Idle, Probability: .132), null);
        PreviewToggle.Content = expanded ? "收起" : "展开";
    }

    private void ScalePreview()
    {
        if (SizeSlider == null || AlphaSlider == null) return;
        var scale = SizeSlider.Value * .84;
        Preview.LayoutTransform = new ScaleTransform(scale, scale);
        Preview.Opacity = AlphaSlider.Value;
    }

    private void ResizeBadge(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        ScalePreview();
        if (edge != null) CloseBadge();
    }
}
