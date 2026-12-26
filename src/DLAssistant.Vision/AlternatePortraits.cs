using OpenCvSharp;

namespace DLAssistant.Vision;

/// <summary>Mid-game acquisition only. Never overwrite a locked slot or infer a missing hero by elimination.</summary>
internal sealed class AlternatePortraits(string directory)
{
    private readonly record struct Pixel(int Offset, Vec3b Color);
    private sealed record Card(Portrait Hero, bool Alternate, Pixel[] Pixels, double Sum, double Norm);
    private readonly int[] previous = new int[12], votes = new int[12];
    private int observations;
    private double last = double.NegativeInfinity;
    // Load before opening the capture session, never decode PNGs on a sampling deadline.
    private readonly Card[][] cards = Load(directory).GroupBy(c => c.Hero.Id).Select(g => g.ToArray()).ToArray();

    public void Observe(Mat frame, Reading hud, RosterReader roster)
    {
        if (!hud.Header || roster.Slots.All(p => p != null) || ++observations < 8) return;
        using var source = frame.RowRange(0, 108);
        using var strip = new Mat();
        Cv2.Resize(source, strip, new Size(854, 48), interpolation: InterpolationFlags.Area);
        if (TopStrip.Shift(strip) != 0) return;
        if (hud.T - last > .41) Array.Clear(votes);
        last = hud.T;
        strip.GetArray(out Vec3b[] top);
        for (int slot = 0; slot < 12; slot++)
        {
            if (roster.Slots[slot] != null) continue;
            if (hud.Players[slot].Alive != true) { votes[slot] = 0; continue; }
            var candidate = Match(top, RosterReader.Center(slot), cards);
            if (candidate == null || roster.Slots.Contains(candidate)) { votes[slot] = 0; continue; }
            votes[slot] = previous[slot] == candidate.Id ? votes[slot] + 1 : 1;
            previous[slot] = candidate.Id;
            // Publish on the next frame so all HUD fields use the same identity.
            if (votes[slot] >= 4) roster.Slots[slot] = candidate;
        }
    }

    private static Portrait? Match(Vec3b[] top, int center, Card[][] heroes)
    {
        Card? winner = null;
        double best = 0, runnerUp = 0;
        // Compete by hero, not by expression. Normal cards are negative controls.
        foreach (var hero in heroes)
        {
            double score = 0;
            Card? expression = null;
            foreach (var card in hero)
            for (int dx = -2; dx <= 2; dx++)
            for (int y = 0; y <= 1; y++)
            {
                var value = Correlation(top, center + dx + y * 854, card);
                if (value > score) { score = value; expression = card; }
            }
            if (score > best) { runnerUp = best; best = score; winner = expression; }
            else runnerUp = Math.Max(runnerUp, score);
        }
        return winner?.Alternate == true && best >= .75 && best - runnerUp >= .12 ? winner.Hero : null;
    }

    private static double Correlation(Vec3b[] top, int origin, Card card)
    {
        double sum = 0, squares = 0, dot = 0;
        foreach (var pixel in card.Pixels)
        {
            var a = top[origin + pixel.Offset];
            var b = pixel.Color;
            sum += a.Item0 + a.Item1 + a.Item2;
            squares += a.Item0*a.Item0 + a.Item1*a.Item1 + a.Item2*a.Item2;
            dot += a.Item0*b.Item0 + a.Item1*b.Item1 + a.Item2*b.Item2;
        }
        int n = 3 * card.Pixels.Length;
        return (n * dot - sum * card.Sum) / Math.Sqrt(Math.Max(1, (n * squares - sum * sum) * card.Norm));
    }

    private static IEnumerable<Card> Load(string directory)
    {
        foreach (var line in File.ReadLines(Path.Combine(directory, "heroes.tsv")).Skip(1))
        {
            var parts = line.Split('\t');
            var hero = new Portrait(int.Parse(parts[0]), parts[1], parts[3], parts[4]);
            foreach (var suffix in new[] { "", "_critical", "_gloat" })
            {
                string path = Path.Combine(directory, hero.Asset + "_card" + suffix + ".png");
                if (!File.Exists(path)) continue;
                using var png = Cv2.ImRead(path, ImreadModes.Unchanged);
                if (png.Empty() || png.Channels() != 4) continue;
                using var scaled = new Mat();
                Cv2.Resize(png, scaled, new Size(31,42), interpolation: InterpolationFlags.Area);
                List<Pixel> pixels = [];
                double sum = 0, squares = 0;
                for (int y = 0; y < 38; y += 2)
                for (int x = 0; x < 31; x += 2)
                {
                    var b = scaled.At<Vec4b>(y,x);
                    if (b.Item3 <= 164) continue;
                    pixels.Add(new(y*854 + x - 15, new(b.Item0,b.Item1,b.Item2)));
                    sum += b.Item0 + b.Item1 + b.Item2;
                    squares += b.Item0*b.Item0 + b.Item1*b.Item1 + b.Item2*b.Item2;
                }
                if (pixels.Count > 0)
                    yield return new(hero, suffix != "", pixels.ToArray(), sum, 3 * pixels.Count * squares - sum * sum);
            }
        }
    }
}
