using DLAssistant.Core;
using OpenCvSharp;

namespace DLAssistant.Vision;

/// <summary>Measure HUD anchors only inside the two regions supplied by WindowCapture.</summary>
internal readonly record struct HudLayout(ScreenRatio Ratio, Rect Header, Rect Corner, int HeaderWidth)
{
    public static HudLayout Measure(Mat input, ScreenRatio requested)
    {
        int w = input.Width, h = input.Height;
        ScreenRatios.Validate(w, h, requested);
        int wideHeight = w * 9 / 16;
        int inset = (h - wideHeight) / 2;
        bool wide = inset == 0 || requested == ScreenRatio.Ratio16x9 ||
                    (requested == ScreenRatio.Auto && HasBars(input, inset));
        if (wide)
            return new(ScreenRatio.Ratio16x9, new(0, inset, w, wideHeight / 4),
                new(w * 3 / 4, inset + wideHeight * 7 / 12, w / 4, wideHeight * 5 / 12), 1920);

        // A 16:10 client has extra vertical space. A HUD element can be sized
        // relative to width or height, independently of its anchoring edge.
        // Prefer width when neither hypothesis has reliable visual evidence.
        double byWidth = w / 1920d, byHeight = h / 1080d;
        int headerDelta = HeaderScore(input, byHeight) - HeaderScore(input, byWidth);
        int mapDelta = MapScore(input, byHeight) - MapScore(input, byWidth);
        bool tallHeader = headerDelta > 12 || (Math.Abs(headerDelta) <= 12 && mapDelta > 50);
        bool tallMap = mapDelta > 30 || (Math.Abs(mapDelta) <= 30 && headerDelta > 24);
        double scale = tallMap ? byHeight : byWidth;
        int cw = (int)Math.Round(480 * scale), ch = (int)Math.Round(450 * scale);
        return new(ScreenRatio.Ratio16x10, new(0, 0, w, (tallHeader ? h : wideHeight) / 4),
            new(w - cw, h - ch, cw, ch), tallHeader ? 1728 : 1920);
    }

    private static bool HasBars(Mat m, int inset)
    {
        // Check both margins and the first rows inside them. A dark or blank
        // capture by itself is not evidence of a centered 16:9 viewport.
        int lit = 0, content = 0;
        for (int i = 0; i < 48; i++)
        {
            int x = m.Width * (8 + i) / 64;
            int u = m.Width * (144 + i) / 192;
            for (int j = 0; j < 3; j++)
            {
                int depth = j == 2 ? inset - 5 : inset * (j + 1) / 4;
                if (Bright(Pixel(m, x, depth))) lit++;
                if (Bright(Pixel(m, u, m.Height - 1 - depth))) lit++;
            }
            if (Bright(Pixel(m, x, inset + 12))) content++;
            if (Bright(Pixel(m, u, m.Height - inset - 13))) content++;
        }
        return lit <= 4 && content >= 10;

        static bool Bright(Vec3b p) => p.Item0 > 24 || p.Item1 > 24 || p.Item2 > 24;
    }

    // Match the orange/blue backgrounds of the twelve soul totals. Use both
    // sides of each number so the digits and portrait highlights weigh less.
    private static int HeaderScore(Mat input, double scale)
    {
        int leftOrange = 0, rightBlue = 0, leftBlue = 0, rightOrange = 0;
        for (int slot = 0; slot < 12; slot++)
        {
            double center = (RosterReader.Center(slot) + .5) * 1920 / 854 - 960;
            for (int dx = -16; dx <= 16; dx += 8)
            for (int y = 98; y < 120; y += 5)
            {
                var p = Pixel(input, (int)(input.Width * .5 + (center + dx) * scale), (int)(y * scale));
                if (slot < 6)
                {
                    if (Orange(p)) leftOrange++;
                    if (Blue(p)) leftBlue++;
                }
                else
                {
                    if (Orange(p)) rightOrange++;
                    if (Blue(p)) rightBlue++;
                }
            }
        }
        // The opening cinematic can be tinted orange and has no individual
        // soul totals yet. Check both ends of the central team bars as well.
        int amber = 0, sapphire = 0;
        for (int dx = 40; dx <= 100; dx += 4)
        for (int y = 47; y <= 77; y += 30)
        {
            int x = (int)Math.Round(dx * scale), row = (int)(y * scale);
            var left = Pixel(input, input.Width / 2 - x, row);
            var right = Pixel(input, input.Width / 2 + x, row);
            if (Orange(left) && Blue(right)) amber++;
            if (Blue(left) && Orange(right)) sapphire++;
        }
        return 2 * Math.Max(Math.Min(leftOrange, rightBlue) + amber,
                            Math.Min(leftBlue, rightOrange) + sapphire);

        static bool Orange(Vec3b p) => p.Item2 > 150 && p.Item2 - p.Item0 > 100 && p.Item1 > 65;
        static bool Blue(Vec3b p) => p.Item0 > 130 && p.Item0 - p.Item2 > 70 && p.Item1 > 60;
    }

    // Measure the red and cream base emblems at opposite ends of the map.
    private static int MapScore(Mat input, double scale)
    {
        int red = 0, cream = 0;
        for (int dy = -12; dy <= 12; dy += 2)
        for (int dx = -25; dx <= 25; dx += 2)
        {
            var top = Pixel(input, input.Width - (int)((199 + dx) * scale),
                                  input.Height - (int)((399 + dy) * scale));
            var bottom = Pixel(input, input.Width - (int)((244 + dx) * scale),
                                     input.Height - (int)((53 + dy) * scale));
            if (top.Item2 > 145 && top.Item2 - Math.Max(top.Item0, top.Item1) > 70) red++;
            if (bottom.Item2 > 165 && bottom.Item1 > 165 && bottom.Item0 > 105) cream++;
        }
        // A bright effect at only one end is not enough to establish a map.
        return 2 * Math.Min(red, cream);
    }

    private static Vec3b Pixel(Mat input, int x, int y)
    {
        if (input.Channels() == 3) return input.At<Vec3b>(y, x);
        var p = input.At<Vec4b>(y, x);
        return new(p.Item0, p.Item1, p.Item2);
    }
}
