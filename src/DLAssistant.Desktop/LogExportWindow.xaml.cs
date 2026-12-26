using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DLAssistant.Live.Diagnostics;
using Microsoft.Win32;

namespace DLAssistant.Desktop;

public partial class LogExportWindow : Window
{
    private sealed record Session(string Path, string Title, string Description);
    private readonly DiagnosticLog? current;
    private LogArchive? snapshot;
    private int request;

    public LogExportWindow(DiagnosticLog? current)
    {
        this.current = current;
        InitializeComponent();
        Loaded += RefreshLogs;
    }

    private Session[] ListLogs()
    {
        var directory = new DirectoryInfo(current == null
            ? DiagnosticLog.DirectoryFor(App.Root) : Path.GetDirectoryName(current.FilePath)!);
        if (!directory.Exists) return [];
        return directory.EnumerateFiles("live-*.jsonl")
            .Where(f => !f.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .OrderByDescending(f => f.CreationTimeUtc)
            .Select(f =>
            {
                bool active = f.FullName == current?.FilePath && !current.Completion.IsCompleted;
                var started = f.Name.Length >= 20 && DateTime.TryParseExact(f.Name.Substring(5, 15),
                    "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp)
                    ? stamp : f.CreationTime;
                return new Session(f.FullName, started.ToString("yyyy-MM-dd  HH:mm:ss"),
                    active ? "记录中" : $"{Math.Ceiling(f.Length / 1024d):N0} KB");
            }).ToArray();
    }

    private async void RefreshLogs(object sender, RoutedEventArgs args)
    {
        int id = ++request;
        Save.IsEnabled = false;
        var selected = Sessions.SelectedItem as Session;
        try
        {
            if (current != null) await current.FlushAsync().WaitAsync(TimeSpan.FromSeconds(3));
            var logs = await Task.Run(ListLogs);
            if (id != request) return;
            Sessions.ItemsSource = logs;
            Note.Text = current?.Error ?? "导出内容包括诊断摘要、逐秒 CSV 与事件日志。";
            if (logs.Length == 0)
                Report.Text = "还没有实时日志。启动实时助手后会自动记录，下次打开这里即可查看。";
            else Sessions.SelectedItem = logs.FirstOrDefault(s => s.Path == selected?.Path) ?? logs[0];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            if (id == request) Report.Text = "暂时无法读取日志目录，请稍后刷新。";
        }
    }

    private async void SelectLog(object sender, SelectionChangedEventArgs args)
    {
        int id = ++request;
        Save.IsEnabled = false;
        snapshot = null;
        if (Sessions.SelectedItem is not Session selected) return;
        Note.Text = current?.Error ?? "导出当前预览，包含诊断摘要、逐秒 CSV 与事件日志。";
        Report.Text = "读取诊断记录…";
        try
        {
            var data = await Task.Run(() => LogArchive.Read(selected.Path));
            if (id != request) return;
            snapshot = data;
            Report.Text = data.Report;
            Scroller.ScrollToTop();
            Save.IsEnabled = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (id == request) Report.Text = "无法读取这份日志，请刷新或选择其他记录。";
        }
    }

    private async void SaveZip(object sender, RoutedEventArgs args)
    {
        if (snapshot is not { } data || Sessions.SelectedItem is not Session selected) return;
        var dialog = new SaveFileDialog
        {
            Title = "保存诊断日志", Filter = "诊断日志包 (*.zip)|*.zip", AddExtension = true,
            DefaultExt = ".zip", OverwritePrompt = true,
            FileName = "DLAssistant-" + string.Join("-", Path.GetFileNameWithoutExtension(selected.Path)
                .Split('-').Take(3)) + ".zip"
        };
        if (dialog.ShowDialog(this) != true) return;
        int id = request;
        Save.IsEnabled = false;
        Note.Text = "正在保存…";
        string destination = dialog.FileName;
        try
        {
            await Task.Run(() => data.Save(destination));
            if (id == request) Note.Text = "已保存  " + destination;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (id == request) Note.Text = "保存失败，请检查文件是否被占用，并选择可写入的 ZIP 路径。";
        }
        finally { if (id == request) Save.IsEnabled = true; }
    }
}
