using System.Diagnostics;

namespace DLAssistant.Infrastructure;

/// <summary>Shared interpreter selection and child environment for live inference and video imports.</summary>
public static class PythonRuntime
{
    public static string Resolve(string root)
    {
        string? configured = Environment.GetEnvironmentVariable("DLASSISTANT_PYTHON")?.Trim().Trim('"');
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (Path.IsPathFullyQualified(configured) && File.Exists(configured)) return configured;
            throw new FileNotFoundException("请将 DLASSISTANT_PYTHON 设为已有 python.exe 的完整路径，或清除此变量并运行 Setup.ps1。");
        }

        string local = Path.Combine(root, ".venv", "Scripts", "python.exe");
        if (File.Exists(local)) return local;

        // Avoid the current directory and the Store installer alias on a new Windows installation.
        string path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string directory = entry.Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            string candidate = Path.Combine(directory, "python.exe");
            if (File.Exists(candidate) && !candidate.EndsWith(@"\WindowsApps\python.exe", StringComparison.OrdinalIgnoreCase))
                return candidate;
        }
        throw new FileNotFoundException("找不到 Python。请运行 Setup.ps1，或将 DLASSISTANT_PYTHON 设为 python.exe 的完整路径。");
    }

    internal static void Configure(ProcessStartInfo start, string root)
    {
        var env = start.Environment;
        env["PYTHONPATH"] = Path.Combine(root, "runtime", "src");
        env["PYTHONUTF8"] = "1";
        env["OMP_NUM_THREADS"] = "3";
        env["TORCH_HOME"] = Path.Combine(root, "artifacts", "research", "torch");
        env["CUDA_CACHE_PATH"] = Directory.CreateDirectory(Path.Combine(root, "artifacts", "research", "cuda")).FullName;
        env["TEMP"] = env["TMP"] = Directory.CreateDirectory(Path.Combine(root, "artifacts", "tmp")).FullName;
    }

    internal static string DescribeError(string message) =>
        message.Contains("ModuleNotFoundError", StringComparison.Ordinal)
            ? "Python 环境缺少依赖，请在助手目录运行 Setup.ps1。" + message
            : message;
}
