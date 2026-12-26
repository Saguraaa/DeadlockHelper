using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using DLAssistant.Core.Sessions;
using DLAssistant.Infrastructure.Playback;

namespace DLAssistant.Infrastructure.Inference;

/// <summary>A single owner issues ordered requests, at most one in flight.</summary>
public sealed class PredictionPipe : IDisposable
{
    private const int MaxJson = 1 << 20;
    private readonly NamedPipeServerStream pipe;
    private readonly Process process;
    private readonly TaskCompletionSource<uint> interpreterPid = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string model;
    private DecisionValidator validator;
    private readonly CancellationTokenRegistration cancellation;
    private readonly byte[] length = new byte[4];
    private int lastIndex = -1;
    private bool optionalTop;
    public long TopFramesSent { get; private set; }
    private bool disposed;
    private string? error;
    public string Device { get; private set; } = "";
    public bool Running => !disposed && !process.HasExited;
    public string? LastError => Volatile.Read(ref error);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    private PredictionPipe(string root, string device, string model, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (device is not ("auto" or "cpu" or "cuda")) throw new ArgumentException("未知的推理设备。");
        this.model = model;
        validator = new(model);
        var python = PythonRuntime.Resolve(root);
        var name = $"dla-{Guid.NewGuid():N}";
        var launch = new ProcessStartInfo(python)
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8,
            RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8,
            ArgumentList = { "-B", "-u", "-m", "dlassistant_runtime.live", "--pipe", name,
                             "--device", device, "--model", RiskModels.Variant(model) }
        };
        PythonRuntime.Configure(launch, root);
        pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 65536, 65536);
        process = new Process { StartInfo = launch };
        // Windows venv launchers may forward to a child interpreter. Accept its
        // PID only from the redirected stdout of the process we just launched.
        process.OutputDataReceived += (_, e) =>
        {
            const string prefix = "DLA_PID=";
            if (e.Data == null) interpreterPid.TrySetResult(0);
            else if (e.Data.StartsWith(prefix, StringComparison.Ordinal) &&
                     uint.TryParse(e.Data.AsSpan(prefix.Length), out uint pid) && pid != 0)
                interpreterPid.TrySetResult(pid);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                Volatile.Write(ref error, PythonRuntime.DescribeError(e.Data[..Math.Min(240, e.Data.Length)]));
        };
        try
        {
            if (!process.Start()) throw new IOException("无法启动推理进程。");
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            cancellation = stop.Register(StopChild);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static async Task<PredictionPipe> StartAsync(string root, string device, string model,
        CancellationToken stop)
    {
        var session = new PredictionPipe(root, device, model, stop);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(75));
            var connected = session.pipe.WaitForConnectionAsync(deadline.Token);
            var exited = session.process.WaitForExitAsync(deadline.Token);
            if (await Task.WhenAny(connected, exited).ConfigureAwait(false) != connected)
            {
                await exited.ConfigureAwait(false);
                throw new IOException($"推理进程提前退出。{session.LastError}");
            }
            await connected.ConfigureAwait(false);
            if (!GetNamedPipeClientProcessId(session.pipe.SafePipeHandle, out uint pid) || pid == 0 ||
                (pid != session.process.Id && pid != await session.interpreterPid.Task.WaitAsync(deadline.Token).ConfigureAwait(false)))
                throw new InvalidDataException("管道连接与启动的推理进程不符。");
            using var doc = await session.ReadAsync(deadline.Token).ConfigureAwait(false);
            var message = doc.RootElement;
            if (message.GetProperty("type").GetString() != "ready" ||
                message.GetProperty("version").GetInt32() != 1 ||
                message.GetProperty("model").GetString() != model ||
                message.GetProperty("device").GetString() is not ("cpu" or "cuda"))
                throw new InvalidDataException("实时协议、模型或设备不匹配。");
            session.Device = message.GetProperty("device").GetString()!;
            session.optionalTop = message.TryGetProperty("optional_top", out var cap) && cap.ValueKind == JsonValueKind.True;
            if (device != "auto" && device != session.Device)
                throw new InvalidDataException("服务未使用所选设备。");
            deadline.Cancel();
            return session;
        }
        catch (Exception ex)
        {
            session.Dispose();
            stop.ThrowIfCancellationRequested();
            if (ex is OperationCanceledException) throw new TimeoutException("加载模型超时。", ex);
            throw new IOException($"推理服务未就绪。{session.LastError ?? ex.Message}", ex);
        }
    }

    public async Task<Decision?> SendAsync<T>(int index, T hud, byte[] minimap, byte[] top, CancellationToken token,
        bool requireTop = true)
    {
        if (index <= lastIndex || minimap.Length != 405 * 405 * 3 || top.Length != 1440 * 135 * 3)
            throw new ArgumentException("观测序号或区域尺寸不正确。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        var ct = deadline.Token;
        // 请求先写带长度的 JSON，再按固定尺寸写小地图和可选顶栏。只有双方都支持省略顶栏时才能少传一块像素。
        bool includeTop = requireTop || !optionalTop;
        await WriteAsync(new { type = includeTop ? "frame" : "frame_no_top", index, hud }, ct).ConfigureAwait(false);
        await pipe.WriteAsync(minimap.AsMemory(), ct).ConfigureAwait(false);
        if (includeTop)
        {
            await pipe.WriteAsync(top.AsMemory(), ct).ConfigureAwait(false);
            TopFramesSent++;
        }
        using var response = await ReadAsync(ct).ConfigureAwait(false);
        var result = response.RootElement;
        if (result.GetProperty("type").GetString() != "result" || result.GetProperty("index").GetInt32() != index)
            throw new InvalidDataException("回复不属于当前帧。");
        var tick = result.GetProperty("tick").Deserialize<Decision>(ReplayFiles.Json);
        // 采集与响应逐帧配对，但只有整秒帧包含评分状态。帧号与秒数必须同时匹配，以免展示过期结果。
        if (index % 5 == 0 ? tick?.Second != index/5 : tick != null)
            throw new InvalidDataException("决策时间和采样帧不一致。");
        if (tick != null) validator.Accept(tick, index/5);
        lastIndex = index;
        return tick;
    }

    public async Task ResetAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        await WriteAsync(new { type = "reset" }, deadline.Token).ConfigureAwait(false);
        using var doc = await ReadAsync(deadline.Token).ConfigureAwait(false);
        if (doc.RootElement.GetProperty("type").GetString() != "reset")
            throw new InvalidDataException("推理服务重置失败。");
        lastIndex = -1;
        validator = new(model);
    }

    private async Task WriteAsync<T>(T value, CancellationToken token)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(value, ReplayFiles.Json);
        if (json.Length > MaxJson) throw new InvalidDataException("消息过大。");
        BinaryPrimitives.WriteInt32LittleEndian(length, json.Length);
        await pipe.WriteAsync(length.AsMemory(), token).ConfigureAwait(false);
        await pipe.WriteAsync(json.AsMemory(), token).ConfigureAwait(false);
    }

    private async Task<JsonDocument> ReadAsync(CancellationToken token)
    {
        await pipe.ReadExactlyAsync(length, token).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadInt32LittleEndian(length);
        if (size is <= 0 or > MaxJson) throw new InvalidDataException("推理服务的消息长度无效。");
        byte[] json = new byte[size];
        await pipe.ReadExactlyAsync(json, token).ConfigureAwait(false);
        return JsonDocument.Parse(json);
    }

    private void StopChild()
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        cancellation.Dispose();
        pipe.Dispose();
        try
        {
            if (!process.WaitForExit(700)) StopChild();
        }
        catch (InvalidOperationException) { }
        process.Dispose();
    }
}
