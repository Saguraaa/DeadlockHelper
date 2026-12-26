using OpenCvSharp;
using DLAssistant.Core;

namespace DLAssistant.Vision;

/// <summary>Canonical 1080p reading and two packed BGR24 crops. The reader method defines lifetime.</summary>
public sealed record LiveObservation(Reading Hud, byte[] Minimap, byte[] Top)
{
    // recover.resolve may restore a missing map using visible diamonds. Do not gate on Map.map_valid.
    public static bool RequiresTop(Reading hud)
    {
        if (!hud.Hud && (!hud.Header || hud.Shop)) return false;
        foreach (var player in hud.Players.AsSpan(6))
            if (player is { HeroId: not null, Alive: true, Bar: null }) return true;
        return false;
    }
}

/// <summary>Shared desktop reading for one match in the canonical 1080p coordinate system.</summary>
public sealed class ClientHud(string templates) : IDisposable
{
    private readonly FrameReader reader = new(templates);
    private readonly AlternatePortraits expressions = new(templates);
    internal RosterReader Roster => reader.Roster;

    public Reading Read(Mat frame, double time, int index)
    {
        var hud = NativeLifeReview.Apply(reader.Read(frame, time, index), frame);
        expressions.Observe(frame, hud, reader.Roster);
        return hud;
    }

    public void Dispose() => reader.Dispose();
}

/// <summary>One sequential BGRA capture stream per match. Dispose and replace on reset.</summary>
public sealed class LiveHud(string templates, ScreenRatio ratio = ScreenRatio.Auto) : IDisposable
{
    private static readonly Size Canonical = new(1920, 1080);
    private static readonly Rect MapArea = new(1496, 645, 405, 405);
    private static readonly Rect TopArea = new(240, 0, 1440, 135);
    private readonly ClientHud reader = new(templates);
    private readonly Mat normalized = new();
    private readonly Mat resized = new();
    private CapturedHudPixels? captured;
    private int previousIndex = -1;
    private bool disposed;

    public ScreenRatio AppliedRatio { get; private set; }
    public int SyncRoster(MatchRoster cache, Reading hud, uint pid, TimeSpan now) =>
        hud.Header && !hud.Shop && !hud.Spectating && hud.ClockSource == "ocr"
            ? cache.Observe(reader.Roster.Slots, hud.SelfSlot, hud.Map.observer_team, hud.ClockS, pid, now)
            : 0;
    public static bool Supports(int width, int height) => ScreenRatios.Supports(width, height);

    /// <summary>Canonical 1080p BGR HUD. Native 16:10 normalizes the two HUD regions only.</summary>
    public static void Normalize(Mat input, Mat normalized, ScreenRatio ratio = ScreenRatio.Auto)
    {
        using var scratch = new Mat();
        Normalize(input, normalized, scratch, ratio);
    }

    private static ScreenRatio Normalize(Mat input, Mat output, Mat scratch, ScreenRatio requested)
    {
        if (input.Empty() || !Supports(input.Width, input.Height) ||
            (input.Type() != MatType.CV_8UC3 && input.Type() != MatType.CV_8UC4))
            throw new ArgumentException("Expected a supported 16:9 or 16:10 BGR24/BGRA32 frame.", nameof(input));
        if (ReferenceEquals(input, output))
            throw new ArgumentException("Normalization requires a separate output Mat.", nameof(output));

        var layout = HudLayout.Measure(input, requested);
        if (input.Width * 10 == input.Height * 16)
        {
            CapturedHudPixels.NormalizeTall(input, layout, output, scratch);
            return layout.Ratio;
        }
        bool resize = input.Size() != Canonical;
        if (input.Type() == MatType.CV_8UC3)
        {
            if (resize) Cv2.Resize(input, output, Canonical, interpolation: InterpolationFlags.Area);
            else input.CopyTo(output);
            return layout.Ratio;
        }

        if (resize) Cv2.Resize(input, scratch, Canonical, interpolation: InterpolationFlags.Area);
        Cv2.CvtColor(resize ? scratch : input, output, ColorConversionCodes.BGRA2BGR);
        return layout.Ratio;
    }

    /// <summary>Read an entire image. Both crops are independently owned by the caller.</summary>
    public LiveObservation Read(byte[] bgra, int width, int height, int index)
    {
        using (var input = Input(bgra, width, height, index))
            AppliedRatio = Normalize(input, normalized, resized, ratio);
        var hud = reader.Read(normalized, index / 5d, index);
        previousIndex = index;
        return new(hud, Crop(MapArea), Crop(TopArea));
    }

    /// <summary>
    /// WGC only. The sender must finish with both borrowed arrays before the next capture read.
    /// The index denotes a scheduled 5 Hz slot, including gaps.
    /// </summary>
    public LiveObservation ReadCaptured(byte[] bgra, int width, int height, int index)
    {
        using (var input = Input(bgra, width, height, index))
        {
            captured ??= new CapturedHudPixels(MapArea, TopArea);
            var layout = HudLayout.Measure(input, ratio);
            captured.Update(input, layout);
            AppliedRatio = layout.Ratio;
        }
        var hud = reader.Read(captured.Frame, index / 5d, index);
        previousIndex = index;
        return new(hud, captured.Minimap, captured.Top);
    }

    private Mat Input(byte[] bgra, int width, int height, int index)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(bgra);
        if (index <= previousIndex)
            throw new ArgumentOutOfRangeException(nameof(index), "Capture indices must increase.");
        if (!Supports(width, height) || bgra.Length != width * height * 4)
            throw new ArgumentException("Expected a supported packed 16:9 or 16:10 BGRA32 buffer.", nameof(bgra));
        return Mat.FromPixelData(height, width, MatType.CV_8UC4, bgra);
    }

    private byte[] Crop(Rect area)
    {
        var bytes = GC.AllocateUninitializedArray<byte>(area.Width * area.Height * 3);
        using var roi = new Mat(normalized, area);
        using var output = Mat.FromPixelData(area.Height, area.Width, MatType.CV_8UC3, bytes);
        roi.CopyTo(output);
        return bytes;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        captured?.Dispose();
        reader.Dispose();
        normalized.Dispose();
        resized.Dispose();
    }
}
