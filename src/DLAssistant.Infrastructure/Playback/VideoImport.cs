using System.Diagnostics;
using System.Text;
using DLAssistant.Core;

namespace DLAssistant.Infrastructure.Playback;

/// <summary>Run local, versioned offline tools. No shell or user supplied scripts.</summary>
public sealed class VideoImport(string root)
{
    public async Task<string> BuildAsync(string video, IProgress<string> progress,
        CancellationToken cancellationToken, int? maxSeconds = null)
    {
        var source = Path.GetFullPath(video);
        if (source.StartsWith(@"\\") || !File.Exists(source) || Path.GetExtension(source).ToLowerInvariant()
            is not (".mp4" or ".mkv" or ".avi" or ".mov"))
            throw new InvalidDataException("请选择本机已有的 MP4、MKV、AVI 或 MOV 录像。");
        string python = PythonRuntime.Resolve(root);
        ClientLayout.RequireTemplates(root);
        string reader = Path.Combine(root, "tools", "ReplayHud", "publish", "ReplayHud.exe");
        if (!File.Exists(reader) || !File.Exists(Path.Combine(root, "tools", "replay", "positions.py")))
            throw new FileNotFoundException("缺少录像识别工具，请完整解压发布包并保留 tools 目录。");
        string name = $"pov-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..28];
        string output = Path.Combine(root, "artifacts", "recordings", name);
        // 每次导入使用独立目录。逐帧读取 HUD 与图块，按帧匹配头像坐标，最后复用实时模式的 A2 评分流程。
        List<string> arguments = ["--video", source, output];
        if (maxSeconds is int limit) arguments.Add(limit.ToString());
        await Run(reader, arguments, "1/3  读取顶部栏与地图", progress, cancellationToken);
        await Run(python, ["-B", "tools/replay/positions.py", "--dir", output],
            "2/3  匹配英雄位置", progress, cancellationToken);
        await Run(python, ["-B", "-m", "dlassistant_runtime.playback", "--dir", output, "--model", "a2"],
            "3/3  ST A2 估计未来 30 秒的 Gank 概率", progress, cancellationToken);
        return Path.Combine(output, "playback.json");
    }

    private async Task Run(string exe, List<string> args, string stage, IProgress<string> progress,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        progress.Report(stage);
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string argument in args) start.ArgumentList.Add(argument);
        PythonRuntime.Configure(start, root);
        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new InvalidOperationException("无法启动本地识别工具。");
        using var registration = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { } // Process has just exited.
            catch (System.ComponentModel.Win32Exception) { }
        });
        // 同时读取标准错误和进度输出，避免任一管道写满后阻塞子进程。
        var errors = process.StandardError.ReadToEndAsync();
        while (await process.StandardOutput.ReadLineAsync() is string line)
        {
            if (line.StartsWith("Samples ") || line.StartsWith("Processed "))
            {
                string label = line.Replace("Samples ", "采样帧 ").Replace("Processed ", "已处理 ");
                progress.Report($"{stage}     {label}");
            }
        }
        await process.WaitForExitAsync();
        var error = await errors;
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
        {
            var info = error.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            string why = info.FirstOrDefault(s => s.Contains("Exception: ")) ?? info.LastOrDefault() ?? "";
            why = PythonRuntime.DescribeError(why);
            if (why.Contains("1920x1080")) why = "录像需为 1920×1080、2560×1440、1920×1200 或 2560×1600，且保持至少 5 FPS 的恒定帧率。";
            if (why.Contains("identify the POV hero")) why = "未能确认本人英雄，请检查顶部英雄栏和画面比例。";
            throw new InvalidDataException($"{stage} 失败。{why[..Math.Min(why.Length, 200)]}");
        }
    }
}
