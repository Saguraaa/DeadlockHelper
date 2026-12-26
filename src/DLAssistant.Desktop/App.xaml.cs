using System.Windows;
using DLAssistant.Core;

namespace DLAssistant.Desktop;

public partial class App : Application
{
    public static string Root => ClientLayout.Root;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var window = new MainWindow();
        MainWindow = window;
        if (e.Args.Length == 0) window.ShowLive();
        else window.Open(e.Args[0]);
        window.Show();
    }
}
