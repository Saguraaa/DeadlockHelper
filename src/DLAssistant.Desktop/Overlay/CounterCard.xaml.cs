using System.IO;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using DLAssistant.Core.Counters;

namespace DLAssistant.Desktop.Overlay;

public partial class CounterCard : UserControl
{
    // The standby preview and live overlay share immutable, in-memory icons.
    // Only names from the local catalog are used as filenames.
    private static readonly Dictionary<string, Lazy<BitmapSource?>> Icons =
        CounterCatalog.ItemNames.ToDictionary(name => name,
            name => new Lazy<BitmapSource?>(() => LoadIcon("item-icons", name + ".png")));
    private static readonly Dictionary<int, Lazy<BitmapSource?>> Heroes =
        CounterCatalog.Heroes.ToDictionary(hero => hero.Id,
            hero => new Lazy<BitmapSource?>(() => LoadIcon("templates", hero.Asset + "_card.png")));

    internal static BitmapSource? ItemIcon(string name) => Icons.GetValueOrDefault(name)?.Value;
    internal static BitmapSource? Portrait(int id) => Heroes.GetValueOrDefault(id)?.Value;

    public CounterCard() => InitializeComponent();

    public void SetAdvice(IReadOnlyList<CounterTip> tips) => Advice.ItemsSource =
        tips.Select(tip => new { tip.Item, tip.Targets, tip.Reason, Icon = ItemIcon(tip.Item) }).ToArray();

    private static BitmapSource? LoadIcon(string folder, string filename)
    {
        try
        {
            using var stream = File.OpenRead(Path.Combine(App.Root, "artifacts", folder, filename));
            var bitmap = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
                                      or FormatException or System.Runtime.InteropServices.COMException)
        {
            // An absent or damaged local cache must not interrupt a warning.
            return null;
        }
    }
}
