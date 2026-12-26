namespace DLAssistant.Vision;

/// <summary>Carry only confirmed identities across short capture interruptions.</summary>
public sealed class MatchRoster
{
    private Portrait[]? saved;
    private int self, team, clock;
    private uint pid;
    private TimeSpan updated;

    public void Clear() => saved = null;

    // The current reader has independently confirmed its visible slots.
    // Fill holes for the next read so markers and identities always agree.
    public int Observe(Portrait?[] slots, int? player, int side, int? seconds, uint process, TimeSpan now)
    {
        if (slots.Length != 12 || side is not (2 or 3) || seconds is not int time ||
            player is not (>= 0 and < 6) || slots[player.Value] == null) return 0;
        int count = 0;
        for (int i = 0; i < slots.Length; i++)
        {
            if (slots[i] is not { } current) continue;
            count++;
            if (saved != null && saved[i].Id != current.Id) Clear();
        }
        var elapsed = (now - updated).TotalSeconds;
        if (process != pid || player != self || side != team || time < clock ||
            elapsed is < 0 or > 180 || time - clock > elapsed + 4) Clear();
        if (count < 12)
        {
            if (saved == null || count < 8) return 0;
            for (int i = 0; i < slots.Length; i++) slots[i] ??= saved[i];
        }
        saved ??= slots.Select(slot => slot!).ToArray();
        (self, team, clock, pid, updated) = (player.Value, side, time, process, now);
        return 12 - count;
    }
}
