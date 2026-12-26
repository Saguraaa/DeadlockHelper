using OpenCvSharp;

namespace DLAssistant.Vision;

/// <summary>Abbreviated soul totals from native 16:9 BGR frames.</summary>
public sealed class NativeSoulsReader
{
    private const int Width = 36, Height = 58, States = 5;
    private const string Alphabet = "0123456789.k";
    private static readonly int[] Centers =
        [372, 460, 548, 635, 723, 810, 1104, 1192, 1280, 1367, 1455, 1543];
    private static readonly int[] Advance = [8, 6, 8, 8, 8, 8, 8, 7, 8, 8, 4, 5];

    public string? Read(Mat raw, int slot)
    {
        if ((uint)slot >= Centers.Length || raw.Empty() || raw.Type() != MatType.CV_8UC3 ||
            raw.Height < 1080 || Math.Abs(raw.Width * 9 - raw.Height * 16) > 20)
            return null;
        // Crop before resizing. Never interpolate the 480p HUD to recover text.
        int X(int x) => (int)Math.Round(x * raw.Width / 1920.0);
        int Y(int y) => (int)Math.Round(y * raw.Height / 1080.0);
        int left = X(Centers[slot] - 18), top = Y(91);
        var box = new Rect(left, top, X(Centers[slot] + 18) - left, Y(91 + Height) - top);
        using var label = new Mat(raw, box);
        using var scaled = new Mat();
        Mat pixels = label;
        if (box.Width != Width || box.Height != Height)
        {
            Cv2.Resize(label, scaled, new Size(Width, Height), interpolation: InterpolationFlags.Area);
            pixels = scaled;
        }

        using var gray = new Mat();
        Cv2.CvtColor(pixels, gray, ColorConversionCodes.BGR2GRAY);
        int row = Locate(pixels, gray, out double background, out bool light);
        if (row < 0) return null;

        // Normalize by the 95th percentile of foreground contrast.
        Span<double> ink = stackalloc double[Width * 10];
        Span<double> values = stackalloc double[260];
        ink.Clear();
        int count = 0;
        for (int y = 0; y < 10; y++)
        for (int x = 4; x < Width - 4; x++)
        {
            double v = (gray.At<byte>(row + y, x) - background) * (light ? 1 : -1);
            ink[y * Width + x] = v;
            if (x is >= 5 and < 31) values[count++] = v;
        }
        values.Sort();
        double contrast = values[^13];
        if (contrast < 55) return null;
        double energy = 0;
        for (int i = 0; i < ink.Length; i++)
        {
            ink[i] = Math.Clamp(ink[i] / contrast, 0, 1);
            energy += ink[i] * ink[i];
        }
        return energy < 20 ? null : Decode(ink, energy, light ? LightInk : DarkInk);
    }

    // Labels may move independently. Look for dense text with a flat margin.
    private static int Locate(Mat pixels, Mat gray, out double background, out bool light)
    {
        Span<double> spread = stackalloc double[Height];
        for (int y = 0; y < Height; y++)
        {
            double sum = 0, squares = 0;
            for (int x = 7; x < 29; x++)
            {
                int v = gray.At<byte>(y, x);
                sum += v;
                squares += v * v;
            }
            spread[y] = Math.Sqrt(Math.Max(0, squares / 22 - Math.Pow(sum / 22, 2)));
        }
        background = 0;
        light = false;
        int row = -1;
        double best = 24;
        for (int y = 5; y <= 40; y++)
        {
            double score = 0;
            for (int k = 0; k < 9; k++) score += spread[y + k] / 9;
            score -= .15 * (spread[y - 3] + spread[y - 2]);
            score -= (spread[y + 11] + spread[y + 12] + spread[y + 13]) / 3;
            if (score <= best) continue;
            double b = 0, g = 0, r = 0;
            for (int k = 12; k <= 13; k++)
            for (int x = 7; x < 29; x++)
            {
                var p = pixels.At<Vec3b>(y + k, x);
                b += p.Item0;
                g += p.Item1;
                r += p.Item2;
            }
            b /= 44;
            g /= 44;
            r /= 44;
            bool amber = r > 160 && r - b > 120 && g > 68;
            bool blue = b > 145 && b - r > 74 && (g > 175 || b - g > 70);
            if (!amber && !blue) continue;
            best = score;
            row = y;
            background = .114 * b + .587 * g + .299 * r;
            light = blue && g <= 175;
        }
        return row;
    }

    // Each glyph contributes its change in squared error relative to blank.
    private static string? Decode(ReadOnlySpan<double> ink, double energy, Glyph[] font)
    {
        Span<double> costs = stackalloc double[Width * 12];
        costs.Fill(double.PositiveInfinity);
        foreach (var glyph in font)
        {
            int w = Advance[glyph.Id];
            for (int x = 0; x <= Width - w; x++)
            {
                double dot = 0;
                for (int y = 0; y < 10; y++)
                for (int dx = 0; dx < w; dx++)
                    dot += glyph.Alpha[y * w + dx] * ink[y * Width + x + dx];
                int key = glyph.Id * Width + x;
                costs[key] = Math.Min(costs[key], glyph.Energy - 2 * dot);
            }
        }
        string? result = null;
        double best = double.PositiveInfinity, second = best;
        foreach (var word in Words)
        {
            double error = Align(costs, word);
            if (error < best)
            {
                second = best;
                best = error;
                result = word.Text;
            }
            else if (error < second) second = error;
        }
        return energy + best <= .40 * energy && second - best >= .018 * energy ? result : null;
    }

    // Permit kerning and subpixel sampling offsets, penalizing abrupt jumps.
    private static double Align(ReadOnlySpan<double> costs, Word word)
    {
        Span<double> prev = stackalloc double[States];
        Span<double> next = stackalloc double[States];
        costs.Slice(word.Offsets[0], States).CopyTo(prev);
        for (int k = 1; k < word.Offsets.Length; k++)
        {
            for (int x = 0; x < States; x++)
            {
                double best = double.PositiveInfinity;
                for (int j = 0; j < States; j++)
                    best = Math.Min(best, prev[j] + 1.4 * (j - x) * (j - x));
                next[x] = best + costs[word.Offsets[k] + x];
            }
            next.CopyTo(prev);
        }
        double min = prev[0];
        for (int j = 1; j < States; j++) min = Math.Min(min, prev[j]);
        return min;
    }

    private sealed record Word(string Text, int[] Offsets);
    private static readonly Word[] Words = BuildWords();

    // Preserve the abbreviation because the displayed amount is rounded.
    private static Word[] BuildWords()
    {
        var result = new List<Word>();
        void Add(params int[] ids)
        {
            int left = (int)Math.Round(18.2 - ids.Sum(i => Advance[i]) / 2.0) - States / 2;
            int[] offsets = new int[ids.Length];
            for (int k = 0; k < ids.Length; k++)
            {
                offsets[k] = ids[k] * Width + left;
                left += Advance[ids[k]];
            }
            result.Add(new Word(new string(ids.Select(i => Alphabet[i]).ToArray()), offsets));
        }
        for (int first = 1; first <= 9; first++)
        for (int last = 0; last <= 9; last++)
        {
            Add(first, last, 11);
            Add(first, 10, last, 11);
            for (int third = 0; third <= 9; third++) Add(first, last, third);
        }
        return result.ToArray();
    }

    // Hand-selected native glyphs. One nibble per pixel, row-major.
    private sealed class Glyph
    {
        public int Id { get; }
        public double[] Alpha { get; }
        public double Energy { get; }
        public Glyph(int id, string hex)
        {
            Id = id;
            Alpha = hex.Select(c => (c <= '9' ? c - '0' : c - 'a' + 10) / 15.0).ToArray();
            Energy = Alpha.Sum(x => x * x);
        }
    }

    private static readonly Glyph[] DarkInk =
    [
        new(0, "009ee3001db4aff80ea01afa0e9017fa0e9017fa0e9017fa0eb018f90ef60be500effe4000011000"),
        new(1, "0038e21dfff3222ff0100ef0000ef0100ef0000ef0000ef0000ee0000430"),
        new(2, "0eee7400087aff4001005f3000001f300101ee11000ce00002de21100cfc44520fffffe001011010"),
        new(3, "09ed65100669ffd500000ff600053f000007df6301000df702010ef61ed00ef507ffff4000001100"),
        new(4, "0109deb0000e9e80000f0f7005eb2eb00b900f900fb06fc05eefeffb24347fe200004fe000000220"),
        new(5, "0effeeea0ed434520e3000000efeda300efcbfc2030007f3021026f32ef709e2029fff3100000000"),
        new(6, "005deee00aeb85401fa000002f57b5002fdabe902f900bf30fa119f10af308e100effe0000012000"),
        new(7, "5effff544545f100000f00000f200000f00001ff00003fc00009f00000fe0000010000"),
        new(8, "00aedb500ca018e50be200f204bfba50007fef6007da9ce80e7022e90cb000f801bfeee000012100"),
        new(9, "00deea001eb07f701f822df02f800cf01ce95ef200bfd7f2000008f00015afb00eeffc0006101000"),
        new(10, "000000000000000000000000000008830ee40310"),
        new(11, "00100011000110012310013230350832421023330350800101")
    ];

    private static readonly Glyph[] LightInk =
    [
        new(0, "06ffff807ffffff39ff10ff49ff20ff49ff30ff49ff20ff48ff50ff34ffe9ff20cffffe00058b600"),
        new(0, "01bfffd30fffffff1ffb0bff0ffc0bff0ffc0bff3ffc0bff0fff0bff28ff8dff00fffff50016b840"),
        new(1, "0afff0effff0b8fff010dff010dff000dff000dff000dff000eff0005890"),
        new(2, "0dffffc00cfffff900003ff800102ff40100dff3000eff8000fff4000dfffcfd0fffffff07787775"),
        new(3, "07ffffa20afffffb00000ffe000cdfa3000efff500019ffe7c500ffecffe5ffe2dffefd00057a600"),
        new(4, "114effe000cfefe010fe7fe00dfd5ff04ff18ff0ff60fff1ffffffffceeceff60004fff000006760"),
        new(5, "0ffffffe0effeefe0ef100000ffffed41ffffffc2da00efd05b00cfc9fffadfa03fffff100037600"),
        new(5, "9ffffff7bffffff99fc01471cfda5100cffffff1ffd7eff405006ff3afd48ff3cfffffd1018ff900"),
        new(6, "09ffff90bfffff70ff300001feceda00ffffffa0ff90dff3ffa09fe0cff7dfe20fffff50017b7200"),
        new(6, "00effff00ffffff0bfc00000dfeddd70dffffff4cff24ffd7ff31ffa0ffa9ffd08fffff00049a600"),
        new(7, "affffffaefffff00004f80000ef30006ff0000ff60101ff0050fff0075fff002087600"),
        new(8, "6fffff30ffaaffe1ffd0afd19ffcf9113ffffa30bffefff2fe00aff4ffc6cff47fefff60047b7300"),
        new(9, "07ffff907ffdbff07ff30ff67ff60ffd5fffefff07ffffff00000aff0cfffff20fffff500eb86502"),
        new(10, "10000000000000000000000000000afd0fff0687"),
        new(11, "00000000004940049700288581d83f28873189761ec2f05105")
    ];
}
