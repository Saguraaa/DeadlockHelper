using OpenCvSharp;

namespace DLAssistant.Vision;

/// <summary>1080p public HUD. The template is composited over the team's
/// disk before comparing its colour to the native centre of the marker.</summary>
internal sealed class NativeHud(string directory) : IDisposable
{
    private const int Left=1496,Top=645,Side=405;
    private readonly Dictionary<int,Mat[]> bank=[];
    private readonly (double time,Point pt)[] previous=new (double,Point)[12];
    public string? SelfDetection { get; private set; }
    private readonly Mat ring=Kernel(false),eye=Kernel(true);
    private readonly Mat work=new(Side,Side,MatType.CV_32FC1),output=new(),scores=new();
    private readonly float[] green=new float[Side*Side],red=new float[Side*Side],cream=new float[Side*Side];

    public static bool? Bar(Mat raw,int slot,int shift)
    {
        int count=0, paleRows=0;
        // Sample the slanted fill itself. Bright red portraits and costumes
        // are less saturated. A few edge pixels are inconclusive.
        for(int y=28;y<75;y++)
        {
            int cx=1104+(slot-6)*88+(int)Math.Round(26.7+(74-y)*.17);
            int run=0, widest=0;
            for(int x=cx-4;x<=cx+4;x++)
            {
                var p=raw.At<Vec3b>(y+(shift==0 ? 0 : 9),x);
                int red=p.Item2-Math.Max(p.Item0,p.Item1);
                if(red>=211) count++;
                // Some clients render the fill pink. Require a broad continuous
                // patch at the foot of the bar to exclude clothing higher up.
                if(y<63) continue;
                bool pale=p.Item2>=242 && red>=110 && Math.Min(p.Item0,p.Item1)>=80 &&
                          Math.Abs(p.Item0-p.Item1)<=15;
                run=pale ? run+1 : 0;
                widest=Math.Max(widest,run);
            }
            paleRows=widest>=4 ? paleRows+1 : 0;
            if(paleRows>=4) return true;
        }
        return count>=15 ? true : count<=2 ? false : null;
    }

    private static Mat Kernel(bool self)
    {
        int n=self?21:35;
        double[] radius=Enumerable.Range(0,n*n).Select(i=>
            Math.Sqrt(Math.Pow(i/n-n/2,2)+Math.Pow(i%n-n/2,2))).ToArray();
        float[] a=new float[n*n];
        void Add(double lo,double hi,float strength)
        {
            int count=radius.Count(r=>r>=lo && r<=hi);
            for(int i=0;i<a.Length;i++)
                if(radius[i]>=lo && radius[i]<=hi) a[i]+=strength/count;
        }
        if(self) {Add(4.4,8.4,1); Add(0,2.99,-.5f); Add(9,10,-.3f);}
        else {Add(10.6,13.1,1); Add(14.01,16.5,-.55f); Add(0,7.99,-.26f);}
        var k=new Mat(n,n,MatType.CV_32FC1);
        k.SetArray(a);
        return k;
    }

    private Mat[] Templates(Portrait p,bool opponent)
    {
        if(bank.TryGetValue(p.Id,out var images))return images;
        using var png=Cv2.ImRead(Path.Combine(directory,p.Asset+"_mm.png"),ImreadModes.Unchanged);
        int w=png.Width,h=png.Height;
        var bg=opponent ? new Vec3b(0,0,233) : new Vec3b(216,245,255);
        using var tinted=new Mat(h,w,MatType.CV_8UC3);
        for(int y=0;y<h;y++)
        for(int x=0;x<w;x++)
        {
            var pixel=png.At<Vec4b>(y,x);
            byte Blend(byte c,byte background)=>(byte)((c*pixel.Item3+background*(255-pixel.Item3)+127)/255);
            tinted.Set(y,x,new Vec3b(Blend(pixel.Item0,bg.Item0),Blend(pixel.Item1,bg.Item1),Blend(pixel.Item2,bg.Item2)));
        }
        Mat Resize(int n)
        {
            using var temp=new Mat();
            Cv2.Resize(tinted,temp,new Size(n,n),interpolation:InterpolationFlags.Area);
            using var center=new Mat(temp,new Rect(n/2-8,n/2-8,17,17));
            return center.Clone();
        }
        return bank[p.Id]=[Resize(21),Resize(22),Resize(23)];
    }

    private static Marker Position(int x,int y,double strength)
    {
        int px=x+Left,py=y+Top;
        return new((int)Math.Round((px+.5)*854/1920-.5),(int)Math.Round((py+.5)*480/1080-.5),
            Math.Round(strength,3),px,py);
    }

    public Marker?[] Read(Mat raw,RosterReader roster,SlotStatus[] status,double t)
    {
        Marker?[] result=new Marker?[12];
        SelfDetection = null;
        using var area=new Mat(raw,new Rect(Left,Top,Side,Side));
        area.GetArray(out Vec3b[] bgr);
        for(int i=0;i<bgr.Length;i++)
        {
            var p=bgr[i]; float b=p.Item0,g=p.Item1,r=p.Item2;
            red[i]=Math.Max(0,r-.5f*(b+g)-60);
            cream[i]=Math.Max(0,Math.Min(Math.Min(b*1.15f,g),r)-60);
            green[i]=Math.Max(0,g-1.4f*r-.55f*b-35);
        }
        if(roster.Self is int self && status[self].Alive==true)
        {
            work.SetArray(green);
            Cv2.Filter2D(work,output,MatType.CV_32FC1,eye);
            var last = previous[self];
            double elapsed = t - last.time;
            bool recent = last.time > 0 && elapsed is > 0 and <= .61;
            result[self] = FindEye(bgr, recent ? last.pt : null, elapsed);
            if (result[self] != null) SelfDetection = "ring";
            else
            {
                if (recent) result[self] = PartialEye(bgr, last.pt, elapsed);
                if (result[self] != null) SelfDetection = "partial_ring";
                else
                {
                    result[self] = CarrierEye(bgr, recent ? last.pt : null, elapsed, out bool blue);
                    SelfDetection = result[self] != null ? "ring_with_jar" :
                        blue ? "blue_without_ring" : "no_ring";
                }
            }
        }
        Find(false);
        Find(true);
        for(int j=0;j<12;j++)
        {
            if(result[j] is {NativeX:int x,NativeY:int y})
                previous[j]=(t,new(x-Left,y-Top));
            else if(status[j].Alive!=true || (j>=6 && status[j].Bar!=true)) previous[j]=default;
        }
        return result;

        void Find(bool opponent)
        {
            work.SetArray(opponent?red:cream);
            Cv2.Filter2D(work,output,MatType.CV_32FC1,ring);
            output.GetArray(out float[] response);
            List<(int slot,Marker marker)> matches=[];
            for(int index=15*Side;index<response.Length-15*Side;index++)
            {
                if(response[index]<(opponent?36:44))continue;
                int x=index%Side,y=index/Side;
                if(!Inside(x,y)||!Peak(response,index))continue;
                // Avoid repeated matches to hollow square structures.
                int lit=0;
                for(int dy=-4;dy<=4;dy++)
                for(int dx=-4;dx<=4;dx++)
                {
                    var p=bgr[index+Side*dy+dx];
                    if(p.Item0+p.Item1+p.Item2>105) lit++;
                }
                if(lit<18)continue;
                using var patch=new Mat(area,new Rect(x-11,y-11,23,23));
                int winner=-1;
                double best=0,second=0;
                Point pick=default;
                for(int j=opponent?6:0;j<(opponent?12:6);j++)
                {
                    if(roster.Slots[j] is not Portrait portrait || j==roster.Self)continue;
                    double score=0;
                    Point peak=default;
                    foreach(var template in Templates(portrait,opponent))
                    {
                        Cv2.MatchTemplate(patch,template,scores,TemplateMatchModes.CCoeffNormed);
                        Cv2.MinMaxLoc(scores,out _,out var fit,out _,out var loc);
                        if(fit>score){score=fit;peak=loc;}
                    }
                    var last=previous[j];
                    if(last.time>0 && t-last.time is >0 and <=.6)
                    {
                        double bound=9+(t-last.time)*52;
                        if(Math.Pow(x-last.pt.X,2)+Math.Pow(y-last.pt.Y,2)>bound*bound)continue;
                        score+=.055;
                    }
                    if(score>best){winner=j; second=best; best=score; pick=peak;}
                    else second=Math.Max(second,score);
                }
                if(winner<0 || best<.505 || best-second<.105 || status[winner].Alive!=true)continue;
                if(opponent && status[winner].Bar!=true)continue;
                matches.Add((winner,Position(x+pick.X-3,y+pick.Y-3,best)));
            }
            foreach(var (slot,m) in matches.OrderByDescending(c=>c.marker.Score))
            {
                if(result.Any(p=>p!=null && Math.Abs(p.X-m.X)<4 && Math.Abs(p.Y-m.Y)<4))continue;
                result[slot]??=m;
            }
        }
    }
    // Green map pings can outscore even an unobstructed eye. Check the
    // cream outline around the eye, and consider more than the global peak.
    private Marker? FindEye(Vec3b[] pixels, Point? recent, double elapsed)
    {
        if (recent is Point last)
        {
            int radius = (int)Math.Ceiling(7 + 50 * elapsed);
            int x = Math.Max(14, last.X - radius), y = Math.Max(14, last.Y - radius);
            using var nearby = new Mat(output, new Rect(x, y,
                Math.Min(Side - 14, last.X + radius + 1) - x,
                Math.Min(Side - 14, last.Y + radius + 1) - y));
            Cv2.MinMaxLoc(nearby, out _, out double score, out _, out var peak);
            if (score >= 38 && Inside(x + peak.X, y + peak.Y) &&
                Outline(pixels, x + peak.X, y + peak.Y) >= 5)
                return Position(x + peak.X, y + peak.Y, score);
        }
        for (int attempt = 0; attempt < 5; attempt++)
        {
            Cv2.MinMaxLoc(output, out _, out double score, out _, out var peak);
            if (score < 38) break;
            if (Inside(peak.X, peak.Y) && Outline(pixels, peak.X, peak.Y) >= 8)
                return Position(peak.X, peak.Y, score);
            Cv2.Circle(output, peak, 10, Scalar.Black, -1);
        }
        return null;
    }

    private static int Outline(Vec3b[] pixels, int x, int y)
    {
        int count = 0, center = y * Side + x;
        foreach (var ray in OutlineRays)
        foreach (int offset in ray)
        {
            var p = pixels[center + offset];
            if (p.Item1 < 96 || p.Item2 < 104 || p.Item2 - p.Item0 <= 10 || p.Item1 - p.Item2 >= 40) continue;
            count++;
            break;
        }
        return count;
    }

    private static readonly int[][] OutlineRays = Enumerable.Range(0,16).Select(i =>
        Enumerable.Range(9,5).Select(r => (int)Math.Round(r * Math.Sin(i * Math.PI / 8)) * Side +
                                         (int)Math.Round(r * Math.Cos(i * Math.PI / 8))).ToArray()).ToArray();

    // A carried jar can cover the lower-right of the eye. A red ping can
    // tint its dark centre. Require fresh arcs around a dark pupil near the
    // previous detection. A jar by itself is never a position measurement.
    private static Marker? PartialEye(Vec3b[] pixels, Point origin, double elapsed)
    {
        int radius = (int)Math.Ceiling(7 + 50 * elapsed);
        Point best = default;
        int score = 0, other = 0;
        for (int y = origin.Y - radius; y <= origin.Y + radius; y++)
        for (int x = origin.X - radius; x <= origin.X + radius; x++)
        {
            if (!Inside(x,y)) continue;
            int center = y * Side + x;
            var p = pixels[center];
            if (p.Item1 > 80 || p.Item0 > 85) continue;
            int arcs = 0, greenArcs = 0, dark = 0;
            foreach (var (offset, pupil) in EyeOffsets)
            {
                var edge = pixels[center + offset];
                var inner = pixels[center + pupil];
                if (inner.Item1 < 80 && inner.Item0 < 85) dark++;
                if (edge.Item1 < 125 || edge.Item1 - edge.Item0 < 58) continue;
                arcs++;
                if (edge.Item1 - edge.Item2 > 28) greenArcs++;
            }
            if (dark < 10 || arcs < 9 || greenArcs < 5 && (arcs < 14 || p.Item2 < 85)) continue;
            int candidate = arcs + greenArcs + dark;
            bool distinct = Math.Abs(x - best.X) > 6 || Math.Abs(y - best.Y) > 6;
            if (candidate > score)
            {
                if (distinct) other = score;
                best = new Point(x,y);
                score = candidate;
            }
            else if (distinct) other = Math.Max(other, candidate);
        }
        return score - other >= 4 ? Position(best.X,best.Y,score) : null;
    }

    // The carried icon and its glow can cover the pupil as well as the rim.
    // Look for a blue body near a curved green rim. Fit the eye centre from
    // exposed radial edges, never from the jar centroid or a previous frame.
    private static Marker? CarrierEye(Vec3b[] pixels, Point? recent, double elapsed, out bool blue)
    {
        blue = false;
        Point best = default;
        int score = 0, other = 0;
        // A distant ping over a blue lane marker also resembles a jar.
        // Restrict uncertain fits to plausible movement while tracking.
        int radius = recent.HasValue ? (int)Math.Ceiling(7 + 50 * elapsed) : Side;
        var origin = recent.GetValueOrDefault();
        for (int y = Math.Max(14, origin.Y - radius); y <= Math.Min(Side - 15, origin.Y + radius); y++)
        for (int x = Math.Max(14, origin.X - radius); x <= Math.Min(Side - 15, origin.X + radius); x++)
        {
            int c = y * Side + x;
            if (!Inside(x, y) || !NearJar(pixels, c)) continue;
            blue = true;
            int candidate = 0;
            foreach (var offsets in CarrierRings)
            {
                int rim = 0, contrast = 0, outer = 0, span = 0, bright = 0;
                foreach (var (inner, edge, beyond, quadrant) in offsets)
                {
                    var p = pixels[c + edge];
                    if (p.Item1 < 145 || p.Item1 - p.Item2 < 62 || p.Item1 - p.Item0 < 43) continue;
                    rim++;
                    if (p.Item1 >= 190 && p.Item1 - p.Item0 >= 68) bright++;
                    var a = pixels[c + inner];
                    var b = pixels[c + beyond];
                    if (p.Item1 - a.Item1 >= 72 && a.Item1 <= 136 && a.Item0 <= 140) contrast++;
                    if (p.Item1 - b.Item1 >= 55 || b.Item2 - p.Item2 >= 70) outer++;
                    span |= quadrant;
                }
                if (rim < 5 || outer < 4 || (span & (span-1)) == 0) continue;
                // With a lit cap over the pupil, require stronger edge colour
                // and an outer boundary on every exposed arc.
                if (contrast < 4 && !(contrast >= 2 && bright >= 4 && outer == rim)) continue;
                candidate = Math.Max(candidate, rim + contrast * 2 + outer);
            }
            if (candidate == 0 || (candidate < 22 && Outline(pixels, x, y) < 4)) continue;
            bool distinct = Math.Abs(x - best.X) > 6 || Math.Abs(y - best.Y) > 6;
            if (candidate > score)
            {
                if (distinct) other = score;
                best = new Point(x,y);
                score = candidate;
            }
            else if (distinct) other = Math.Max(other, candidate);
        }
        return score - other >= 4 ? Position(best.X, best.Y, score) : null;
    }

    private static bool NearJar(Vec3b[] pixels, int center)
    {
        static bool Cyan(Vec3b p) => p.Item0 >= 56 && p.Item1 >= 40 &&
            p.Item0 + 25 >= p.Item1 && Math.Min(p.Item0, p.Item1) - p.Item2 >= 35;
        // The minimap may be inverted. Neither the brightest pixel nor
        // the cap-to-base brightness difference is stable during pulsing.
        for (int sign = -1; sign <= 1; sign += 2)
        {
            int p = center + sign * (9*Side + 8);
            if (!Cyan(pixels[p])) continue;
            if (Cyan(pixels[p-2]) && Cyan(pixels[p+2]) &&
                Cyan(pixels[p-5*Side]) && Cyan(pixels[p+5*Side])) return true;
        }
        return false;
    }

    private static readonly (int Inner, int Edge, int Beyond, int Quadrant)[][] CarrierRings =
        new[] {5.5, 6.5, 7.5, 8.5}.Select(r => Enumerable.Range(0,16).Select(i =>
        {
            int Offset(double radius) => (int)Math.Round(radius * Math.Sin(i * Math.PI / 8)) * Side +
                                         (int)Math.Round(radius * Math.Cos(i * Math.PI / 8));
            return (Offset(r * .39), Offset(r), Offset(r * 1.53), 1 << (i / 4));
        }).ToArray()).ToArray();

    private static readonly (int Rim, int Pupil)[] EyeOffsets = Enumerable.Range(0,16).Select(i =>
    {
        int Offset(int r) => (int)Math.Round(r * Math.Sin(i * Math.PI / 8)) * Side +
                             (int)Math.Round(r * Math.Cos(i * Math.PI / 8));
        return (Offset(6), Offset(2));
    }).ToArray();

    private static bool Inside(int x,int y)=>x>=14 && x<Side-14 && y>=14 && y<Side-14 &&
        (x-202)*(x-202)+(y-208)*(y-208)<193*193;
    private static bool Peak(float[] arr,int i)
    {
        for(int dy=-9;dy<=9;dy++)
        for(int dx=-9;dx<=9;dx++)
            if(arr[i+Side*dy+dx]>arr[i])return false;
        return true;
    }
    public void Dispose()
    {
        foreach(var images in bank.Values)foreach(var m in images)m.Dispose();
        eye.Dispose();ring.Dispose();work.Dispose();output.Dispose();scores.Dispose();
    }
}
