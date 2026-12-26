using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DLAssistant.Core;
using DLAssistant.Core.Alerts;
using DLAssistant.Desktop.Overlay;
using DLAssistant.Desktop.Controls;
using DLAssistant.Core.Counters;
using DLAssistant.Desktop.ViewModels;
using DLAssistant.Infrastructure.Playback;
using DLAssistant.Live;
using Microsoft.Win32;

namespace DLAssistant.Desktop;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer timer = new();
    private EdgeWindow? overlay;
    private DiagnosticsWindow? diagnosis;
    private PlaybackViewModel? model;
    private readonly string preferences = Path.Combine(App.Root, "artifacts", "desktop-settings.json");
    private Sensitivity level = Sensitivity.Standard;
    private CancellationTokenSource? analysis;
    private CounterPanel? counters;
    private readonly string counterPath;
    private bool ruleLoadFailed;

    public MainWindow() : this(Path.Combine(App.Root, "artifacts", "counter-rules.json")) { }

    public MainWindow(string ruleFile)
    {
        counterPath = ruleFile;
        InitializeComponent();
        try { Live.UseCounterRules(CounterRules.Load(counterPath)); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            ruleLoadFailed = true;
            CounterMode.ToolTip = "反制配置读取失败，请打开此页查看详情。";
        }
        try
        {
            if (File.Exists(preferences))
            {
                var settings = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(preferences));
                if (settings != null && Enum.IsDefined(settings.Level))
                {
                    level = settings.Level;
                    Live.Device = settings.Device;
                    Live.Ratio = settings.Ratio;
                    Live.ShowCounters = settings.ShowCounters;
                    Sizing.Value = Math.Clamp(settings.Scale, Sizing.Minimum, Sizing.Maximum);
                    OpacitySlider.Value = Math.Clamp(settings.Alpha, OpacitySlider.Minimum, OpacitySlider.Maximum);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Notice.Text = "设置读取失败，已使用默认值";
        }
        RefreshSize();
        timer.Tick += (_, _) =>
        {
            if (model is not { Playing: true }) return;
            if (model.Position >= model.End) model.Pause();
            else model.Position++;
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(handle)?.AddHook(UpdateDisplay);
        Live.SetMonitorSize(GameWindow.MonitorSize(handle));
    }

    // Monitor bounds are physical pixels. Do not infer the game ratio from WPF layout units.
    private nint UpdateDisplay(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int WindowPosChanged = 0x0047, DisplayChange = 0x007e;
        if (message is WindowPosChanged or DisplayChange)
            Live.SetMonitorSize(GameWindow.MonitorSize(hwnd));
        return 0;
    }

    private void ToLive(object sender, RoutedEventArgs e) => ShowLive();

    public void ShowLive()
    {
        if (analysis != null || Live.Visibility == Visibility.Visible) return;
        if (!LeaveCounters()) return;
        model?.Pause();
        overlay?.Close();
        diagnosis?.Close();
        External.IsChecked = false;
        LiveMode.IsChecked = true;
        Live.Level = model?.Level ?? level;
        Live.SizeSlider.Value = Sizing.Value;
        Live.AlphaSlider.Value = OpacitySlider.Value;
        Viewer.Visibility = Empty.Visibility = OpenButton.Visibility = ImportButton.Visibility = Visibility.Collapsed;
        DataContext = null;
        Live.Visibility = Visibility.Visible;
        Title = "DLAssistant · 实时助手";
        Notice.Text = ruleLoadFailed ? "无法读取自定义反制配置，暂用内置规则" : "";
        Footnote.Text = "本机推理   ·   实时画面不保存";
    }

    private void ToReplay(object sender, RoutedEventArgs e)
    {
        if (!LeaveCounters()) return;
        SelectReplay();
        if (model == null)
        {
            var folder = Path.Combine(App.Root, "artifacts", "playback");
            var example = Path.Combine(folder, "playback-a2.json");
            if (!File.Exists(example)) example = Path.Combine(folder, "playback.json");
            if (File.Exists(example)) Open(example);
            else Empty.Text = "选择右上角的「打开回放」载入本地 playback.json，或用「分析录像」从玩家视角视频生成回放。";
        }
    }

    private void ToCounters(object sender, RoutedEventArgs e)
    {
        if (analysis != null || CounterHost.Visibility == Visibility.Visible) return;
        PauseLive();
        model?.Pause();
        overlay?.Close();
        diagnosis?.Close();
        External.IsChecked = false;
        DataContext = null;
        Viewer.Visibility = Empty.Visibility = OpenButton.Visibility = ImportButton.Visibility = Visibility.Collapsed;
        CounterMode.IsChecked = true;
        counters ??= new CounterPanel(counterPath);
        CounterHost.Content = counters;
        CounterHost.Visibility = Visibility.Visible;
        Notice.Text = "";
        Title = "DLAssistant · 反制装备";
        Footnote.Text = "本机配置   ·   离开页面时自动保存";
    }

    private bool LeaveCounters()
    {
        if (CounterHost.Visibility != Visibility.Visible || counters == null) return true;
        if (!counters.TrySave())
        {
            CounterMode.IsChecked = true;
            return false;
        }
        ruleLoadFailed = counters.ReadOnly;
        if (!ruleLoadFailed) Live.UseCounterRules(counters.Saved);
        CounterHost.Visibility = Visibility.Collapsed;
        return true;
    }

    private void PauseLive()
    {
        if (Live.Visibility != Visibility.Visible) return;
        Live.Stop();
        Live.Visibility = Visibility.Collapsed;
        Sizing.Value = Live.SizeSlider.Value;
        OpacitySlider.Value = Live.AlphaSlider.Value;
        level = Live.Level;
        if (model != null) model.Level = level;
    }

    private void SelectReplay()
    {
        ReplayMode.IsChecked = true;
        Title = "DLAssistant · 录像回放";
        PauseLive();
        DataContext = model;
        OpenButton.Visibility = ImportButton.Visibility = Visibility.Visible;
        Viewer.Visibility = model == null ? Visibility.Collapsed : Visibility.Visible;
        Empty.Visibility = model == null ? Visibility.Visible : Visibility.Collapsed;
        Footnote.Text = "仅回放本地数据   ·   未连接游戏";
    }

    public void Open(string path)
    {
        if (!LeaveCounters()) return;
        SelectReplay();
        model?.Pause();
        try
        {
            var files = ReplayFiles.Open(path, AppContext.BaseDirectory);
            var next = new PlaybackViewModel(files, model?.Level ?? level);
            if (model != null) model.PropertyChanged -= OnUpdate;
            overlay?.Close();
            External.IsChecked = false;
            diagnosis?.Close();
            DataContext = model = next;
            model.PropertyChanged += OnUpdate;
            External.IsEnabled = true;
            Empty.Visibility = Visibility.Collapsed;
            Viewer.Visibility = Visibility.Visible;
            Notice.Text = "";
            RefreshSize();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or JsonException or NotSupportedException)
        {
            var message = error switch
            {
                FileNotFoundException or DirectoryNotFoundException => "未找到回放，请打开本地 playback.json。",
                JsonException => "回放格式不正确，请选择由离线工具生成的文件。",
                _ => $"无法读取回放。{error.Message}"
            };
            if (model == null) Empty.Text = message;
            else Notice.Text = message;
        }
    }

    private void OnUpdate(object? sender, PropertyChangedEventArgs args)
    {
        if (model == null) return;
        timer.Interval = TimeSpan.FromSeconds(1.0 / model.Speed);
        if (model.Playing && !timer.IsEnabled) timer.Start();
        if (!model.Playing) timer.Stop();
        if ((!model.Enabled || model.Position == model.End) && overlay != null)
        {
            overlay.Close();
            External.IsChecked = false;
        }
        External.IsEnabled = model.Enabled && model.Position < model.End;
        diagnosis?.Refresh(model);
    }

    private void Browse(object sender, RoutedEventArgs e)
    {
        model?.Pause();
        var dialog = new OpenFileDialog { Filter = "离线预警回放 (*.json)|*.json", Title = "打开回放" };
        if (dialog.ShowDialog(this) == true) Open(dialog.FileName);
    }

    private async void Analyze(object sender, RoutedEventArgs e)
    {
        if (analysis != null) return;
        model?.Pause();
        var dialog = new OpenFileDialog
        {
            Filter = "16:9 / 16:10 玩家录像|*.mp4;*.mkv;*.avi;*.mov",
            Title = "选择 1080p、1200p、1440p 或 1600p 恒定帧率录像，预览和识别缓存将保存在助手目录"
        };
        if (dialog.ShowDialog(this) != true) return;
        overlay?.Close();
        External.IsChecked = false;
        diagnosis?.Close();
        Notice.Text = "";
        using var pending = new CancellationTokenSource();
        analysis = pending;
        Modes.IsEnabled = OpenButton.IsEnabled = ImportButton.IsEnabled = Viewer.IsEnabled = false;
        var active = DataContext;
        DataContext = null;
        ProgressPanel.Visibility = Visibility.Visible;
        ImportFile.Text = Path.GetFileName(dialog.FileName);
        ProgressText.Text = "准备本地识别工具…";
        var progress = new Progress<string>(line => ProgressText.Text = line);
        try
        {
            string file = await new VideoImport(App.Root).BuildAsync(dialog.FileName, progress, pending.Token);
            if (!pending.IsCancellationRequested)
            {
                DataContext = active;
                Open(file);
                if (Notice.Text == "" && model != null)
                    Notice.Text = $"已生成  artifacts/recordings/{model.Source}/playback.json";
            }
        }
        catch (OperationCanceledException) { Notice.Text = "已取消分析"; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
            or Win32Exception or UnauthorizedAccessException or ArgumentException)
        {
            Notice.Text = ex.Message;
            if (model == null) Empty.Text = ex.Message;
        }
        finally
        {
            analysis = null;
            DataContext ??= active;
            ProgressPanel.Visibility = Visibility.Collapsed;
            Modes.IsEnabled = OpenButton.IsEnabled = ImportButton.IsEnabled = Viewer.IsEnabled = true;
        }
    }

    private void StopAnalysis(object sender, RoutedEventArgs e) => analysis?.Cancel();

    private void ShowDiagnostics(object sender, RoutedEventArgs e)
    {
        if (Diagnostics.IsChecked != true) { diagnosis?.Close(); return; }
        if (model == null) return;
        diagnosis = new DiagnosticsWindow { Owner = this, DataContext = model };
        diagnosis.Closed += (_, _) => { diagnosis = null; Diagnostics.IsChecked = false; };
        diagnosis.Refresh(model);
        diagnosis.Show();
    }

    private void ToggleOverlay(object sender, RoutedEventArgs e)
    {
        if (External.IsChecked != true) { overlay?.Close(); return; }
        overlay = new EdgeWindow { DataContext = model };
        overlay.Closed += (_, _) => overlay = null;
        RefreshSize();
        try { overlay.Show(); }
        catch (InvalidOperationException ex)
        {
            overlay?.Close();
            External.IsChecked = false;
            Notice.Text = ex.Message;
        }
    }

    private void RefreshSize()
    {
        if (OpacitySlider == null || Sizing == null) return;
        overlay?.Apply(Sizing.Value, OpacitySlider.Value);
        var scale = .84 * Sizing.Value;
        Inline.LayoutTransform = new ScaleTransform(scale, scale);
        Inline.Opacity = OpacitySlider.Value;
    }

    private void ResizeOverlay(object sender, RoutedPropertyChangedEventArgs<double> e) => RefreshSize();
    private void BeforeSeek(object sender, MouseButtonEventArgs e) => model?.Pause();
    private void ExitWindow(object sender, RoutedEventArgs e) => Close();
    private void MinimizeWindow(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeWindow(object sender, RoutedEventArgs e) => WindowState =
        WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    protected override void OnClosing(CancelEventArgs e)
    {
        if (counters != null && !counters.TrySave()) e.Cancel = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        analysis?.Cancel();
        timer.Stop();
        overlay?.Close();
        Live.Stop();
        Live.FinishLogs();
        if (model != null) model.PropertyChanged -= OnUpdate;
        var settings = Live.Visibility == Visibility.Visible
            ? new Preferences(Live.Level, Live.SizeSlider.Value, Live.AlphaSlider.Value, Live.Device, Live.Ratio, Live.ShowCounters)
            : new Preferences(model?.Level ?? level, Sizing.Value, OpacitySlider.Value, Live.Device, Live.Ratio, Live.ShowCounters);
        try { File.WriteAllText(preferences, JsonSerializer.Serialize(settings)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.WriteLine(error.Message); }
        base.OnClosed(e);
    }

    private sealed record Preferences(Sensitivity Level, double Scale, double Alpha, string Device = "auto",
                                      ScreenRatio Ratio = ScreenRatio.Auto, bool ShowCounters = true);
}
