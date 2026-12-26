using System.Windows;
using System.Windows.Media;
using DLAssistant.Core.Alerts;

namespace DLAssistant.Desktop.Controls;

public sealed class AlertTrack : FrameworkElement
{
    public static readonly DependencyProperty FramesProperty = DependencyProperty.Register(
        nameof(Frames), typeof(AlertFrame[]), typeof(AlertTrack),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public AlertFrame[]? Frames { get => (AlertFrame[]?)GetValue(FramesProperty); set => SetValue(FramesProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        if (Frames is not { Length: > 0 } frames) return;
        double step = ActualWidth / frames.Length;
        var warning = (Brush)FindResource("Gold");
        var high = (Brush)FindResource("Hot");
        for (int i = 0; i < frames.Length; i++)
        {
            if (!frames[i].Expanded) continue;
            bool critical = frames[i].State == Indicator.Critical;
            dc.DrawRectangle(critical ? high : warning, null, new Rect(i * step, critical ? 0 : 3,
                Math.Max(2, step), ActualHeight - (critical ? 0 : 3)));
        }
    }
}
