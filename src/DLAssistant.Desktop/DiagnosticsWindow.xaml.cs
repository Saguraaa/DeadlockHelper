using System.Windows;
using DLAssistant.Core.Counters;
using DLAssistant.Desktop.ViewModels;

namespace DLAssistant.Desktop;

public partial class DiagnosticsWindow : Window
{
    private static readonly Dictionary<int, string> Heroes =
        CounterCatalog.Heroes.ToDictionary(hero => hero.Id, hero => hero.Name);

    public DiagnosticsWindow() => InitializeComponent();

    public void Refresh(PlaybackViewModel model)
    {
        var tick = model.Current;
        Slots.ItemsSource = tick.Players.Select((p,i) => new
        {
            Side = i == tick.SelfSlot ? "本人" : i < 6 ? "队友" : "敌方",
            Color = FindResource(i < 6 ? "Teal" : "Hot"),
            Hero = p.Id is int hero ? Heroes.GetValueOrDefault(hero, $"#{hero}") : "—",
            Life = p.Alive == false ? "阵亡" : p.Alive == null ? "未知" : i < 6 ? "存活" :
                   p.Visible == true ? "可见" : p.Visible == false ? "不可见" : "视野未知",
            Health = p.Health?.ToString("P0") ?? "—",
            Souls = p.Souls ?? "—",
            Point = p.X.HasValue ? $"{p.X:F0}, {p.Y:F0}" : "—"
        }).ToList();
    }
}
