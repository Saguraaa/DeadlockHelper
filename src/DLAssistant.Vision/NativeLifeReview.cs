using OpenCvSharp;

namespace DLAssistant.Vision;

/// <summary>
/// Optional native-resolution check of the red respawn glyph. Operates on the
/// current public header only. A restored slot still needs a fresh map detection.
/// </summary>
public static class NativeLifeReview
{
    private const int Width = 52, Height = 36;

    public static Reading Apply(Reading input, Mat frame)
    {
        if (frame.Width != 1920 || frame.Height != 1080 || frame.Type() != MatType.CV_8UC3)
            throw new ArgumentException("Expected a 1920x1080 BGR frame.");
        if (!input.Header || input.Shop) return input;
        using var top = frame.RowRange(0, 135);
        using var scaled = new Mat();
        Cv2.Resize(top, scaled, new Size(854, 60), interpolation: InterpolationFlags.Area);
        int dy = TopStrip.Shift(scaled);
        int shift = dy == 0 ? 0 : 9;
        PlayerReading[]? revised = null;
        for (int i = 0; i < input.Players.Length; i++)
        {
            var prior = input.Players[i];
            int x = (i < 6 ? 372 : 1104) + 88 * (i % 6);
            bool glyph = HasCountdown(frame, x, shift, out int strong);
            // A disconnect badge can cover the top half of a countdown and
            // colour an otherwise grey face. Never restore life from that badge.
            bool covered = HasBadge(frame, x, shift);
            if ((glyph || (covered && PartialCountdown(frame, x, shift))) && prior.Alive != false)
            {
                revised ??= (PlayerReading[])input.Players.Clone();
                revised[i] = prior with
                {
                    Alive = false, RespawnSeconds = null, Bar = false, Visible = i < 6 ? null : false,
                    AlliedHealth = null, SoulsText = null, Marker = null, ObserverXy = null, WorldXy = null
                };
            }
            else if (!covered && !glyph && prior.Alive == false && prior.RespawnSeconds is null
                     && strong < 80 && ColoredFace(frame, x, shift))
            {
                // The previous 'false' bar was synthesized from the death flag.
                // Re-read actual pixels. Do not infer visibility from the face.
                bool? bar = i < 6 ? null : NativeHud.Bar(frame, i, dy);
                revised ??= (PlayerReading[])input.Players.Clone();
                revised[i] = prior with
                {
                    Alive = true, Bar = bar, Visible = bar, Marker = null, ObserverXy = null, WorldXy = null
                };
            }
        }
        return revised is null ? input : input with { Players = revised };
    }

    private static bool HasBadge(Mat frame, int cx, int shift)
    {
        int yellow = 0;
        for (int y = shift + 40; y < shift + 60; y += 2)
        for (int x = cx - 32; x < cx + 32; x += 2)
        {
            var p = frame.At<Vec3b>(y, x);
            if (p.Item2 > 200 && p.Item1 > 148 && p.Item0 < 75) yellow++;
        }
        return yellow > 180;
    }

    private static bool PartialCountdown(Mat frame, int cx, int shift)
    {
        int chroma = 0, red = 0;
        for (int y = shift + 16; y < shift + 34; y++)
        for (int x = cx - 12; x < cx + 12; x++)
        {
            var p = frame.At<Vec3b>(y, x);
            chroma += Math.Max(p.Item0, Math.Max(p.Item1, p.Item2)) -
                      Math.Min(p.Item0, Math.Min(p.Item1, p.Item2));
        }
        for (int y = shift + 60; y < shift + 73; y++)
        for (int x = cx - 18; x < cx + 18; x++)
        {
            var p = frame.At<Vec3b>(y, x);
            if (p.Item2 - Math.Max(p.Item0, p.Item1) > 170) red++;
        }
        return chroma < 18 * 24 * 12 && red >= 40;
    }

    private static bool ColoredFace(Mat frame, int cx, int shift)
    {
        int total = 0;
        for (int y = shift + 19; y < shift + 43; y++)
        for (int x = cx - 12; x < cx + 12; x++)
        {
            var p = frame.At<Vec3b>(y, x);
            total += Math.Max(p.Item0, Math.Max(p.Item1, p.Item2)) -
                     Math.Min(p.Item0, Math.Min(p.Item1, p.Item2));
        }
        return total > 24 * 24 * 24;
    }

    private static bool HasCountdown(Mat frame, int cx, int shift, out int strong)
    {
        // Separate connected red strokes from red skin or clothes. Test the
        // black outline two to three pixels from each candidate component.
        using var patch = new Mat(frame, new Rect(cx - Width / 2, shift + 42, Width, Height));
        patch.GetArray(out Vec3b[] colors);
        Span<byte> red = stackalloc byte[Width * Height];
        strong = 0;
        for (int k = 0; k < colors.Length; k++)
        {
            var p = colors[k];
            int d = p.Item2 - Math.Max(p.Item0, p.Item1);
            // Native clients may draw the countdown in orange. The same
            // component size, placement and dark outline checks still apply.
            bool orange = p.Item2 >= 230 && p.Item1 is >= 50 and <= 105 && p.Item0 <= 35 && d >= 145;
            red[k] = d > 190 || orange ? (byte)2 : d > 140 ? (byte)1 : (byte)0;
            if (red[k] == 2) strong++;
        }
        if (strong < 50) return false;

        Span<int> queue = stackalloc int[Width * Height];
        Span<byte> rim = stackalloc byte[Width * Height];
        for (int start = 0; start < red.Length; start++)
        {
            if (red[start] == 0) continue;
            int minX = Width, minY = Height, maxX = 0, maxY = 0;
            int n = 1, saturated = red[start] == 2 ? 1 : 0;
            queue[0] = start;
            red[start] = 0;
            for (int head = 0; head < n; head++)
            {
                int point = queue[head], x = point % Width, y = point / Width;
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
                for (int v = Math.Max(0, y - 1); v <= Math.Min(Height - 1, y + 1); v++)
                for (int u = Math.Max(0, x - 1); u <= Math.Min(Width - 1, x + 1); u++)
                {
                    int k = v * Width + u;
                    if (red[k] == 0) continue;
                    if (red[k] == 2) saturated++;
                    red[k] = 0;
                    queue[n++] = k;
                }
            }
            int width = maxX - minX + 1, height = maxY - minY + 1;
            if (minX is < 4 or > 23 || minY is < 3 or > 14 || width is < 8 or > 39 ||
                height is < 16 or > 28 || saturated < 50) continue;
            rim.Clear();
            for (int j = 0; j < n; j++)
            {
                int x = queue[j] % Width, y = queue[j] / Width;
                for (int v = Math.Max(0, y - 3); v <= Math.Min(Height - 1, y + 3); v++)
                for (int u = Math.Max(0, x - 3); u <= Math.Min(Width - 1, x + 3); u++)
                {
                    int k = v * Width + u;
                    if (Math.Abs(u - x) <= 1 && Math.Abs(v - y) <= 1) rim[k] = 2;
                    else if (rim[k] == 0) rim[k] = 1;
                }
            }
            int dark = 0, count = 0;
            for (int k = 0; k < rim.Length; k++)
            {
                if (rim[k] != 1) continue;
                count++;
                var p = colors[k];
                if (Math.Max(p.Item0, Math.Max(p.Item1, p.Item2)) < 85) dark++;
            }
            if (count > 0 && dark * 2 >= count) return true;
        }
        return false;
    }
}
