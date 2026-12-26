using OpenCvSharp;

namespace DLAssistant.Vision;

/// <summary>Read white clock strokes before the portrait reader's 480p resize.</summary>
public static class NativeClock
{
    // Common 9x9 digit bank in reading order 0..9. Quantized medians of
    // the units column on the 1080p reference HUD. No position-specific
    // vocabulary: a 4 or 5 in the tens of minutes is equally valid.
    private static readonly double[][] Glyphs = new[]
    {
        "079edc6112eebbdf817cc126ac1bca315ec1bca215ed3aaa205ed16cb237bd12eebcde71139bcc611",
        "1269e81111cfdfb1112fa9f91210a59f9121133af9221124bfa1212449b82212feedeeb22dcccca71",
        "17acdca522fecbced26c6249bd1243048cb12105bde6123cce71113bca93341fedddeff16bdddaab1",
        "127deca310dfdbcdb11e6049ab11039aac81127febb4123113aec18c3226ae13efdddec1059acba21",
        "0115ccc50003ddcd6011cbabc5028c87bb504dc05da508ba8bbbc86dcdbabab12319dd7100006fb40",
        "1cabccb812ecbbbdc12c83233014c89aa8018decdcca1140105ec03a5136bc03ffedefa1037aab711",
        "059cfd7211eeb8bfd15ca312ac1ab868a610cabedcfe68be0018da4cb0018ac1ede9bee613aadc940",
        "8899aaa91defeccee203227aa210001bd6112cdccac310fbbcdd4101799322100fde310111dea3111",
        "1acffd9411ec78aec16ab114cb11cccbac6109aaaab615cb4acbc1aa7116bd36db77aec10adefea31",
        "1adffd9417fc89cec19a7006cc69b6107dab8eedfebbb046a35eac2b5335bd43ffbdeeb0128dbb711",
        // Spectator ribbon shifts the baseline by a fractional pixel.
        "11149c81111cdedef617bd64bce1abb402de0cba411ed2bcb302eec8cc405ce23ce88ccd229ffeff3",
        "11204c711114dcdc1110ddadb0110e88ea0101328ea0121029da01c0129ca0120b9abbba11fffffed",
        "10028cb3000aedccdc05d946abe12620179e012017bec10159db90b08eba3012bbaaaade0effeefef",
        "222169731226efcdda22ee55abd2221268bb2224dfbb522337aac9b891004be37dc99abe22aeeeee9",
        "222049721220bdcc52227cbcc4224edacb523cd15db417dc59ca85adefebcee47648ca7422218fd62",
        "22554444322ecdeded24cb7667725c86775028ddcddb836cb768cdb140002cd46ffbadce229ffeee6",
        "3236a623239eedff825dd846ff2bc9457322cbbcccea3bcd967cf99cb0025ab4dd957cd829fffffb2",
        "3555555564deeeedef48bbbabeb442007e93348bbcdb443dddcce6a348bb9735439cb544443efd644",
        "43259973333deddefc39cb504de47dca89cb33acddcc844ab9abcbbddb45ace4bca645cd35efffffb",
        "216aa71124fdddee91dc8228dc4e94005ebabeb9bdcbb2abdcacba053404db72fd8bccd03cffefe42",
    }.Select(Template).ToArray();

    private static double[] Template(string digits)
    {
        var a = digits.Select(c => (double)Convert.ToInt32(c.ToString(), 16)).ToArray();
        var mean = a.Average();
        double norm = Math.Sqrt(a.Sum(x => (x - mean) * (x - mean)));
        return a.Select(x => (x - mean) / norm).ToArray();
    }

    // Top strip may be a view into the full frame. Read only 48 x 24 pixels.
    public static string? Read(Mat frame)
    {
        if (frame.Width != 1920 || frame.Height < 40 || frame.Type() != MatType.CV_8UC3) return null;
        Span<double> pixels = stackalloc double[48 * 24];
        for (int y = 0; y < 24; y++)
        for (int x = 0; x < 48; x++)
        {
            var p = frame.At<Vec3b>(y + 16, x + 936);
            pixels[y * 48 + x] = Math.Min(p.Item0, Math.Min(p.Item1, p.Item2));
        }

        // Test both layouts and the spectator ribbon shift. All digits must
        // agree on one baseline, but kerning can change the horizontal offsets.
        ReadOnlySpan<int> narrow = [-15, -2, 6];
        ReadOnlySpan<int> wide = [-19, -11, 2, 10];
        double best = 0;
        int result = -1;
        Span<double> correlations = stackalloc double[40 * 10];
        ReadOnlySpan<int> shifts = [0, -2, 2];
        for (int y = 0; y <= 15; y++)
        {
            correlations.Fill(double.NaN);
            foreach (int shift in shifts)
            for (int layout = 0; layout < 2; layout++)
            {
                var positions = layout == 0 ? narrow : wide;
                double total = 0, weakest = 1, gap = 2;
                int value = 0, previous = -40;
                foreach (int center in positions)
                {
                    var (label, offset, score, margin) = Match(pixels[(y * 48)..], correlations, center + 24 + shift);
                    if (score < .72 || margin < .045 || offset - previous < 7)
                    {
                        value = -1;
                        break;
                    }
                    previous = offset;
                    value = 10 * value + label;
                    total += score;
                    weakest = Math.Min(weakest, score);
                    gap = Math.Min(gap, margin);
                }
                if (value < 0 || value % 100 >= 60 || layout == 1 && value < 1000) continue;
                double quality = total / positions.Length + .25 * weakest + .05 * gap - .01 * Math.Abs(shift);
                if (quality <= best || total / positions.Length < .79) continue;
                best = quality;
                result = value;
            }
        }
        return result < 0 ? null : $"{result / 100}:{result % 100:00}";
    }

    private static (int Label, int X, double Score, double Margin) Match(
        ReadOnlySpan<double> pixels, Span<double> cache, int x)
    {
        Span<double> scores = stackalloc double[10];
        scores.Fill(-1);
        int hit = 0, at = 0;
        for (int column = x - 2; column <= x + 2; column++)
        {
            var row = cache.Slice(column * 10, 10);
            if (double.IsNaN(row[0])) Correlate(pixels[column..], row);
            for (int d = 0; d < 10; d++)
            {
                if (row[d] <= scores[d]) continue;
                scores[d] = row[d];
                if (d == hit || row[d] > scores[hit]) { hit = d; at = column; }
            }
        }
        double next = -1;
        for (int d = 0; d < 10; d++) if (d != hit) next = Math.Max(next, scores[d]);
        return (hit, at, scores[hit], scores[hit] - next);
    }

    private static void Correlate(ReadOnlySpan<double> pixels, Span<double> scores)
    {
        Span<double> patch = stackalloc double[81];
        double sum = 0, square = 0;
        for (int y = 0; y < 9; y++)
        for (int x = 0; x < 9; x++)
        {
            double v = pixels[48 * y + x];
            patch[9 * y + x] = v;
            sum += v;
            square += v * v;
        }
        double variance = square - sum * sum / 81;
        if (variance < 24 * 24 * 81) { scores.Clear(); return; }
        double norm = Math.Sqrt(variance);
        scores.Fill(-1);
        for (int d = 0; d < Glyphs.Length; d++)
        {
            double dot = 0;
            var template = Glyphs[d];
            for (int i = 0; i < 81; i++) dot += patch[i] * template[i];
            scores[d % 10] = Math.Max(scores[d % 10], dot / norm);
        }
    }
}
