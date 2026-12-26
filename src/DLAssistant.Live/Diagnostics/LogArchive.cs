using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DLAssistant.Live.Diagnostics;

/// <summary>A fixed snapshot, so the ZIP matches the preview even during a live session.</summary>
public sealed class LogArchive
{
    internal const int MaxBytes = 32 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private readonly List<LogEntry> entries;
    public string Report { get; }

    private LogArchive(List<LogEntry> entries, int unreadable)
    {
        this.entries = entries;
        Report = DiagnosticReport.Build(entries, unreadable);
    }

    internal static string Encode(LogEntry entry) => JsonSerializer.Serialize(entry, Json);

    public static LogArchive Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long size = file.Length;
        if (size > MaxBytes) throw new InvalidDataException("日志超出大小限制。");
        var bytes = new byte[(int)size];
        file.ReadExactly(bytes);
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8);
        var entries = new List<LogEntry>();
        int unreadable = 0;
        while (reader.ReadLine() is string line)
        {
            try
            {
                if (JsonSerializer.Deserialize<LogEntry>(line, Json) is { Kind.Length: > 0 } item)
                    entries.Add(item);
                else unreadable++;
            }
            catch (JsonException) { unreadable++; }
        }
        if (entries.Count == 0 || entries[0].Kind != "start")
            throw new InvalidDataException("尚未读到日志开头，请稍后重试。");
        return new(entries, unreadable);
    }

    public void Save(string destination)
    {
        if (!Path.GetExtension(destination).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择 .zip 文件。");
        string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                using (var summary = new StreamWriter(zip.CreateEntry("诊断摘要.txt").Open(), Encoding.UTF8))
                    summary.Write(Report);
                using (var csv = new StreamWriter(zip.CreateEntry("decisions.csv").Open(), Encoding.UTF8))
                {
                    csv.WriteLine("启动后毫秒,采集段,段内秒,对局秒,状态,是否采纳,说明,历史帧,本人英雄ID,已知英雄数,小地图有效,可见敌人数,已定位敌人数,兵线数,营地数,帧龄ms,HUD耗时ms,管道耗时ms,模型耗时ms,决策总耗时ms,累计错过,原始分数,30秒风险概率(0到1),是否达线,悬浮球状态,新预警编号,时钟原始读数,时钟来源,校验状态,距上次确认秒数,顶栏敌方生死,决策敌方生死,敌方阵亡数,敌方生死未知数,本人存活,本人标记,本人位置有效,本人定位方式");
                    foreach (var e in entries.Where(e => e.Kind == "decision"))
                    {
                        object?[] fields = [e.Ms, e.Segment, e.Second, e.ClockS, e.State, e.Accepted, e.Reason,
                            e.Samples, e.SelfHero, e.Known, e.MapValid, e.VisibleEnemies, e.LocatedEnemies, e.Fronts,
                            e.Camps, e.AgeMs, e.HudMs, e.PipeMs, e.ModelMs, e.DecisionMs, e.Missed, e.Score,
                            e.Probability, e.Above, e.Badge, e.WarningId, e.ClockText, e.ClockSource, e.ClockStatus, e.ClockAgeS,
                            e.HudEnemyLife, e.EnemyLife, e.DeadEnemies, e.UnknownEnemies, e.SelfAlive, e.SelfMarker,
                            e.SelfPosition, e.SelfDetection];
                        csv.WriteLine(string.Join(",", fields.Select(Csv)));
                    }
                }
                using var json = new StreamWriter(zip.CreateEntry("events.jsonl").Open(), new UTF8Encoding(false));
                foreach (var e in entries) json.WriteLine(Encode(e));
            }
            File.Move(temp, destination, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static string Csv(object? value)
    {
        if (value is not string text) return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        // Escape formula prefixes even for manually edited logs.
        if (text.TrimStart() is [ '=' or '+' or '-' or '@', .. ]) text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}
