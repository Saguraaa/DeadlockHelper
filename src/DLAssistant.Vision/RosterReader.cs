using OpenCvSharp;

namespace DLAssistant.Vision;

public sealed record Portrait(int Id, string Asset, string Name, string Localized);

/// <summary>One fixed 6v6 match. Acquire once from the public top strip.</summary>
public sealed class RosterReader
{
    private readonly record struct Sample(int X, int Y, Vec4b Pixel);
    private readonly Dictionary<Portrait, Sample[]> cards = [];
    private readonly int[] votes = new int[12], previous = new int[12];
    private int? candidate;
    private int confirmations;
    public Portrait?[] Slots { get; } = new Portrait?[12];
    public int? Self { get; private set; }
    internal static int Center(int slot) => (int)Math.Round((slot < 6 ? 165.6 : 490.6) + 39.2 * (slot % 6));

    public RosterReader(string templates)
    {
        foreach (var line in File.ReadLines(Path.Combine(templates, "heroes.tsv")).Skip(1))
        {
            var parts = line.Split('\t');
            var hero = new Portrait(int.Parse(parts[0]), parts[1], parts[3], parts[4]);
            using var png = Cv2.ImRead(Path.Combine(templates, hero.Asset + "_card.png"), ImreadModes.Unchanged);
            if (png.Empty() || png.Channels() != 4) throw new InvalidDataException(hero.Asset);
            using var icon = new Mat();
            Cv2.Resize(png, icon, new Size(31,42), interpolation: InterpolationFlags.Area);
            List<Sample> pixels = [];
            for (int y=0; y<38; y+=2)
            for (int x=0; x<31; x+=2)
            {
                var pixel=icon.At<Vec4b>(y,x);
                if (pixel.Item3 > 164) pixels.Add(new(x-15,y,pixel));
            }
            cards.Add(hero,pixels.ToArray());
        }
        if (cards.Count<12) throw new InvalidDataException("Incomplete hero bank");
    }

    private static double Correlation(Vec3b[] top, int x, int y, Sample[] samples)
    {
        double sx=0, sy=0, sxx=0, syy=0, sxy=0;
        foreach (var s in samples)
        {
            var a=top[(s.Y+y)*854+s.X+x]; var b=s.Pixel;
            sx+=a.Item0+a.Item1+a.Item2;
            sy+=b.Item0+b.Item1+b.Item2;
            sxx+=a.Item0*a.Item0+a.Item1*a.Item1+a.Item2*a.Item2;
            syy+=b.Item0*b.Item0+b.Item1*b.Item1+b.Item2*b.Item2;
            sxy+=a.Item0*b.Item0+a.Item1*b.Item1+a.Item2*b.Item2;
        }
        double n=3*samples.Length;
        return (n*sxy-sx*sy)/Math.Sqrt(Math.Max(1,(n*sxx-sx*sx)*(n*syy-sy*sy)));
    }

    // The local player's gold or cyan panel extends up to both top corners.
    // A bright HUD may retain very little red-green contrast on its top row.
    // Require the panel's edges too, so a warm scene or a hat is not enough.
    private static int? Highlight(Vec3b[] top, int team)
    {
        bool Panel(Vec3b p) => team == 3
            ? p.Item0 > 175 && p.Item1 > 140 && p.Item0 - p.Item2 >= 44 && p.Item1 - p.Item2 >= 28
            : p.Item2 > 155 && p.Item1 > 62 &&
              (p.Item2 - p.Item1 > 60 && p.Item2 - p.Item0 > 100 ||
               p.Item2 - p.Item1 >= 24 && p.Item1 - p.Item0 >= 24 && p.Item2 - p.Item0 >= 75);

        int? match = null;
        for (int i = 0; i < 6; i++)
        {
            int center = Center(i), left = 0, right = 0, outside = 0;
            for (int y = 1; y <= 7; y++)
            {
                int row = y * 854 + center;
                for (int x = 12; x <= 15; x++)
                {
                    if (Panel(top[row-x])) left++;
                    if (Panel(top[row+x])) right++;
                }
                if (Panel(top[row-20])) outside++;
                if (Panel(top[row+20])) outside++;
            }
            if (left < 20 || right < 20 || outside > 7) continue;
            if (match.HasValue) return null;
            match = i;
        }
        return match;
    }

    public void Observe(Mat frame, int dy = 0, int team = 2)
    {
        if (Self.HasValue && Slots.All(p=>p!=null)) return;
        using var strip=frame.RowRange(dy,dy+45);
        strip.GetArray(out Vec3b[] top);
        if (!Self.HasValue)
        {
            // On death the currently watched teammate can be highlighted.
            // Preserve a previous lock but never acquire one from that view.
            int? highlighted = dy == 0 ? Highlight(top,team) : null;
            confirmations = highlighted == null ? 0 : highlighted == candidate ? confirmations + 1 : 1;
            candidate = highlighted;
            if (confirmations >= 4) Self = highlighted;
        }
        for (int i=0;i<12;i++)
        {
            if (Slots[i]!=null) continue;
            double best=0,second=0; Portrait? winner=null;
            foreach (var (hero,pixels) in cards)
            {
                double score=0;
                for (int x=Center(i)-2;x<=Center(i)+2;x++)
                for (int y=0;y<=1;y++) score=Math.Max(score,Correlation(top,x,y,pixels));
                if(score>best) { second=best; best=score; winner=hero; }
                else if(score>second) second=score;
            }
            if (winner==null || best<.61 || best-second<.1 || Slots.Contains(winner))
            {
                votes[i]=0;
                continue;
            }
            votes[i]=previous[i]==winner.Id ? votes[i]+1 : 1;
            previous[i]=winner.Id;
            if (votes[i]>=4) Slots[i]=winner;
        }
    }
}
