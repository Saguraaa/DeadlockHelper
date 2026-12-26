using DLAssistant.Core.Counters;

namespace DLAssistant.Core;

/// <summary>The desktop app and the nested ReplayHud tool share one portable data directory.</summary>
public static class ClientLayout
{
    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        // Resolve from the executable, including when a shortcut uses a different working directory.
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "contracts", "vision-runtime.json")))
                return dir.FullName;
        return Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    }

    public static void RequireTemplates(string root)
    {
        string directory = Path.Combine(root, "artifacts", "templates");
        bool Missing(string name) => !File.Exists(Path.Combine(directory, name));
        if (Missing("heroes.tsv") || Missing("templates.tsv") ||
            CounterCatalog.Heroes.Any(hero => Missing(hero.Asset + "_card.png") || Missing(hero.Asset + "_mm.png")))
            throw new FileNotFoundException("缺少英雄识别模板。请在助手目录运行 Setup.ps1，从本机游戏导入模板。");
    }
}
