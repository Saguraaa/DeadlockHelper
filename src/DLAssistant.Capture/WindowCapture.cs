using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DLAssistant.Capture;

/// <summary>Borrowed, tightly packed BGRA8. Only the HUD regions contain pixels.
/// Do not mutate or retain the buffer past the next read or disposal.</summary>
public sealed record CapturedFrame(int Width, int Height, byte[] Bgra, double AgeMs);

/// <summary>A single borderless window. Create, poll and dispose on one background MTA thread.</summary>
public sealed class WindowCapture : IDisposable
{
    private readonly NativeHandle handle;
    private readonly int width, height;
    private readonly byte[] pixels;
    private readonly object gate = new();

    public WindowCapture(nint hwnd)
    {
        if (hwnd == 0) throw new ArgumentException("需要指定目标窗口。", nameof(hwnd));
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("窗口采集需要 Windows x64。");
        int result = Open(hwnd, out handle, out width, out height);
        if (result < 0) throw Failure(result);
        pixels = new byte[checked(width * height * 4)];
    }

    public bool TryRead(out CapturedFrame frame)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            int result = Read(handle, pixels, pixels.Length, out double age);
            if (result < 0) throw Failure(result);
            if (result != 0)
            {
                frame = null!;
                return false;
            }
            frame = new CapturedFrame(width, height, pixels, age);
            return true;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            handle.Dispose();
            Array.Clear(pixels);
        }
    }

    private static InvalidOperationException Failure(int code) => new(code switch
    {
        unchecked((int)0x80070018) => "窗口尺寸不匹配或已改变。请使用无边框 1920×1080、1920×1200、2560×1440 或 2560×1600。",
        unchecked((int)0x80070578) => "目标窗口已关闭或已更换。",
        unchecked((int)0x80070005) => "Windows 拒绝了窗口采集。",
        unchecked((int)0x80070032) => "此系统不支持 Windows Graphics Capture。",
        _ => $"窗口采集失败（0x{code:X8}）。"
    });

    private sealed class NativeHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public NativeHandle() : base(true) { }
        protected override bool ReleaseHandle()
        {
            WindowCapture.Close(handle);
            return true;
        }
    }

    private const string Library = "DLAssistant.Capture.Native.dll";
    [DllImport(Library, EntryPoint = "DlaOpen", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    private static extern int Open(nint hwnd, out NativeHandle handle, out int width, out int height);
    [DllImport(Library, EntryPoint = "DlaRead", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    private static extern int Read(NativeHandle handle, [In, Out] byte[] pixels, int length, out double age);
    [DllImport(Library, EntryPoint = "DlaClose", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    private static extern void Close(nint handle);
}
