using System;
using System.Collections.Generic;

namespace Shengyi;

// 0.17.0 · opt-in cold-history archive policy. Pure logic only (no filesystem, no WPF) so the
// eligibility rule can be asserted directly in _verify. Archive is OFF by default: an upgrade
// behaves exactly like 0.16.0 until the user turns it on.
//
// A card is cold when BOTH its capture time and its last use predate the threshold, and it is
// neither pinned nor a sticky note. UseTimes is trimmed to 90 days by ClipStore, so a card that
// has not been used inside that window falls back to its capture time alone.
static class Archive
{
    public const int DefaultAfterDays = 90;
    public const int MinAfterDays = 7;
    public const int MaxAfterDays = 3650;

    public static int ClampDays(int days) => Math.Clamp(days, MinAfterDays, MaxAfterDays);

    /// <summary>True when a card may be moved out of the hot snapshot into archive.json.</summary>
    public static bool Eligible(ClipItem item, DateTime now, int afterDays)
    {
        if (item.IsFront) return false; // pinned cards and sticky notes are never archived
        var cutoff = now.AddDays(-ClampDays(afterDays));
        if (item.Time >= cutoff) return false;
        long last = item.LastUsedMs;
        if (last > 0)
        {
            long cutoffUtc = new DateTimeOffset(cutoff.ToUniversalTime(), TimeSpan.Zero).ToUnixTimeMilliseconds();
            if (last >= cutoffUtc) return false;
        }
        return true;
    }

    /// <summary>Cards eligible for archiving, in their original (newest-first) order.</summary>
    public static List<ClipItem> Select(IEnumerable<ClipItem> items, DateTime now, int afterDays)
    {
        var cold = new List<ClipItem>();
        foreach (var item in items) if (Eligible(item, now, afterDays)) cold.Add(item);
        return cold;
    }
}
