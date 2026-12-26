using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DLAssistant.Core.Alerts;
using DLAssistant.Core.Counters;
using DLAssistant.Live;
using DLAssistant.Live.Diagnostics;

namespace DLAssistant.Desktop.Overlay;

public sealed class EdgeWindow : Window
{
    private const int ExtendedStyle = -20;
    private const int Transparent = 0x20, ToolWindow = 0x80, NoActivate = 0x08000000;
    private readonly EdgeBadge badge = new();
    private readonly DiagnosticLog? diagnostics;
    private CounterCard? card;
    private IReadOnlyList<CounterTip>? current;
    private double scale = 1;
    private LiveStatus? presented;
    private (int Segment, Indicator State, double? Probability, int? Warning)? lastRender;

    public EdgeWindow(bool live = false, DiagnosticLog? log = null)
    {
        diagnostics = log;
        ShowActivated = false;
        ShowInTaskbar = false;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        IsHitTestVisible = false;
        Content = badge;
        badge.IsLive = live;
        if (!live) badge.SetBinding(EdgeBadge.FrameProperty, "Badge");
        else if (log != null)
            badge.Painted += frame =>
            {
                if (!IsVisible || Content != badge || presented is not { } status) return;
                int? warning = frame.State is Indicator.Warning or Indicator.Critical ? status.Summary.Warnings : null;
                var key = (status.Segment, frame.State, frame.Probability, warning);
                if (key == lastRender || status.Target?.IsForeground() != true) return;
                lastRender = key;
                log.Write(new("render", status.Segment)
                {
                    Badge = frame.State.ToString(), Probability = frame.Probability, WarningId = warning,
                    Second = status.Tick?.Second, ClockS = status.Tick?.ClockS
                });
            };
    }

    public void Apply(double scale, double opacity)
    {
        this.scale = scale;
        badge.LayoutTransform = new ScaleTransform(scale, scale);
        Opacity = opacity;
        FitContent();
        if (badge.IsLive) return;
        Left = 0;
        Top = (SystemParameters.PrimaryScreenHeight - Height) / 2;
    }

    private void FitContent()
    {
        if (card != null && current != null)
        {
            card.LayoutTransform = new ScaleTransform(scale, scale);
            card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            // Setting Width on a shown window can synchronously remeasure its
            // content against the old badge height. Snapshot both dimensions first.
            var desired = card.DesiredSize;
            Width = Math.Ceiling(desired.Width);
            Height = Math.Ceiling(desired.Height);
            return;
        }
        Width = badge.Width * scale;
        Height = badge.Height * scale;
    }

    public void Present(AlertFrame frame, GameWindow game, IReadOnlyList<CounterTip>? tips = null,
                        string? pending = null, LiveStatus? status = null)
    {
        presented = status;
        badge.SetLiveFrame(frame, pending);
        if (frame.Expanded || frame.State == Indicator.Hidden) tips = null;
        bool changed = !ReferenceEquals(tips, current);
        if (changed)
        {
            lastRender = null;
            current = tips;
            if (tips == null)
            {
                Content = badge;
                card = null;
            }
            else
            {
                // Create once on transition, so a prior lineup's measured height
                // cannot be reused before the WPF layout pass runs.
                card = new CounterCard();
                card.SetAdvice(tips);
                if (diagnostics != null && status != null)
                {
                    void Track(string kind) => diagnostics.Write(new(kind, status.Segment)
                        { AdviceItems = tips.Count, ClockS = presented?.Tick?.ClockS });
                    card.Loaded += (_, _) => Track("advice_show");
                    card.Unloaded += (_, _) => Track("advice_hide");
                }
                Content = card;
                if (SystemParameters.ClientAreaAnimation)
                {
                    var slide = new TranslateTransform();
                    card.RenderTransform = slide;
                    slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(
                        -card.Width, 0, TimeSpan.FromMilliseconds(200))
                    { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
                }
            }
            FitContent();
        }
        if (card != null)
            card.Hint.Text = frame.Probability is double probability
                ? $"30 秒风险  {EdgeBadge.Percent(probability)}" : "按需购买";
        if (IsVisible && !changed) return;
        nint hwnd = new WindowInteropHelper(this).EnsureHandle();
        Position(hwnd, game);
        if (!game.IsForeground()) return;
        if (!IsVisible) Show();
        // The move can trigger a DPI change when crossing monitors.
        Position(hwnd, game);
    }

    private void Position(nint hwnd, GameWindow game)
    {
        int height = (int)Math.Round(Height * GetDpiForWindow(hwnd) / 96.0);
        if (!SetWindowPos(hwnd, -1, game.X, game.Y + (game.Height - height) / 2, 0, 0, 0x11))
            throw new InvalidOperationException("无法将悬浮球定位到游戏窗口。");
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        nint hwnd = new WindowInteropHelper(this).Handle;
        int original = GetWindowLong(hwnd, ExtendedStyle);
        int flags = Transparent | ToolWindow | NoActivate;
        SetWindowLong(hwnd, ExtendedStyle, original | flags);
        if ((GetWindowLong(hwnd, ExtendedStyle) & flags) != flags)
            throw new InvalidOperationException("无法启用鼠标穿透。");
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(nint hwnd, int index, int value);
}
