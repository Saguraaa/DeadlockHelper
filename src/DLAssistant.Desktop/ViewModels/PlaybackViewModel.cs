using System.ComponentModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DLAssistant.Infrastructure.Playback;
using DLAssistant.Core.Alerts;
using DLAssistant.Core.Sessions;

namespace DLAssistant.Desktop.ViewModels;

public sealed class PlaybackViewModel : INotifyPropertyChanged
{
    private readonly ReplayFiles files;
    private int position;
    private bool enabled = true;
    private Sensitivity sensitivity = Sensitivity.Standard;
    private AlertFrame[] states = [];
    private int[] starts = [];
    private int speedIndex;
    private static readonly int[] Speeds = [1, 2, 4, 8];

    public PlaybackViewModel(ReplayFiles files, Sensitivity level = Sensitivity.Standard)
    {
        this.files = files;
        sensitivity = level;
        Recalculate();
        int idle = Array.FindIndex(states, s => s.State == Indicator.Idle);
        position = starts.FirstOrDefault(Math.Max(idle, 0));
        LoadImage();
        Play = new ActionCommand(TogglePlayback);
        Next = new ActionCommand(() => Jump(true));
        Previous = new ActionCommand(() => Jump(false));
        ChangeSpeed = new ActionCommand(() => { speedIndex = (speedIndex+1) % Speeds.Length; Notify(); });
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public ICommand Play { get; }
    public ICommand Next { get; }
    public ICommand Previous { get; }
    public ICommand ChangeSpeed { get; }
    public int Speed => Speeds[speedIndex];
    public string SpeedLabel => $"{Speed}×";
    public bool Playing { get; private set; }
    public string PlayLabel => Playing ? "暂停" : "播放";
    public string PlayIcon => Playing ? "M 2,1 H 6 V 15 H 2 Z M 10,1 H 14 V 15 H 10 Z" : "M 3,0 L 16,8 3,16 Z";
    public bool HasAlerts => enabled && starts.Length > 0;
    public string Model => files.Recording.Model;
    public string ModelLabel => $"ST · {RiskModels.Variant(Model).ToUpperInvariant()}";
    public string Device => files.Recording.Device.ToUpperInvariant();
    public string Subject => files.Recording.Subject;
    public string Source => files.Recording.Session;
    public int End => files.Recording.Ticks.Length-1;
    public Decision Current => files.Recording.Ticks[Position];
    public AlertFrame[] Timeline => enabled ? states : [];
    public AlertFrame Badge => enabled && position < End ? states[position] : default;
    public BitmapSource? Preview { get; private set; }
    public string ImageMessage { get; private set; } = "";
    public string Now => Format(Position);
    public string Duration => Format(End);
    public string Clock => Current.ClockS is int seconds ? Format(seconds) : "—";
    public string Score => Current.Score?.ToString("F3") ?? "—";
    public string Probability => Current.GankProbability?.ToString("P1") ?? "—";
    public string RiskLabel => Model == RiskModels.A2 ? $"未来 30 秒被 Gank 的估计概率  {Probability}" : "每秒一帧";
    public string Timing => Current.ModelMs is double ms ? $"{ms:F1} ms" : "—";
    public string History => $"{Current.Samples} / 60";
    public string Map => $"兵线 {Current.Fronts}/6     营地 {Current.Camps}/44";
    public string Status => position == End ? "回放结束" : !enabled ? "预警已关闭" : Badge.State switch
    {
        Indicator.Warming => $"积累历史  {History}",
        Indicator.Idle => "监测中",
        Indicator.Warning => "GANK 预警",
        Indicator.Critical => "高危预警",
        Indicator.Interrupted => "数据中断 · 保留预警",
        Indicator.Unavailable => "等待有效画面",
        _ => Current.State == InputState.Dead ? "玩家阵亡" : "等待对局"
    };
    public string LevelLabel => Model == RiskModels.A2
        ? $"连续 {files.Profile.Levels[Level].Confirmations} 次达到触发线后提醒"
        : Level switch
    {
        Sensitivity.Conservative => "仅在分数较高时提醒",
        Sensitivity.Sensitive => "更早响应风险变化",
        _ => "连续两次达到触发线后提醒"
    };
    public int Position
    {
        get => position;
        set
        {
            int next = Math.Clamp(value, 0, End);
            if (next == position) return;
            position = next;
            if (position == End) Playing = false;
            LoadImage();
            Notify();
        }
    }
    public bool Enabled
    {
        get => enabled;
        set { if (enabled != value) { enabled = value; Notify(); } }
    }
    public Sensitivity Level
    {
        get => sensitivity;
        set { if (sensitivity != value) { sensitivity = value; Recalculate(); Notify(); } }
    }
    public bool Conservative { get => Level == Sensitivity.Conservative; set { if (value) Level = Sensitivity.Conservative; } }
    public bool Standard { get => Level == Sensitivity.Standard; set { if (value) Level = Sensitivity.Standard; } }
    public bool Sensitive { get => Level == Sensitivity.Sensitive; set { if (value) Level = Sensitivity.Sensitive; } }

    private void Recalculate()
    {
        states = files.Recording.Evaluate(files.Profile.Levels[sensitivity]);
        starts = Enumerable.Range(0, states.Length)
            .Where(i => states[i].Expanded && (i == 0 || !states[i-1].Expanded)).ToArray();
    }

    private void Jump(bool forward)
    {
        if (!HasAlerts) return;
        Position = forward ? starts.FirstOrDefault(t => t > position, starts[0])
            : starts.LastOrDefault(t => t < position, starts[^1]);
    }
    private void TogglePlayback()
    {
        if (position == End) Position = 0;
        Playing = !Playing;
        Notify();
    }
    public void Pause()
    {
        if (Playing) TogglePlayback();
    }
    private static string Format(int seconds) => $"{seconds/60:00}:{seconds%60:00}";
    private void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    private void LoadImage()
    {
        Preview = null;
        ImageMessage = "该时刻没有预览帧";
        string path = Path.Combine(files.PreviewDirectory, $"{position}.jpg");
        if (!File.Exists(path)) return;
        try
        {
            using var file = File.OpenRead(path);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 960;
            image.StreamSource = file;
            image.EndInit();
            image.Freeze();
            Preview = image;
            ImageMessage = "";
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException or UnauthorizedAccessException)
        {
            ImageMessage = "预览帧读取失败";
        }
    }

    private sealed class ActionCommand(Action run) : ICommand
    {
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => run();
        public event EventHandler? CanExecuteChanged { add {} remove {} }
    }
}
