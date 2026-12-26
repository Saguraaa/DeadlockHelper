using OpenCvSharp;

namespace DLAssistant.Vision;

/// <summary>Per-session workspace for the two rectangles copied by WindowCapture.cpp.</summary>
internal sealed class CapturedHudPixels : IDisposable
{
    // The rest of the frame stays black for the lifetime of this workspace. Keep the
    // original coordinate system, including the scoreboard and map sampling margins.
    public Mat Frame { get; } = new(1080, 1920, MatType.CV_8UC3, Scalar.Black);
    private readonly Mat header, corner, headerScaled = new(), cornerScaled = new();
    private readonly Mat mapSource, topSource, mapDestination, topDestination;
    public byte[] Minimap { get; }
    public byte[] Top { get; }

    public CapturedHudPixels(Rect mapArea, Rect topArea)
    {
        header = new Mat(Frame, Header(Frame));
        corner = new Mat(Frame, Corner(Frame));
        mapSource = new Mat(Frame, mapArea);
        topSource = new Mat(Frame, topArea);
        Minimap = GC.AllocateArray<byte>(mapArea.Width * mapArea.Height * 3, pinned: true);
        Top = GC.AllocateArray<byte>(topArea.Width * topArea.Height * 3, pinned: true);
        mapDestination = Mat.FromPixelData(mapArea.Height, mapArea.Width, MatType.CV_8UC3, Minimap);
        topDestination = Mat.FromPixelData(topArea.Height, topArea.Width, MatType.CV_8UC3, Top);
    }

    private static Rect Header(Mat m) => new(0, 0, m.Width, m.Height / 4);
    private static Rect Corner(Mat m) => new(m.Width * 3 / 4, m.Height * 7 / 12, m.Width / 4, m.Height * 5 / 12);

    public void Update(Mat input, HudLayout layout)
    {
        Draw(input, layout, header, corner, headerScaled, cornerScaled);
        mapSource.CopyTo(mapDestination);
        topSource.CopyTo(topDestination);
    }

    public static void NormalizeTall(Mat input, HudLayout layout, Mat output, Mat scratch)
    {
        output.Create(1080, 1920, MatType.CV_8UC3);
        output.SetTo(Scalar.Black);
        using var top = new Mat(output, Header(output));
        using var map = new Mat(output, Corner(output));
        Draw(input, layout, top, map, scratch, scratch);
    }

    private static void Draw(Mat input, HudLayout layout, Mat top, Mat map, Mat topScratch, Mat mapScratch)
    {
        if (layout.HeaderWidth == top.Width)
            ConvertRegion(input, layout.Header, top, topScratch);
        else
        {
            // Height-relative HUDs crop the two far edges of the virtual top
            // strip. Never reuse the margins of a previous width-relative one.
            top.SetTo(Scalar.Black);
            int offset = (top.Width - layout.HeaderWidth) / 2;
            using var center = top.ColRange(offset, offset + layout.HeaderWidth);
            ConvertRegion(input, layout.Header, center, topScratch);
        }
        ConvertRegion(input, layout.Corner, map, mapScratch);
    }

    private static void ConvertRegion(Mat input, Rect area, Mat output, Mat scratch)
    {
        using var region = new Mat(input, area);
        if (input.Type() == MatType.CV_8UC3)
        {
            if (region.Size() == output.Size()) region.CopyTo(output);
            else Cv2.Resize(region, output, output.Size(), interpolation: InterpolationFlags.Area);
            return;
        }
        if (region.Size() == output.Size())
        {
            Cv2.CvtColor(region, output, ColorConversionCodes.BGRA2BGR);
            return;
        }
        Cv2.Resize(region, scratch, output.Size(), interpolation: InterpolationFlags.Area);
        Cv2.CvtColor(scratch, output, ColorConversionCodes.BGRA2BGR);
    }

    public void Dispose()
    {
        mapDestination.Dispose();
        topDestination.Dispose();
        Array.Clear(Minimap);
        Array.Clear(Top);
        mapSource.Dispose();
        topSource.Dispose();
        header.Dispose();
        corner.Dispose();
        headerScaled.Dispose();
        cornerScaled.Dispose();
        Frame.Dispose();
    }
}
