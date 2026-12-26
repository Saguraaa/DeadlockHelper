using OpenCvSharp;
using DLAssistant.Core;

namespace DLAssistant.Vision;

public sealed record PlayerReading(int? HeroId, bool? Alive, int? RespawnSeconds,
    bool? Bar, bool? Visible, double? AlliedHealth, string? SoulsText,
    Marker? Marker, double[]? ObserverXy, double[]? WorldXy);

public sealed record Reading(double T,int Frame,bool Hud,bool Header,bool Shop,string? ClockText,
    int? ClockS,string? ClockSource,int? SelfSlot,PlayerReading[] Players,MapObservation Map)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Spectating { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SelfDetection { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ClockStatus { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public double? ClockAgeS { get; init; }
}

/// <summary>One instance per recording. Geometry is the standard uncropped 16:9 HUD.</summary>
public sealed class FrameReader(string directory):IDisposable
{
    private readonly HudReader hud=new();
    private readonly GameClock clock=new();
    private readonly MapReader map=new();
    private readonly IconReader icons=new(directory);
    public RosterReader Roster {get;}=new(directory);
    private NativeHud? native;
    private readonly NativeSoulsReader amounts=new();
    public void Dispose()
    {
        icons.Dispose();
        native?.Dispose();
    }

    public Reading Read(Mat raw,double t,int index)
    {
        if(raw.Empty() || raw.Type()!=MatType.CV_8UC3 || raw.Height<480 || Math.Abs(raw.Width*9-raw.Height*16)>20)
            throw new ArgumentException("Expected a 16:9 BGR frame at 480p or above.");
        using var scaled=new Mat();
        Mat f=raw;
        if(raw.Width!=854 || raw.Height!=480)
        {
            Cv2.Resize(raw,scaled,new Size(854,480),interpolation:InterpolationFlags.Area);
            f=scaled;
        }
        // 在统一的 854×480 坐标系检测顶栏与地图。商店或记分板遮挡画面时，跳过受影响的识别。
        int dy=TopStrip.Shift(f);
        bool shop=TopStrip.Shop(f);
        int teamBar=shop ? 0 : TopStrip.Team(f,dy);
        bool header=teamBar!=0;
        var observed=map.Read(f,!header || TopStrip.Scoreboard(f),teamBar);
        bool valid=header && observed.map_valid;
        if(header) Roster.Observe(f,dy,teamBar);
        var status=Enumerable.Range(0,12).Select(i=>header ?
            TopStrip.Read(hud,f,i,dy,Roster.Slots[i]?.Id) : SlotStatus.Missing).ToArray();
        bool hd=raw.Width==1920 && raw.Height==1080;
        // 经济数字和低血量时的细血条容易在缩放中丢失，1080p 输入可回到原图复核。
        if(hd && header)
        {
            for(int j=0;j<12;j++)
                status[j]=status[j] with {SoulsText=status[j].Alive==true ? amounts.Read(raw,j) : null};
            for(int j=6;j<12;j++)
                if(status[j].Alive==true)
                    status[j]=status[j] with {Bar=NativeHud.Bar(raw,j,dy)};
        }
        var positions=!valid ? new Marker?[12] :
            hd ? (native??=new NativeHud(directory)).Read(raw,Roster,status,t)
               : icons.Read(f,Roster,status,t);
        var players=new PlayerReading[12];
        for(int i=0;i<12;i++)
        {
            var s=status[i]; var point=positions[i];
            double[]? xy=null,world=null;
            if(point!=null)
            {
                var (x,y)=point is {NativeX:int px, NativeY:int py}
                    ? MapReader.World((px+.5)*854/1920-.5,(py+.5)*480/1080-.5)
                    : MapReader.World(point.X,point.Y);
                xy=[Math.Round(x,1),Math.Round(y,1)];
                int team=observed.observer_team;
                if(team!=0) world=team==2 ? xy : [-xy[0],-xy[1]];
            }
            // Public death is distinct from darkness. There is no enemy position
            // unless both the top bar and a matching icon can be measured.
            bool? visible=i<6 ? null : s.Alive==false ? false : s.Bar;
            players[i]=new(Roster.Slots[i]?.Id,s.Alive,s.RespawnSeconds,s.Bar,visible,
                s.AlliedHealth,s.SoulsText,point,xy,world);
        }
        string? text=header ? hud.Clock(f,raw) : null;
        var (gameSeconds,source)=clock.Update(t,text,header);
        return new(t,index,valid,header,shop,text,gameSeconds,source,Roster.Self,players,observed)
            { Spectating=header && dy!=0, ClockStatus=clock.Status, ClockAgeS=clock.AgeSeconds,
              SelfDetection=valid && hd ? native?.SelfDetection : null };
    }
}
