using System.Globalization;
using System.Text;
using DLAssistant.Core.Sessions;

namespace DLAssistant.Live.Diagnostics;

public static class DiagnosticReport
{
    public static string Build(IReadOnlyList<LogEntry> entries, int unreadable)
    {
        var text = new StringBuilder();
        void Line(string value = "") => text.AppendLine(value);
        var start = entries.FirstOrDefault(e => e.Kind == "start");
        var stop = entries.LastOrDefault(e => e.Kind == "stop");
        var segments = entries.Where(e => e.Segment > 0).GroupBy(e => e.Segment).OrderBy(g => g.Key).ToArray();
        var decisions = entries.Where(e => e.Kind == "decision").ToArray();
        var valid = decisions.Where(Valid).ToArray();
        var peak = valid.MaxBy(e => e.Probability);
        var warnings = decisions.Where(e => e.WarningId.HasValue).DistinctBy(e => (e.Segment, e.WarningId)).ToArray();
        var rendered = entries.Where(e => e.Kind == "render" && e.WarningId.HasValue)
            .Select(e => (e.Segment, e.WarningId)).ToHashSet();
        var unmatched = warnings.Where(e => !rendered.Contains((e.Segment, e.WarningId))).ToArray();
        int retries = entries.Count(e => e.Kind == "retry");
        int errors = entries.Count(e => e.Kind == "overlay_error");
        int valuesDrawn = entries.Count(e => e.Kind == "render" && e.Probability.HasValue);
        int above = valid.Count(e => e.Above == true);
        var header = decisions.Where(e => e.Header == true).ToArray();
        int missingClock = header.Count(e => e.ClockS == null);
        var missed = segments.Select(g => g.Max(e => e.Missed)).ToArray();

        Line("DLAssistant  ·  实时助手诊断摘要");
        if (DateTimeOffset.TryParse(start?.Reason, out var time)) Line($"启动时间  {time:yyyy-MM-dd HH:mm:ss zzz}");
        string model = start?.Model switch { RiskModels.A2 => "ST A2", RiskModels.A1 => "ST A1", _ => "—" };
        string level = start?.Sensitivity switch
        {
            "Sensitive" => "灵敏", "Standard" => "标准", "Conservative" => "保守", _ => "—"
        };
        Line($"模型 {model}  ·  {level}档  ·  连续达线 {Count(start?.Confirmations)} 次  ·  决策时限 {Count(start?.DeadlineMs)} ms");
        if (start == null) Line("缺少启动记录，部分设置无法确认。");
        if (entries.Any(e => e.Kind == "limit")) Line("本次日志已达到大小上限，之后的事件没有记录。");
        else if (stop == null) Line("未见停止记录。助手可能仍在运行，以下仅统计导出时已有的记录。");
        if (unreadable > 0 || stop?.Dropped > 0)
            Line($"日志不完整。无法读取 {unreadable} 条，记录时丢弃 {Count(stop?.Dropped)} 条。以下计数可能偏低。");

        Line();
        Line("全程统计");
        Line($"采集 {segments.Length} 段  ·  处理帧数 {Sum(segments.Select(g => g.Max(e => e.Received)))}" +
             $"  ·  缺帧记录 {entries.Count(e => e.Kind == "gap")} 条  ·  错过决策 {Sum(missed)} 次  ·  重试 {retries} 次");
        Line($"决策返回 {decisions.Length} 次  ·  有效预测 {valid.Length} 次  ·  达线 {above} 次" +
             $"  ·  最高风险 {(peak == null ? "—" : $"{peak.Probability:0.0%}（{When(peak)}）")}");
        Line($"预警触发 {warnings.Length} 次  ·  对应浮层绘制 {warnings.Length - unmatched.Length} 次  ·  浮层错误 {errors} 次");
        Line($"游戏浮层数值更新 {valuesDrawn} 次（仅统计数值或显示状态变化，不含开局反制卡）");
        if (decisions.Any(d => d.EnemyLife != null))
        {
            Line($"反制卡加载 {entries.Count(e => e.Kind == "advice_show")} 次  ·  同局恢复阵容 {entries.Count(e => e.Kind == "roster_restored")} 次  ·  本人阵亡或观战重置历史 {entries.Count(e => e.Kind == "history_reset")} 次");
            var wipes = valid.Where(e => e.EnemyLife == "DDDDDD").ToArray();
            var highest = wipes.MaxBy(e => e.Probability);
            Line($"有效预测中识别为敌方全灭 {wipes.Length} 次" +
                 (highest == null ? "" : $"，最高 30 秒风险 {highest.Probability:0.0%}（{When(highest)}）"));
            Line("敌方生死按顶栏从左到右排列，A 存活，D 阵亡，? 未知。不可见不等于阵亡。");
        }
        Line($"返回状态  等待对局 {State("Inactive")}  /  预热 {State("Warming")}  /  可评分 {State("Ready")}" +
             $"  /  缺测 {State("Missing")}  /  阵亡 {State("Dead")}");
        Line($"决策时识别到  顶栏 {decisions.Count(e => e.Header == true)} 次  /  本人 {decisions.Count(e => e.SelfHero != null)} 次" +
             $"  /  完整阵容 {decisions.Count(e => e.Known == 12)} 次  /  时钟 {decisions.Count(e => e.ClockS != null)} 次" +
             $"  /  小地图 {decisions.Count(e => e.MapValid == true)} 次");
        if (header.Any(e => e.ClockStatus != null))
            Line($"顶栏可见时  时钟直读 {header.Count(e => e.ClockSource == "ocr")} 次  /  短时推算 {header.Count(e => e.ClockSource == "estimate")} 次  /  无有效时钟 {missingClock} 次");
        Line($"可评分结果中有 {decisions.Count(e => e.State == "Ready" && e.Accepted == false)} 次未采用。浮层绘制只表示程序执行了绘制，无法确认玩家看见了提示。");
        Line($"耗时 P95（毫秒）  帧龄 {P95(e => e.AgeMs)}  /  HUD 识别 {P95(e => e.HudMs)}" +
             $"  /  管道往返 {P95(e => e.PipeMs)}  /  模型 {P95(e => e.ModelMs)}  /  决策总计 {P95(e => e.DecisionMs)}");

        Line();
        Line("建议先检查");
        if (missingClock >= 10 && missingClock > header.Length * .2)
            Line($"• 顶栏可见的 {header.Length} 次决策中有 {missingClock} 次缺少时钟，可能阻止预测。优先检查时钟读数与校验状态。");
        if (retries > 0) Line($"• 最近一次重试  {entries.Last(e => e.Kind == "retry").Reason}。请核对之后是否恢复采集。");
        if (valid.Length > 0 && valuesDrawn == 0 && warnings.Length == 0)
            Line("• 已有有效预测，未记录到浮层数值绘制。请检查是否正在展示开局反制卡，或在显示前切出了游戏。");
        if (decisions.Length == 0)
            Line(segments.Length == 0 ? "• 没有采集段。请检查游戏是否在前台、窗口尺寸和推理服务启动情况。"
                : "• 已进入采集阶段，但没有决策返回。请先检查帧数、缺帧记录和采集中断原因。");
        else if (valid.Length == 0)
            Line(State("Ready") > 0 ? "• 有可评分结果，未见有效概率。请核对返回时限、阵亡和观战状态。"
                : "• 没有可评分结果。请检查本人、12 名英雄、时钟、小地图及本人定位是否确认，历史是否连续积累约 30 秒。");
        else if (warnings.Length == 0)
            Line(above == 0 ? "• 已收到有效预测，未见达线记录。请对照最高风险和预警设置。"
                : "• 有达线记录但未触发。请按段检查连续达线次数，缺测或超时会打断连续确认。");
        else if (unmatched.Length == 0)
            Line("• 已记录有效预测、预警触发和对应绘制。若看不到提示，请检查游戏前台状态、悬浮球大小和不透明度。");
        if (errors > 0 || unmatched.Length > 0)
            Line("• 请核对预警时的浮层错误、窗口切换、采集中断和日志完整性。");
        if (unmatched.Length > 0)
            Line($"  未匹配到绘制的预警（最多列出 5 次）  {string.Join("、", unmatched.Take(5).Select(When))}");
        if (missed.Any(n => n > 0))
            Line("• 有决策错过时限。请对照缺帧时刻、帧龄和各阶段耗时，确认延迟发生在哪一步。");

        if (segments.Length == 0) return text.ToString();
        Line();
        Line("分段记录（每次重新连接会重新积累历史，— 表示无数据）");
        foreach (var group in segments)
        {
            var first = group.FirstOrDefault(e => e.Kind == "segment_start");
            string size = first is { Width: int w, Height: int h } ? $"{w}×{h}" : "—";
            string device = first?.Device?.ToLowerInvariant() switch { "cuda" => "CUDA", "cpu" => "CPU", _ => "—" };
            string? end = group.LastOrDefault(e => e.Kind == "segment_end")?.Reason;
            if (end is not ("失去前台" or "停止采集" or "窗口变化" or "顶栏消失" or "时钟回退" or "采集中断"))
                end = "未确认结束原因";
            var ids = group.Where(e => e.Kind == "decision" && e.WarningId.HasValue).Select(e => e.WarningId).Distinct().ToArray();
            Line($"第 {group.Key} 段  {size}  {device}  ·  处理帧数 {Count(group.Max(e => e.Received))}  ·  有效预测 {group.Count(Valid)}" +
                 $"  ·  错过决策 {Count(group.Max(e => e.Missed))}  ·  预警 {ids.Length}  ·  绘制 {ids.Count(id => rendered.Contains((group.Key, id)))}  ·  {end}");
        }
        return text.ToString();

        int State(string name) => decisions.Count(e => e.State == name);
        string P95(Func<LogEntry, double?> select)
        {
            var sorted = decisions.Select(select).OfType<double>().Where(double.IsFinite).Order().ToArray();
            return sorted.Length == 0 ? "—" : sorted[(int)Math.Ceiling(sorted.Length * .95) - 1].ToString("0.0", CultureInfo.InvariantCulture);
        }
    }

    private static bool Valid(LogEntry e) => e.Kind == "decision" && e.State == "Ready" &&
        e.Accepted == true && e.Probability is >= 0 and <= 1;
    private static string Count(int? value) => value?.ToString() ?? "—";
    private static string When(LogEntry e) => $"第 {e.Segment} 段第 {Count(e.Second)} 秒" +
        (e.ClockS is int s && s >= 0 ? $"，对局 {s / 60:00}:{s % 60:00}" : "");

    private static string Sum(IEnumerable<int?> values)
    {
        var counts = values.ToArray();
        if (counts.All(n => n == null)) return "—";
        return (counts.Contains(null) ? "至少 " : "") + counts.Sum(n => (long)n.GetValueOrDefault());
    }
}
