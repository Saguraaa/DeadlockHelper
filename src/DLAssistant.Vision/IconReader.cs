using OpenCvSharp;

namespace DLAssistant.Vision;

public sealed record Marker(int X, int Y, double Score,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? NativeX=null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? NativeY=null);

/// <summary>Find markers in a single map crop. No replay coordinates or future frames.</summary>
internal sealed class IconReader(string directory) : IDisposable
{
    private const int Left=664, Top=289, W=182, H=179;
    private readonly record struct Sample(int Offset, double Light);
    private readonly Dictionary<int, List<Sample[]>> icons = [];
    private readonly (double t, Marker? point)[] recent=new (double, Marker?)[12];
    private readonly Mat eyeKernel=Kernel(true), borderKernel=Kernel(false);
    private readonly Mat eye=new(H,W,MatType.CV_32FC1), light=new(H,W,MatType.CV_32FC1),
                         red=new(H,W,MatType.CV_32FC1), output=new();
    private readonly float[] greens=new float[W*H], whites=new float[W*H], reds=new float[W*H];
    private readonly double[] gray=new double[W*H];

    public void Dispose()
    {
        eyeKernel.Dispose(); borderKernel.Dispose();
        eye.Dispose(); light.Dispose(); red.Dispose(); output.Dispose();
    }

    private static Mat Kernel(bool eye)
    {
        int size=eye?9:15;
        float[] pixels=new float[size*size];
        double[] radius=Enumerable.Range(0,size*size).Select(i =>
            Math.Sqrt(Math.Pow(i/size-size/2,2)+Math.Pow(i%size-size/2,2))).ToArray();
        void Add(double min,double max,float weight)
        {
            int n=radius.Count(r=>r>=min && r<=max);
            for(int i=0;i<pixels.Length;i++)
                if(radius[i]>=min && radius[i]<=max) pixels[i]+=weight/n;
        }
        if(eye) { Add(1.9,3.65,1); Add(0,1.35,-.35f); }
        else { Add(4.6,5.8,1); Add(6.2,7.3,-.54f); Add(0,3.8,-.22f); }
        var k=new Mat(size,size,MatType.CV_32FC1);
        k.SetArray(pixels);
        return k;
    }

    private List<Sample[]> Icon(Portrait p,bool enemy)
    {
        if(icons.TryGetValue(p.Id,out var bank)) return bank;
        bank=[];
        using var png=Cv2.ImRead(Path.Combine(directory,p.Asset+"_mm.png"),ImreadModes.Unchanged);
        if (png.Empty() || png.Channels()!=4) throw new InvalidDataException(p.Asset);
        // Transparent pixels reveal the team-coloured disk, never black.
        int height=png.Rows,width=png.Cols;
        using var disk=new Mat(height,width,MatType.CV_32FC1);
        for(int y=0;y<height;y++)
        for(int x=0;x<width;x++)
        {
            var pixel=png.At<Vec4b>(y,x);
            double alpha=pixel.Item3/255d;
            double value=.114*pixel.Item0+.587*pixel.Item1+.299*pixel.Item2;
            disk.Set(y,x,(float)(alpha*value+(1-alpha)*(enemy ? 70 : 224)));
        }
        using var img=new Mat();
        foreach(int size in new[]{9,10,11,12})
        {
            Cv2.Resize(disk,img,new Size(size,size),interpolation:InterpolationFlags.Area);
            var samples=new List<Sample>();
            for(int y=0;y<size;y++)
            for(int x=0;x<size;x++)
            {
                if(Math.Pow(x-(size-1)*.5,2)+Math.Pow(y-(size-1)*.5,2)>4.35*4.35) continue;
                samples.Add(new((y-size/2)*W+x-size/2,img.At<float>(y,x)));
            }
            if(samples.Count>=20) bank.Add(samples.ToArray());
        }
        return icons[p.Id]=bank;
    }

    private double Similarity(int center,Portrait p,bool enemy)
    {
        double best=-1;
        foreach(var icon in Icon(p,enemy))
        for(int dy=-1;dy<=1;dy++)
        for(int dx=-1;dx<=1;dx++)
        {
            double a=0,b=0,aa=0,bb=0,ab=0;
            int offset=center+dy*W+dx;
            foreach(var s in icon)
            {
                double v=gray[offset+s.Offset], u=s.Light;
                a+=v; b+=u; aa+=v*v; bb+=u*u; ab+=u*v;
            }
            double n=icon.Length, variance=n*aa-a*a;
            if(variance<16*16*n*n) continue;
            best=Math.Max(best,(n*ab-a*b)/Math.Sqrt(Math.Max(1,variance*(n*bb-b*b))));
        }
        return best;
    }

    private static bool OnMap(int x,int y) =>
        (x-755)*(x-755)+(y-379)*(y-379)<85*85 && x>=Left+7 && x<Left+W-7 && y>=Top+7 && y<Top+H-7;

    public Marker?[] Read(Mat f, RosterReader roster,SlotStatus[] statuses,double time)
    {
        Marker?[] result=new Marker?[12];
        using var part=new Mat(f,new Rect(Left,Top,W,H));
        part.GetArray(out Vec3b[] pixels);
        for(int i=0;i<pixels.Length;i++)
        {
            var p=pixels[i];
            float b=p.Item0,g=p.Item1,r=p.Item2;
            greens[i]=Math.Max(0,g-r*1.65f-b*.7f-42);
            whites[i]=Math.Min(.28f*b+.72f*g,r);
            reds[i]=Math.Max(0,r-.6f*b-.4f*g);
            gray[i]=.114*b+.587*g+.299*r;
        }
        if(roster.Self is int self && statuses[self].Alive==true)
        {
            eye.SetArray(greens);
            Cv2.Filter2D(eye,output,MatType.CV_32FC1,eyeKernel);
            Cv2.MinMaxLoc(output,out _,out var score,out _,out var loc);
            int x=loc.X+Left,y=loc.Y+Top;
            if(score>=19 && OnMap(x,y)) result[self]=new(x,y,Math.Round(score,2));
        }

        light.SetArray(whites); red.SetArray(reds);
        Find(light,false); Find(red,true);
        for(int i=0;i<12;i++)
        {
            if(statuses[i].Alive!=true || (i>=6 && statuses[i].Bar!=true)) recent[i]=default;
            else if(result[i]!=null) recent[i]=(time,result[i]);
        }
        return result;

        void Find(Mat channel,bool enemy)
        {
            Cv2.Filter2D(channel,output,MatType.CV_32FC1,borderKernel);
            output.GetArray(out float[] scores);
            List<(int slot, Marker match)> candidates=[];
            for(int i=7*W;i<scores.Length-7*W;i++)
            {
                if(scores[i]<(enemy?43:60)) continue;
                int x=i%W+Left, y=i/W+Top;
                if(!OnMap(x,y) || !Peak(scores,i)) continue;
                // Reject the fixed bases, and hollow diamonds with a dark core.
                if ((y<311 && Math.Abs(x-765)<15) || (y>447 && Math.Abs(x-745)<15 && scores[i]<95)) continue;
                double center=0;
                for(int dy=-2;dy<=2;dy++)
                for(int dx=-2;dx<=2;dx++) center+=gray[i+dy*W+dx];
                if(center<25*40) continue;
                int winner=-1;
                double best=0,second=0;
                for(int slot=enemy?6:0;slot<(enemy?12:6);slot++)
                {
                    if(slot==roster.Self || roster.Slots[slot] is not Portrait hero) continue;
                    double fit=Similarity(i,hero,enemy);
                    var (seen,prev)=recent[slot];
                    double age=time-seen;
                    if (prev!=null && age is >0 and <=.6)
                    {
                        double distance=Math.Sqrt(Math.Pow(prev.X-x,2)+Math.Pow(prev.Y-y,2));
                        if (distance<=4+age*24) fit+=.065;
                        else continue;
                    }
                    if(fit>best) {second=best; best=fit; winner=slot;}
                    else if(fit>second) second=fit;
                }
                if(winner<0 || best<(enemy?.76:.695) || best-second<.075 || statuses[winner].Alive!=true) continue;
                if(enemy && statuses[winner].Bar!=true) continue;
                candidates.Add((winner,new(x,y,Math.Round(best,3))));
            }
            foreach(var (slot,match) in candidates.OrderByDescending(c=>c.match.Score))
            {
                if(result.Any(m=>m!=null && Math.Abs(m.X-match.X)<4 && Math.Abs(m.Y-match.Y)<4)) continue;
                result[slot]??=match;
            }
        }
    }

    private static bool Peak(float[] map,int i)
    {
        for (int y=-4;y<=4;y++)
        for (int x=-4;x<=4;x++)
            if(map[i+y*W+x]>map[i]) return false;
        return true;
    }
}
