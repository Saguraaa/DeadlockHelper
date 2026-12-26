using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace DLAssistant.Vision;

public sealed record MapObservation(
    bool map_valid,
    int observer_team,
    int[] lane_ids,
    double[] own_wave_progress,
    bool[] own_wave_progress_mask,
    double[] enemy_wave_progress,
    bool[] enemy_wave_progress_mask,
    double[][] camp_xy,
    bool[] camp_available,
    bool[] camp_mask,
    bool[][] building_alive,
    bool[][] building_mask);

/// <summary>Observer-oriented minimap measurements for the standard 854x480 HUD.
/// Use a new reader or Reset for a new match or after seeking.</summary>
public sealed class MapReader
{
    private const double X0 = 755.2, Y0 = 379.3, Scale = 128;
    public static (double x, double y) World(double pixelX, double pixelY)
        => ((pixelX - X0) * Scale, (Y0 - pixelY) * Scale);

    // Static spawn centres only, in the shared map-v1 order, not observer-rotated.
    private static readonly double[][] Camps = [
        [-7168, -1322.667], [6304, 921.333], [-1263.292, 896], [1373.750, -970.667],
        [-3310, -1222.667], [7942.400, -2315.200], [4714.667, 3728], [-7890.781, 2074.238],
        [-4966.667, -765.333], [4288, 1024], [-4512, 2547.200], [4480, -1952],
        [1920, -3530.667], [-4426.667, -3813.333], [5696, -1664], [-5696, 1651.500],
        [-5488, -3669.333], [5856.865, 3984.500], [6329.333, 2216], [-5824, -2384],
        [3776, 1920], [-3957.333, -1696], [-1944, -856], [1944, 856],
        [-8647.213, 4307.650], [8038.400, -4739.200], [-2400, 2554.667], [3808, 3693.333],
        [3347.635, 3720.792], [-9248, 0], [9184, -0.010], [-3384, -1448],
        [-4918.667, -1797.333], [4544, 1909.333], [4160, 2624], [2177.312, -1143.250],
        [3914.667, -4042.667], [-3520, -4416], [-2092, 1024], [3136, -3898.667],
        [2413.333, -2797.333], [-3808, 4021.333], [-832, 3901.333], [-3008, 2560]
    ];

    // World polylines match lane_features.py, in yellow/blue/green order for team 2.
    private static readonly Point[][] Routes = [
        [new(0,-10624),new(-6272,-4736),new(-8192,-1856),new(-7040,1984),new(-5416,5024),new(0,10846)],
        [new(0,-10624),new(-1288,-3472),new(0,-1792),new(0,1792),new(1288,3472),new(0,10846)],
        [new(0,-10624),new(5628,-5060),new(7040,-1984),new(8128,1856),new(6444,4776),new(0,10846)]
    ];

    private readonly bool[] seen = new bool[Camps.Length];
    private readonly byte[] missing = new byte[Camps.Length];
    private int observer;
    public void Reset() { Array.Clear(seen); Array.Clear(missing); observer = 0; }

    // The two Patrons are horizontally offset in opposite directions.
    // Reject the HUD if both placements look alike (including TABS and menus).
    public static bool Valid(Mat f)
    {
        if (f.Empty() || f.Width != 854 || f.Height != 480 || f.Type() != MatType.CV_8UC3) return false;
        int Score(int sign)
        {
            int red = 0, white = 0;
            for (int y = -6; y < 6; y++)
            for (int x = -12; x < 12; x++)
            {
                var e = f.At<Vec3b>(302 + y, 755 + 10 * sign + x);
                var h = f.At<Vec3b>(456 + y, 755 - 10 * sign + x);
                if (e.Item2 > 145 && e.Item2 - Math.Max(e.Item0, e.Item1) > 70) red++;
                if (h.Item2 > 165 && h.Item1 > 165 && h.Item0 > 105) white++;
            }
            return Math.Max(red, white);
        }
        int a = Score(1), b = Score(-1);
        return a >= 120 && a-b >= 55;
    }

    // A 180 degree map rotation preserves the Patron offsets. Determine
    // which side is yellow from the *allied* buildings, never the Patrons.
    private int Team(Mat f, int headerTeam)
    {
        if (observer != 0) return observer;
        int left = Hue(707,417) + Hue(727,431) + Hue(713,419);
        int right = Hue(800,419) + Hue(764,431) + Hue(807,417);
        if (left-right >= 15) observer=2;
        if (right-left >= 15) observer=3;
        // In a late join, coloured allied buildings may already be gone.
        // Use the paired team bars only when the map itself has been verified.
        if (observer==0 && headerTeam is 2 or 3) observer=headerTeam;
        return observer;

        int Hue(int cx,int cy)
        {
            int score = 0;
            for (int y=cy-5; y<=cy+5; y++)
            for (int x=cx-5; x<=cx+5; x++)
            {
                var c = f.At<Vec3b>(y,x);
                int b=c.Item0, g=c.Item1, r=c.Item2;
                if (b > 85 || g < 125) continue;
                if (r > 170 && r-g > -25) score++;
                else if (g-r > 60) score--;
            }
            return score;
        }
    }

    private static Point Pixel(double x, double y, int sign) =>
        new((int)Math.Round(X0 + sign * x / Scale), (int)Math.Round(Y0 - sign * y / Scale));

    // Tiny desaturated marks at the static centres. A missing mark is unknown
    // until we have actually seen that camp. Reject overlaps and coloured UI.
    private void ReadCamps(Mat f, int sign, bool[] live, bool[] known)
    {
        for (int i = 0; i < Camps.Length; i++)
        {
            // Stacked markers and vaults cannot independently confirm live haunts.
            if (i is 4 or 31 or 22 or 23 or >= 34 and <= 38) continue;
            var p = Pixel(Camps[i][0], Camps[i][1], sign);
            int peak = 0, n = 0, white = 0;
            for (int y = -2; y <= 2; y++)
            for (int x = -2; x <= 2; x++)
            {
                var c = f.At<Vec3b>(p.Y+y,p.X+x);
                int high = Math.Max(Math.Max(c.Item0,c.Item1),c.Item2);
                int low = Math.Min(Math.Min(c.Item0,c.Item1),c.Item2);
                if (high > 115) n++;
                if (low > 100 && high - low < 60 && Math.Abs(x) <= 1 && Math.Abs(y) <= 1) white++;
                if (Math.Abs(x) <= 1 && Math.Abs(y) <= 1) peak = Math.Max(peak, high);
            }
            // 只对曾经识别到的营地判断清空。连续两次达到暗区条件才确认，单次缺图仍记为未知。
            if (peak < 85 && n <= 3 && seen[i])
            {
                missing[i] = (byte)Math.Min(2, missing[i] + 1);
                known[i] = missing[i] == 2;
                continue;
            }
            missing[i] = 0;
            if (peak is >= 135 and < 244 && n is >= 2 and <= 13 && white >= 2)
                known[i] = live[i] = seen[i] = true;
        }
    }

    // Public lane feature order: allied / enemy Guardians, allied / enemy Walkers.
    private static void ReadBuildings(Mat f, Point[] route, int lane, bool[] alive, bool[] known)
    {
        Read(0, route[2]); Read(1, route[3]); Read(2, route[1]); Read(3, route[4]);
        void Read(int slot, Point p)
        {
            int count = 0, bright = 0, radius = slot < 2 ? 3 : 5;
            for (int y=-radius; y<=radius; y++)
            for (int x=-radius; x<=radius; x++)
            {
                var c = f.At<Vec3b>(p.Y+y,p.X+x);
                int b = c.Item0, g = c.Item1, r = c.Item2;
                bool color = slot % 2 == 1 ? r >= 140 && r - Math.Max(b,g) >= 80
                    : lane switch {
                        0 => r > 150 && g > 100 && b < 98,
                        1 => b > 136 && g > 84 && r < 80,
                        _ => g > 119 && g-r > 46 && b < 86
                    };
                if (color) count++;
                if (Math.Max(Math.Max(b,g),r) > 135) bright++;
            }
            alive[slot] = count >= (slot < 2 ? 15 : 29);
            known[slot] = alive[slot] || (count < 3 && bright <= 4);
        }
    }

    // Exclude static midboss, shrine and base guardian locations.
    private static readonly Point[] FixedIcons = [
        new(745,422),new(727,431),new(764,431),new(733,441),new(758,441),
        new(765,337),new(747,328),new(783,328),new(753,318),new(778,318),
        new(755,379)
    ];

    // HUD zipline paths bend more than the training projection. Sample on
    // these paths but project the resulting dots onto the training routes.
    // Coordinates are pixel offsets from minimap centre, team 2 orientation.
    private static readonly Point[][] Lines = [
        [new(-15,57),new(-27,51),new(-42,40),new(-48,37),new(-53,24),new(-64,19),
         new(-64,11),new(-56,-4),new(-55,-17),new(-44,-30),new(-42,-39),
         new(-26,-51),new(-8,-51),new(6,-59)],
        [new(-10,57),new(-10,25),new(0,19),new(0,-20),new(10,-26),new(10,-57)],
        [new(-5,57),new(8,51),new(24,50),new(30,47),new(31,42),new(39,40),
         new(45,30),new(49,29),new(54,18),new(58,15),new(58,4),new(64,-12),
         new(64,-18),new(54,-25),new(54,-36),new(35,-50),new(27,-52),new(15,-57)]
    ];

    private static bool IsLandmark(int x, int y, int sign, Point[] route)
    {
        foreach (var p in FixedIcons)
            if (Math.Abs(sign*(x-X0)-(p.X-X0))<=5 && Math.Abs(sign*(y-Y0)-(p.Y-Y0))<=5) return true;
        for (int i=1; i<=4; i++)
        {
            int radius = i is 1 or 4 ? 6 : 4;
            if (Math.Abs(x-route[i].X)<=radius && Math.Abs(y-route[i].Y)<=radius) return true;
        }
        return false;
    }

    private static (double distance, double length) Project(Point[] route, double x, double y)
    {
        // 逐段找离兵线标记最近的投影点。用前面各段的总长加上本段投影距离，得到沿路线的推进距离。
        double offset = 0, along = 0, best = double.PositiveInfinity;
        for (int i=1; i<route.Length; i++)
        {
            Point start = route[i-1], end = route[i];
            double dx = end.X-start.X, dy = end.Y-start.Y;
            double rx = x-start.X, ry = y-start.Y;
            double length = Math.Sqrt(dx*dx+dy*dy);
            double t = Math.Clamp((rx*dx + ry*dy)/(length*length),0,1);
            double d = Math.Pow(rx-t*dx,2)+Math.Pow(ry-t*dy,2);
            if (d < best) { best = d; along = offset+t*length; }
            offset += length;
        }
        return (along,offset);
    }

    // A gap between the two coloured lines often has two short opposing
    // groups instead of a streak. Look for both colours, reject large HUD
    // glyphs and require the groups to occur in travel order. This remains
    // usable at the site of a destroyed building.
    private static bool Clash(Mat f, int x, int y, double dx, double dy, bool enemy,
        out double advance)
    {
        advance = 0;
        int white = 0, red = 0, bright = 0;
        double allies = 0, foes = 0;
        for (int v=-6; v<=6; v++)
        for (int u=-6; u<=6; u++)
        {
            var c = f.At<Vec3b>(y+v,x+u);
            int b=c.Item0, g=c.Item1, r=c.Item2;
            if (Math.Max(Math.Max(b,g),r)>135 && ++bright>41) return false;
            if (r>=185 && g>=183 && b>=145)
            {
                white++;
                allies += u*dx+v*dy;
            }
            else if (r>=152 && r-g>=77 && r-b>=89)
            {
                red++;
                foes += u*dx+v*dy;
            }
        }
        if (white is < 4 or > 18 || red is < 4 or > 18) return false;
        advance = enemy ? foes/red : allies/white;
        return foes/red - allies/white >= 2;
    }

    // Require a narrowly aligned streak rather than a single dot or the
    // continuous, dim zipline. At low resolution separate dots often merge.
    private static (double value, bool valid) Wave(Mat f, int line, int sign, Point[] route, bool enemy)
    {
        var pixels = Lines[line];
        List<double> hits = new();
        List<double> contact = new();
        double total = 0;
        for (int i=1; i<pixels.Length; i++)
        {
            Point start = pixels[i-1], end = pixels[i];
            double dx = end.X-start.X, dy = end.Y-start.Y;
            double length = Math.Sqrt(dx*dx+dy*dy);
            dx /= length;
            dy /= length;
            for (int j=0; j<length; j++)
            {
                int width = 0, bright = 0, near = 0;
                double px=X0+sign*(start.X+dx*j), py=Y0+sign*(start.Y+dy*j);
                for (int n=-4; n<=4; n++)
                {
                    int x = (int)Math.Round(px-dy*n);
                    int y = (int)Math.Round(py+dx*n);
                    var c = f.At<Vec3b>(y,x);
                    int b=c.Item0, g=c.Item1, r=c.Item2;
                    if (Math.Max(Math.Max(b,g),r)>135) width++;
                    bool signal = enemy ? r>=152 && r-g>=77 && r-b>=89 : r>=185 && g>=183 && b>=145;
                    if (Math.Abs(n)<=3 && r>=152) near++;
                    if (signal && Math.Abs(n)<=2 && !IsLandmark(x,y,sign,route)) bright++;
                }
                if (near is >= 1 and <= 4 && width <= 5 &&
                    Clash(f,(int)Math.Round(px),(int)Math.Round(py),dx,dy,enemy,out double move))
                {
                    var p = Project(Routes[line],sign*(px+dx*move-X0)*Scale,sign*(Y0-py-dy*move)*Scale);
                    contact.Add(sign==1 ? p.distance/p.length : 1-p.distance/p.length);
                }
                if (bright is >= 1 and <= 3 && width <= 4)
                {
                    var projected = Project(Routes[line],sign*(px-X0)*Scale,sign*(Y0-py)*Scale);
                    total = projected.length;
                    hits.Add(sign==1 ? projected.distance : total-projected.distance);
                }
            }
        }
        contact.Sort();
        if (enemy) contact.Reverse();
        for (int i=contact.Count-1; i>0; i--)
        {
            double gap = Math.Abs(contact[i]-contact[i-1]);
            if (gap > 0.018) continue;
            double mid=(contact[i]+contact[i-1])/2;
            return (enemy ? 1-mid : mid, true);
        }
        hits.Sort();
        if (enemy) hits.Reverse();
        for (int i = hits.Count-1; i >= 2; i--)
        {
            int rear = i;
            while (rear > 0 && Math.Abs(hits[i]-hits[rear-1]) <= 900) rear--;
            if (i - rear < 2 || Math.Abs(hits[i]-hits[rear]) < 2*Scale) continue;
            double mid = (hits[(i+rear)/2]+hits[(i+rear+1)/2])/(2*total);
            return (enemy ? 1-mid : mid, true);
        }
        return (0, false);
    }

    public MapObservation Read(Mat frame, bool obscured=false, int headerTeam=0)
    {
        bool valid = !obscured && Valid(frame);
        int team = valid ? Team(frame,headerTeam) : 0;
        var camp = new bool[Camps.Length];
        var mask = new bool[Camps.Length];
        var own = new double[3]; var enemy = new double[3];
        var ownOk = new bool[3]; var enemyOk = new bool[3];
        var buildings = new bool[3][]; var buildingMask = new bool[3][];
        for (int lane = 0; lane < 3; lane++)
        {
            buildings[lane] = new bool[4];
            buildingMask[lane] = new bool[4];
            if (team == 0) continue;
            int sign = team == 2 ? 1 : -1;
            int line = team == 2 ? lane : 2-lane;
            var route = Routes[line];
            var landmarks = new Point[6];
            for (int i=0; i<6; i++)
            {
                var p = route[team == 2 ? i : 5-i];
                landmarks[i] = Pixel(p.X,p.Y,sign);
            }
            ReadBuildings(frame, landmarks, line, buildings[lane], buildingMask[lane]);
            (own[lane],ownOk[lane]) = Wave(frame, line, sign, landmarks, false);
            (enemy[lane],enemyOk[lane]) = Wave(frame, line, sign, landmarks, true);
        }
        if (team != 0) ReadCamps(frame, team == 2 ? 1 : -1, camp, mask);
        else Array.Clear(missing);
        return new MapObservation(
            map_valid: valid, observer_team: team,
            lane_ids: team == 2 ? [1,4,6] : team == 3 ? [6,4,1] : [0,0,0],
            own_wave_progress: own, own_wave_progress_mask: ownOk,
            enemy_wave_progress: enemy, enemy_wave_progress_mask: enemyOk,
            camp_xy: Camps, camp_available: camp, camp_mask: mask,
            building_alive: buildings, building_mask: buildingMask);
    }
}
