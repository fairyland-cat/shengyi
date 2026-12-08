using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Shengyi;

// 0.15.0 · replay the delta log in O(n + ops) instead of O(n * ops).
// The old path called IndexOfId() for every record, so a 500-record journal against 50 000 cards
// meant 12.5 million string comparisons on every startup. A linked list plus an id -> node map
// keeps insert/remove/move O(1); the final order is materialised once at the end.
//
// Semantics are deliberately identical to the previous loop:
//   clear            empties everything
//   add/update       replaces in place when the Id exists, otherwise inserts at the head
//   remove           deletes the node when the Id exists, otherwise no-op
//   bump             moves to the head only when it is not already first
//   bad JSON         skipped, reported through onBad
// When a base list contains duplicate Ids, the first occurrence wins - the same node IndexOfId()
// would have found.
static class JournalReplay
{
    public static int Apply(IEnumerable<string> records, IReadOnlyList<ClipItem> baseItems,
                            List<ClipItem> result, Action<JsonException>? onBad = null)
    {
        var list = new LinkedList<ClipItem>();
        var byId = new Dictionary<string, LinkedListNode<ClipItem>>(StringComparer.Ordinal);
        foreach (var item in baseItems)
        {
            var node = list.AddLast(item);
            if (!string.IsNullOrEmpty(item.Id)) byId.TryAdd(item.Id, node);
        }

        int applied = 0;
        foreach (var json in records)
        {
            JournalRecord? rec;
            try { rec = JsonSerializer.Deserialize<JournalRecord>(json); }
            catch (JsonException je) { onBad?.Invoke(je); continue; }
            if (rec == null) continue;

            if (rec.Op == "clear")
            {
                list.Clear();
                byId.Clear();
                applied++;
                continue;
            }

            if (rec.Op is "add" or "update" && rec.Item != null)
            {
                if (!string.IsNullOrEmpty(rec.Item.Id) && byId.TryGetValue(rec.Item.Id, out var node))
                    node.Value = rec.Item;                       // in-place replacement, order kept
                else
                {
                    var head = list.AddFirst(rec.Item);
                    if (!string.IsNullOrEmpty(rec.Item.Id)) byId[rec.Item.Id] = head;
                }
                applied++;
                continue;
            }

            if (rec.Id is null || !byId.TryGetValue(rec.Id, out var found)) continue;

            if (rec.Op == "remove")
            {
                list.Remove(found);
                byId.Remove(rec.Id);
                applied++;
            }
            else if (rec.Op == "bump" && found != list.First)
            {
                list.Remove(found);
                list.AddFirst(found);
                applied++;
            }
        }

        result.Clear();
        foreach (var item in list) result.Add(item);
        return applied;
    }
}
