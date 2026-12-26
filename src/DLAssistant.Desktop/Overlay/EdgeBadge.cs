using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DLAssistant.Core.Alerts;

namespace DLAssistant.Desktop.Overlay;

/// <summary>Shared vector drawing for the embedded preview and the transparent edge window.</summary>
public sealed class EdgeBadge : FrameworkElement
{
    public static readonly DependencyProperty FrameProperty = DependencyProperty.Register(
        nameof(Frame), typeof(AlertFrame), typeof(EdgeBadge), new FrameworkPropertyMetadata(
            default(AlertFrame), FrameworkPropertyMetadataOptions.AffectsRender, Changed));
    private static readonly DependencyProperty SlideProperty = DependencyProperty.Register(
        "Slide", typeof(double), typeof(EdgeBadge),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty AmountProperty = DependencyProperty.Register(
        "Amount", typeof(double), typeof(EdgeBadge),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public AlertFrame Frame { get => (AlertFrame)GetValue(FrameProperty); set => SetValue(FrameProperty, value); }

    public bool IsLive { get; set; }
    public bool IsExample { get; set; }
    internal event Action<AlertFrame>? Painted;
    private string? pending;

    public void SetLiveFrame(AlertFrame frame, string? message)
    {
        if (Frame != frame) Frame = frame;
        string? caption = frame.State is Indicator.Warming or Indicator.Unavailable ? message : null;
        if (pending == caption) return;
        pending = caption;
        InvalidateVisual();
    }

    internal static string Percent(double probability) =>
        probability.ToString("0.0%", CultureInfo.InvariantCulture);

    public EdgeBadge()
    {
        Width = 222;
        Height = 64;
        ClipToBounds = true;
        IsHitTestVisible = false;
    }

    private static void Changed(DependencyObject obj, DependencyPropertyChangedEventArgs args)
    {
        var control = (EdgeBadge)obj;
        var current = (AlertFrame)args.NewValue;
        var previous = (AlertFrame)args.OldValue;
        control.Animate(SlideProperty, current.Expanded ? 1 : 0,
            previous.Expanded != current.Expanded && current.State != Indicator.Hidden ? 200 : 0);
        if (current.Probability == null)
            control.Animate(AmountProperty, current.Level, current.Expanded && previous.Expanded ? 160 : 0);
    }

    private void Animate(DependencyProperty property, double target, int ms)
    {
        var prior = (double)GetValue(property);
        BeginAnimation(property, null);
        SetValue(property, target);
        if (IsVisible && ms > 0 && SystemParameters.ClientAreaAnimation)
        {
            BeginAnimation(property, new DoubleAnimation(prior, target, TimeSpan.FromMilliseconds(ms))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        DrawBadge(dc);
        if (IsVisible && Frame.State != Indicator.Hidden) Painted?.Invoke(Frame);
    }

    private void DrawBadge(DrawingContext dc)
    {
        var state = Frame.State;
        if (state == Indicator.Hidden) return;
        double f = (double)GetValue(SlideProperty);
        double amount = (double)GetValue(AmountProperty);
        var color = (Brush)FindResource(state switch
        {
            Indicator.Idle => "Teal",
            Indicator.Warning => "Gold",
            Indicator.Critical => "Hot",
            _ => "Sub"
        });
        var bg = (Brush)FindResource("Background");
        var stroke = new Pen(color, 2);
        if (Frame.Probability is double probability)
        {
            DrawRisk(dc, color, bg, probability, f);
            return;
        }
        if (state is Indicator.Warming or Indicator.Unavailable or Indicator.Interrupted)
        {
            string caption = state == Indicator.Interrupted ? "数据中断" :
                pending ?? (state == Indicator.Warming ? "积累历史" : "等待有效画面");
            var label = Label(caption, 13, color);
            double width = Math.Min(214, Math.Max(110, label.Width + 40));
            dc.DrawRoundedRectangle(bg, new Pen(color, 1.25), new Rect(-24, 13, width + 24, 38), 19, 19);
            dc.DrawEllipse(color, null, new Point(12, 31), 3, 3);
            dc.DrawText(label, new Point(23, 31 - label.Height / 2));
            if (state == Indicator.Warming)
            {
                var track = new Rect(12, 44, width - 26, 2);
                dc.DrawRectangle((Brush)FindResource("Line"), null, track);
                track.Width *= Math.Clamp(amount, 0, 1);
                dc.DrawRectangle(color, null, track);
            }
            return;
        }
        // Old A1 recordings have a relative gauge only.
        if (f > 0)
        {
            dc.PushTransform(new TranslateTransform(-215 * (1 - f), 0));
            dc.DrawRoundedRectangle(bg, new Pen(color, 1.5), new Rect(-30, 5, 243, 54), 26, 26);
            var text = new FormattedText(state switch
            {
                Indicator.Critical => "GANK  高危",
                _ => "GANK  预警"
            }, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
              new Typeface((FontFamily)FindResource("Ui"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
              16, color, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(text, new Point(53, 12));
            var mode = new FormattedText(IsLive ? "实时" : "回放", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface((FontFamily)FindResource("Ui"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                13, (Brush)FindResource("Sub"), VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(mode, new Point(163, 15));
            for (int i = 0; i < 12; i++)
                dc.DrawRoundedRectangle(i < Math.Ceiling(amount * 12) ? color : (Brush)FindResource("Line"),
                    null, new Rect(53 + i * 11.5, 39, 9, 6), 1.5, 1.5);
            dc.Pop();
        }
        double x = 2 + 23 * f;
        dc.DrawEllipse(bg, stroke, new Point(x, 32), 23, 23);
        if (Frame.Expanded)
        {
            dc.DrawLine(new Pen(color, 3.5), new Point(x, 19), new Point(x, 35));
            dc.DrawEllipse(color, null, new Point(x, 42), 2.4, 2.4);
        }
        else
        {
            dc.DrawEllipse(null, stroke, new Point(x, 32), 12, 12);
            dc.DrawEllipse(color, null, new Point(x, 32), 5, 5);
        }
    }

    private FormattedText Label(string text, double size, Brush color, bool bold = false) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface((FontFamily)FindResource("Ui"), FontStyles.Normal,
                bold ? FontWeights.Bold : FontWeights.SemiBold, FontStretches.Normal),
            size, color, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private void DrawRisk(DrawingContext dc, Brush color, Brush bg, double probability, double slide)
    {
        // Anchor the value at the same position as the alert slides out.
        double right = 118 + 96 * slide;
        dc.DrawRoundedRectangle(bg, new Pen(color, 1.5), new Rect(-25, 7, right + 25, 50), 25, 25);
        var pen = new Pen(color, 2);
        dc.DrawEllipse(null, pen, new Point(17, 32), 10, 10);
        if (Frame.Expanded)
        {
            dc.DrawLine(new Pen(color, 2.5), new Point(17, 25), new Point(17, 33));
            dc.DrawEllipse(color, null, new Point(17, 37), 1.5, 1.5);
        }
        else dc.DrawEllipse(color, null, new Point(17, 32), 4, 4);
        string mode = IsExample ? "示例" : IsLive ? "实时" : "回放";
        dc.DrawText(Label($"{mode} · 30 秒", 11, (Brush)FindResource("Sub")),
            new Point(36, 10));
        dc.DrawText(Label(Percent(probability), 20, color, true), new Point(35, 23));
        if (slide <= 0) return;
        dc.PushOpacity(slide);
        dc.PushClip(new RectangleGeometry(new Rect(110, 9, right - 115, 46)));
        dc.DrawText(Label("GANK 预警", 15, color, true), new Point(116, 14));
        for (int i = 0; i < 10; i++)
            dc.DrawRoundedRectangle(i < Math.Ceiling(probability * 10) ? color : (Brush)FindResource("Line"),
                null, new Rect(116 + i * 8, 39, 6, 5), 1, 1);
        dc.Pop();
        dc.Pop();
    }
}
