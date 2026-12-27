using System;
using System.Collections.Generic;

namespace Shengyi;

// In-memory full-text index over the clipboard history. No database, no native dependency:
// clips.json stays the single source of truth and this is a rebuildable, disposable index.
//
// Each card is normalised into one lower-cased string containing its visible words, its metadata
// (source app, formats, tags, content type), the full pinyin of any Chinese text, its pinyin
// initials and alternative ü/v spellings. A trigram posting list narrows long queries down to a
// handful of candidates; the final check is always a real substring test, so a match can never be
// lost. Cards longer than GramLimit get a fallback full scan to stay correct.
//
// 0.14.0 · postings key on the ClipItem instance, not its position in Items. A copy no longer
// shifts every index by one, so adds/removes are incremental and only touch one card's grams.
//
// 0.16.0 · startup builds only the newest HotCount cards synchronously. The rest is handed to
// background shards. Both paths share BuildNorm(), so a card scored from cache and a card scored
// through the on-demand fallback produce the byte-identical Norm, score and ordering. Sharding
// changes WHEN an index is built, never HOW results are scored.
sealed class SearchIndex
{
    const int NormLimit = 20000;   // cap per card: a 1 MB copy must not dominate memory
    const int GramLimit = 2000;    // postings cover the first N chars of the normalised text

    // Startup synchronously indexes the newest cards; the remainder is built in shards.
    public const int HotCount = 5000;
    public const int ShardSize = 1000;

    // The hot-window size is fixed in production but overridable for tests and benchmarks that
    // need to exercise the cold/fallback path without materialising thousands of cards.
    readonly int hotCount;
    public SearchIndex(int hotCount = HotCount) => this.hotCount = Math.Max(0, hotCount);

    sealed class Entry
    {
        public ClipItem Item = null!;
        public string Norm = "";
    }

    readonly object gate = new();
    // The store's full card list, held by reference. Search filters THIS, never the index, so a
    // card that is still unindexed can never silently disappear from results.
    IReadOnlyList<ClipItem>? source;
    readonly Dictionary<ClipItem, Entry> byItem = new();
    Dictionary<string, List<ClipItem>> postings = new(StringComparer.Ordinal);
    // Cards longer than GramLimit aren't fully covered by postings, so a term appearing past the
    // covered head must still be found. Track just those; ordinary cards need no fallback scan.
    readonly HashSet<ClipItem> longCards = new();
    // Cards not yet folded into postings. They are scored through NormOf() on demand, which is
    // what makes sharding invisible to callers: the candidate set is only a prune, never the truth.
    readonly HashSet<ClipItem> unindexed = new();
    // Cards handed out to a shard. They stay in the fallback set until CommitShard promotes them.
    readonly HashSet<ClipItem> building = new();
    // Bumped on every incremental mutation. A shard that started at generation G is discarded if
    // the generation moved on, so an edit during a build can never leave a stale Norm cached.
    int generation;
    int version = -1;
    bool built;

    public int Count { get { lock (gate) return byItem.Count + unindexed.Count + building.Count; } }
    public int Generation { get { lock (gate) return generation; } }
    public int UnindexedCount { get { lock (gate) return unindexed.Count + building.Count; } }
    public int IndexedCount { get { lock (gate) return byItem.Count; } }

    // The single definition of a card's searchable text. Insert(), CommitShard() and the
    // on-demand fallback all call this, so no path can drift from another.
    public static string BuildNorm(ClipItem item)
    {
        string body = item.BodyText();
        if (body.Length > NormLimit) body = body[..NormLimit];
        var py = Pinyin.Transcribe(body);
        return (body + " " + item.MetaText() + " " + py.Full + " "
                + py.Initials + " " + py.Variants).ToLowerInvariant();
    }

    string NormOf(ClipItem item) => byItem.TryGetValue(item, out var e) ? e.Norm : BuildNorm(item);

    // Full rebuild, used after load and after a bulk re-tag. Only the newest HotCount cards are
    // indexed here; older cards go to unindexed and are promoted by background shards.
    public void Reset(IReadOnlyList<ClipItem> items) => Reset(items, items.Count);

    /// <summary>0.17.0 · syncLimit caps the head eligible for synchronous indexing, so archived
    /// cards appended after the hot list always stay on the on-demand fallback path.</summary>
    public void Reset(IReadOnlyList<ClipItem> items, int syncLimit)
    {
        lock (gate)
        {
            source = items;
            generation++;
            byItem.Clear();
            longCards.Clear();
            unindexed.Clear();
            building.Clear();
            postings = new Dictionary<string, List<ClipItem>>(StringComparer.Ordinal);
            // Items[0] is the newest card (Add inserts at 0), so the head is the hot window.
            int hot = Math.Min(Math.Min(items.Count, Math.Max(0, syncLimit)), hotCount);
            for (int i = 0; i < hot; i++) Insert(items[i], BuildNorm(items[i]));
            for (int i = hot; i < items.Count; i++) unindexed.Add(items[i]);
            built = true;
        }
    }

    /// <summary>Promote a card from the fallback set (e.g. an archived card recalled by a search
    /// hit) into postings without leaving a duplicate in unindexed/building.</summary>
    public void Promote(ClipItem item)
    {
        lock (gate)
        {
            unindexed.Remove(item);
            building.Remove(item);
            if (!byItem.ContainsKey(item)) Insert(item, BuildNorm(item));
        }
    }

    // Kept so existing callers need no change; after Reset, store version changes are already
    // reflected by the incremental calls and need no work here.
    public void Refresh(IReadOnlyList<ClipItem> items, int storeVersion)
    {
        source = items;
        if (!built) Reset(items);
        version = storeVersion;
    }

    public void Add(ClipItem item)
    {
        if (!built) return;
        lock (gate) Insert(item, BuildNorm(item)); // a new card is always hot
    }

    public void Remove(ClipItem item)
    {
        lock (gate)
        {
            unindexed.Remove(item);
            building.Remove(item);
            if (!byItem.Remove(item, out var entry)) return;
            if (entry.Norm.Length > GramLimit) longCards.Remove(item);
            string head = entry.Norm.Length > GramLimit ? entry.Norm[..GramLimit] : entry.Norm;
            foreach (var gram in Grams(head))
                if (postings.TryGetValue(gram, out var list))
                {
                    list.Remove(item);
                    if (list.Count == 0) postings.Remove(gram);
                }
        }
    }

    public void Update(ClipItem item)
    {
        if (!built) return;
        lock (gate)
        {
            // A card handed to a shard may carry a snapshot of its old text. Invalidate the
            // shard and return the card to the fallback set, where NormOf() regenerates it.
            if (building.Remove(item)) { unindexed.Add(item); generation++; }
            if (byItem.ContainsKey(item)) { Remove(item); Insert(item, BuildNorm(item)); }
            else unindexed.Add(item);
        }
    }

    void Insert(ClipItem item, string norm)
    {
        byItem[item] = new Entry { Item = item, Norm = norm };
        unindexed.Remove(item);
        building.Remove(item);
        if (norm.Length > GramLimit) longCards.Add(item);

        string head = norm.Length > GramLimit ? norm[..GramLimit] : norm;
        foreach (var gram in Grams(head))
        {
            if (!postings.TryGetValue(gram, out var list)) postings[gram] = list = new List<ClipItem>();
            list.Add(item); // Grams() de-duplicates, so each item appears at most once per gram
        }
    }

    // ---- Background shard API. All mutations stay on the UI thread; only BuildNorms is run on
    // the worker, and it is a pure function over immutable card references. ----

    /// <summary>UI thread: hand out the next batch of cards to build.</summary>
    public List<ClipItem> TakeShard(int size)
    {
        lock (gate)
        {
            var list = new List<ClipItem>(Math.Min(size, unindexed.Count));
            foreach (var item in unindexed)
            {
                if (list.Count >= size) break;
                list.Add(item);
            }
            foreach (var item in list) { unindexed.Remove(item); building.Add(item); }
            return list;
        }
    }

    /// <summary>Worker thread: compute Norms for a shard. No shared state is touched.</summary>
    public static Dictionary<ClipItem, string> BuildNorms(IReadOnlyList<ClipItem> cards)
    {
        var result = new Dictionary<ClipItem, string>();
        foreach (var item in cards) result[item] = BuildNorm(item);
        return result;
    }

    /// <summary>
    /// UI thread: fold a shard into the live index. Returns false when an incremental mutation
    /// invalidated the shard; callers then simply retry later (cards were returned to unindexed).
    /// </summary>
    public bool CommitShard(int shardGeneration, IReadOnlyList<ClipItem> cards,
                            IReadOnlyDictionary<ClipItem, string> norms)
    {
        lock (gate)
        {
            if (shardGeneration != generation)
            {
                foreach (var item in cards) if (building.Remove(item)) unindexed.Add(item);
                return false;
            }
            foreach (var item in cards)
            {
                // If the card was removed while the shard was building it is no longer in
                // building; skip it instead of resurrecting a ghost entry in the index.
                if (!building.Remove(item)) continue;
                if (norms.TryGetValue(item, out var norm)) Insert(item, norm);
                else unindexed.Add(item);
            }
            return true;
        }
    }

    /// <summary>UI thread: put an abandoned shard back into the fallback set.</summary>
    public void ReturnShard(IReadOnlyList<ClipItem> cards)
    {
        lock (gate)
        {
            foreach (var item in cards) if (building.Remove(item)) unindexed.Add(item);
        }
    }

    // Returns the cards that satisfy the query, with a relevance score. Score 0 means "matched
    // by filters only" — the caller then keeps the usual frequency order.
    public List<(ClipItem item, double score)> Search(SearchQuery q, bool fuzzy)
    {
        var allowed = new HashSet<ClipItem>();
        DateTime from = q.WithinDays > 0 ? DateTime.Now.AddDays(-q.WithinDays) : DateTime.MinValue;
        var all = source;
        if (all != null)
        {
            foreach (var item in all) if (Pass(item, q, from)) allowed.Add(item);
        }
        else
        {
            lock (gate) foreach (var item in byItem.Keys) if (Pass(item, q, from)) allowed.Add(item);
        }

        // Exact / pinyin matches first. Fuzzy matching is a fallback for the whole query only —
        // never for one word inside an AND, which would let a nonsense word silently drop out.
        var result = Run(q, allowed, false);
        if (result.Count == 0 && fuzzy && q.HasTerms) result = Run(q, allowed, true);
        return result;
    }

    List<(ClipItem item, double score)> Run(SearchQuery q, HashSet<ClipItem> allowed, bool fuzzy)
    {
        var result = new List<(ClipItem, double)>();
        if (!q.HasTerms)
        {
            foreach (var item in allowed) result.Add((item, 0));
            return result;
        }

        Dictionary<ClipItem, double>? overall = null;
        foreach (var term in q.Terms)
        {
            var hits = MatchTerm(term, allowed, fuzzy);
            if (hits.Count == 0) return result; // words are ANDed
            if (overall == null) { overall = hits; continue; }
            var merged = new Dictionary<ClipItem, double>();
            foreach (var kv in overall)
                if (hits.TryGetValue(kv.Key, out double next)) merged[kv.Key] = Math.Min(kv.Value, next) + 1;
            overall = merged;
            if (overall.Count == 0) return result;
        }
        if (overall == null) return result;
        foreach (var kv in overall) result.Add((kv.Key, kv.Value));
        return result;
    }

    static bool Pass(ClipItem i, SearchQuery q, DateTime from)
    {
        if (q.Kinds.Count > 0 && !q.Kinds.Contains(i.Kind)) return false;
        if (q.PinnedOnly && !i.Pinned) return false;
        if (q.Apps.Count > 0 && (i.SourceApp == null || !q.Apps.Contains(i.SourceApp))) return false;
        if (q.Tags.Count > 0 && (i.Tags == null || !q.Tags.Overlaps(i.Tags))) return false;
        if (q.Categories.Count > 0 && (i.FileCategory == null || !q.Categories.Contains(i.FileCategory))) return false;
        if (q.TaggedOnly && i.Tags is not { Count: > 0 }) return false;
        if (q.WithinDays > 0 && i.Time < from) return false;
        return true;
    }

    Dictionary<ClipItem, double> MatchTerm(string term, HashSet<ClipItem> allowed, bool fuzzy)
    {
        var hits = new Dictionary<ClipItem, double>();
        var candidates = Candidates(term);
        if (candidates == null) // short word: a full scan is cheaper than posting lookups
        {
            foreach (var item in allowed)
            {
                double s = Score(NormOf(item), term);
                if (s > 0) hits[item] = s;
            }
        }
        else
        {
            // Only (candidates ∩ allowed) ∪ (longCards ∩ allowed) ∪ (unindexed ∩ allowed) is
            // scored. Candidates is a prune, never the source of truth, so a card whose shard is
            // still building is scored here from a freshly built Norm.
            foreach (var item in candidates)
            {
                if (!allowed.Contains(item)) continue;
                double s = Score(NormOf(item), term);
                if (s > 0) hits[item] = s;
            }
            // Over-long cards are only partly covered by postings; a term past the covered head
            // can't appear in candidates, so check those explicitly.
            foreach (var item in longCards)
            {
                if (candidates.Contains(item) || !allowed.Contains(item)) continue;
                double s = Score(NormOf(item), term);
                if (s > 0) hits[item] = s;
            }
            // 0.16.0 · cards outside the ready index. This is the path that keeps sharding
            // invisible: identical BuildNorm → identical Score → identical ranking.
            foreach (var item in unindexed)
            {
                if (!allowed.Contains(item)) continue;
                double s = Score(NormOf(item), term);
                if (s > 0) hits[item] = s;
            }
            foreach (var item in building)
            {
                if (!allowed.Contains(item)) continue;
                double s = Score(NormOf(item), term);
                if (s > 0) hits[item] = s;
            }
        }

        // Fuzzy matching is a deliberate fallback: only when an exact/pinyin match found nothing
        // anywhere, and only as an ordered subsequence (prefix + gaps), never an edit-distance
        // free-for-all that would bury good results under noise.
        if (hits.Count == 0 && fuzzy && term.Length >= 2)
            foreach (var item in allowed)
                if (IsSubsequence(NormOf(item), term)) hits[item] = 25;
        return hits;
    }

    static double Score(string norm, string term)
    {
        int at = norm.IndexOf(term, StringComparison.Ordinal);
        return at < 0 ? 0 : 100 + Math.Max(0, 30 - Math.Min(30, at / 20));
    }

    HashSet<ClipItem>? Candidates(string term)
    {
        if (term.Length < 3) return null;
        HashSet<ClipItem>? acc = null;
        lock (gate)
        {
            foreach (var gram in Grams(term))
            {
                if (!postings.TryGetValue(gram, out var list)) return new HashSet<ClipItem>();
                var set = new HashSet<ClipItem>(list);
                acc = acc == null ? set : Intersect(acc, set);
                if (acc.Count == 0) return acc;
            }
        }
        return acc;
    }

    static HashSet<ClipItem> Intersect(HashSet<ClipItem> a, HashSet<ClipItem> b)
    {
        var result = new HashSet<ClipItem>(a);
        result.IntersectWith(b);
        return result;
    }

    static IEnumerable<string> Grams(string s)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i + 3 <= s.Length; i++)
        {
            string g = s.Substring(i, 3);
            if (seen.Add(g)) yield return g;
        }
    }

    // Ordered-subsequence match with a span limit: the matched letters must be reasonably close
    // together, otherwise any long pinyin string can be made to "contain" something like zzzzz.
    static bool IsSubsequence(string hay, string needle)
    {
        int j = 0, start = -1;
        for (int i = 0; i < hay.Length && j < needle.Length; i++)
        {
            if (hay[i] != needle[j]) continue;
            if (start < 0) start = i;
            if (++j == needle.Length)
                return i - start + 1 <= needle.Length * 3 + 6;
        }
        return false;
    }
}
