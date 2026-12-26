using OpenCvSharp;

namespace DLAssistant.Vision;

public sealed record SlotStatus(bool? Alive, int? RespawnSeconds, bool? Bar, double? AlliedHealth, string? SoulsText)
{
    public static readonly SlotStatus Missing = new(null,null,null,null,null);
}

internal static class TopStrip
{
    public static int Shift(Mat f)
    {
        int orange = 0, blue = 0;
        for (int x=130;x<720;x+=20)
        {
            var p=f.At<Vec3b>(0,x);
            if (p.Item2>205 && (p.Item1<170 || p.Item1<215 && p.Item0<45)) orange++;
            // The spectator ribbon follows the allied team colour. Require
            // the lower edge to distinguish it from a clear blue sky.
            var q=f.At<Vec3b>(6,x);
            if (p.Item0>190 && p.Item0-p.Item2>65 && p.Item1 is >90 and <215 &&
                Math.Abs(q.Item1-p.Item1)+Math.Abs(q.Item2-p.Item2)>30) blue++;
        }
        return orange>=25 || blue>=22 ? 4 : 0;
    }

    // Allies always occupy the left six slots. The bar colours, not the
    // slot order, swap between Amber Hand (2) and Sapphire Flame (3).
    public static int Team(Mat f,int dy)
    {
        int amber=0, sapphire=0;
        for(int y=22+dy;y<34+dy;y+=2)
        for(int x=382;x<403;x+=2)
        {
            var p=f.At<Vec3b>(y,x);
            var q=f.At<Vec3b>(y,853-x);
            if (p.Item2-p.Item0>95 && p.Item1>50 && q.Item0-q.Item2>60 && q.Item1>60) amber++;
            if (q.Item2-q.Item0>95 && q.Item1>50 && p.Item0-p.Item2>60 && p.Item1>60) sapphire++;
        }
        return amber>=30 && sapphire<15 ? 2 : sapphire>=30 && amber<15 ? 3 : 0;
    }

    public static bool Shop(Mat f)
    {
        int cyan=0;
        for(int x=260;x<745;x+=4)
        {
            var p=f.At<Vec3b>(14,x);
            if(p.Item0>135 && p.Item1>120 && p.Item0-p.Item2>90) cyan++;
        }
        return cyan>70;
    }

    public static bool Scoreboard(Mat f)
    {
        int fields=0;
        for(int i=0;i<12;i++)
        {
            int mid=RosterReader.Center(i),ink=0;
            for(int x=mid-10;x<mid+10;x++)
            for(int y=106;y<115;y++)
            {
                var p=f.At<Vec3b>(y,x);
                if(Math.Min(p.Item0,Math.Min(p.Item1,p.Item2))>115) ink++;
            }
            if (ink is >=14 and <75) fields++;
        }
        return fields>=9;
    }

    internal static SlotStatus Read(HudReader reader, Mat frame, int slot, int dy, int? hero)
    {
        int cx=RosterReader.Center(slot), red=0, green=0, chroma=0;
        // Red glyph over a grey portrait, also when the digits themselves cannot be read.
        for(int y=22+dy;y<32+dy;y++)
        for(int x=cx-9;x<cx+7;x++)
        {
            var p=frame.At<Vec3b>(y,x);
            if (p.Item2-Math.Max(p.Item1,p.Item0)>80) red++;
            green+=p.Item1;
            var q=frame.At<Vec3b>(y-11,x);
            chroma+=Math.Max(q.Item2,Math.Max(q.Item0,q.Item1))-Math.Min(q.Item2,Math.Min(q.Item0,q.Item1));
        }
        int critical=0,banner=0;
        for(int x=cx-13;x<=cx+13;x++)
        {
            var p=frame.At<Vec3b>(38+dy,x);
            if (p.Item2>152 && p.Item2-p.Item0>65) critical++;
            var q=frame.At<Vec3b>(20+dy,x);
            if (q.Item2>180 && q.Item1>127 && q.Item0<88) banner++;
        }
        bool dead=critical<12 && red>=30 &&
            ((green<160*44 && (red>=55 || chroma<160*31)) || (banner>15 && green<160*95));
        bool ambiguous=!dead && red>=24 && green<160*44 && chroma<160*32;
        if (dead) return new(false,reader.Respawn(frame,slot),false,null,null);
        if (ambiguous) return SlotStatus.Missing;
        var health=reader.Health(frame,slot);
        bool? bar=slot<6 ? null : EnemyBar(frame,cx,dy,hero,health);
        return new(true,null,bar,slot<6 ? health : null,reader.Souls(frame,slot));
    }

    // Measure the inclined *outer* red strip. The card itself may stay bright
    // under fog. Drifter's collar and Billy's flame can touch the inner edge.
    private static bool? EnemyBar(Mat f,int x0,int dy,int? hero,double? fraction)
    {
        int run=0, best=0, strong=0;
        for (int i=0;i<21;i++)
        {
            int peak=0;
            int x=x0+(int)Math.Round(12.1+.12*i);
            for (int j=-1;j<=2;j++)
            {
                var p=f.At<Vec3b>(32+dy-i,x+j);
                peak=Math.Max(peak,p.Item2-Math.Max(p.Item0,p.Item1));
            }
            if (peak>208) strong++;
            run=peak>=147 ? run+1 : 0;
            best=Math.Max(best,run);
        }
        if (hero==64 && strong<2) return best>=8 ? null : false;
        if (best>=4 && (strong>=2 || fraction.HasValue)) return true;
        if (best>=2 || fraction.HasValue) return null;
        return false;
    }
}
