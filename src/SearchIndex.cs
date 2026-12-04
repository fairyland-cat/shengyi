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
sealed class SearchIndex
{
    const int NormLimit = 20000;   // cap per card: a 1 MB copy must not dominate memory
    const int GramLimit = 2000;    // postings cover the first N chars of the normalised text

    sealed class Entry
    {
        public ClipItem Item = null!;
        public string Norm = "";
    }

    readonly Dictionary<ClipItem, Entry> byItem = new();
    Dictionary<string, List<ClipItem>> postings = new(StringComparer.Ordinal);
    // Cards longer than GramLimit aren't fully covered by postings, so a term appearing past the
    // covered head must still be found. Track just those; ordinary cards need no fallback scan.
    readonly HashSet<ClipItem> longCards = new();
    int version = -1;
    bool built;

    public int Count => byItem.Count;

    // Full rebuild, used after load and after a bulk re-tag. Normal mutations use Add/Remove/Update.
    public void Reset(IReadOnlyList<ClipItem> items)
    {
        byItem.Clear();
        longCards.Clear();
        postings = new Dictionary<string, List<ClipItem>>(StringComparer.Ordinal);
        foreach (var item in items) Insert(item);
        built = true;
    }

    // Kept so existing callers need no change; after Reset, store version changes are already
    // reflected by the incremental calls and need no work here.
    public void Refresh(IReadOnlyList<ClipItem> items, int storeVersion)
    {
        if (!built) Reset(items);
        version = storeVersion;
    }

    public void Add(ClipItem item) { if (built) Insert(item); }

    public void Remove(ClipItem item)
    {
        if (!built || !byItem.Remove(item, out var entry)) return;
        if (entry.Norm.Length > GramLimit) longCards.Remove(item);
        string head = entry.Norm.Length > GramLimit ? entry.Norm[..GramLimit] : entry.Norm;
        foreach (var gram in Grams(head))
            if (postings.TryGetValue(gram, out var list))
            {
                list.Remove(item);
                if (list.Count == 0) postings.Remove(gram);
            }
    }

    public void Update(ClipItem item)
    {
        if (!built) return;
        Remove(item);
        Insert(item);
    }

    void Insert(ClipItem item)
    {
        string body = item.BodyText();
        if (body.Length > NormLimit) body = body[..NormLimit];
        var py = Pinyin.Transcribe(body);
        string norm = (body + " " + item.MetaText() + " " + py.Full + " "
                       + py.Initials + " " + py.Variants).ToLowerInvariant();
        byItem[item] = new Entry { Item = item, Norm = norm };
        if (norm.Length > GramLimit) longCards.Add(item);

        string head = norm.Length > GramLimit ? norm[..GramLimit] : norm;
        foreach (var gram in Grams(head))
        {
            if (!postings.TryGetValue(gram, out var list)) postings[gram] = list = new List<ClipItem>();
            list.Add(item); // Grams() de-duplicates, so each item appears at most once per gram
        }
    }

    // Returns the cards that satisfy the query, with a relevance score. Score 0 means "matched
    // by filters only" — the caller then keeps the usual frequency order.
    public List<(ClipItem item, double score)> Search(SearchQuery q, bool fuzzy)
    {
        var allowed = new HashSet<ClipItem>();
        DateTime from = q.WithinDays > 0 ? DateTime.Now.AddDays(-q.WithinDays) : DateTime.MinValue;
        foreach (var e in byItem.Values) if (Pass(e.Item, q, from)) allowed.Add(e.Item);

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
                double s = Score(byItem[item].Norm, term);
                if (s > 0) hits[item] = s;
            }
        }
        else
        {
            // Only (candidates ∩ allowed) ∪ (longCards ∩ allowed) is scored. The old code walked
            // every allowed card even when postings had narrowed to a handful.
            foreach (var item in candidates)
            {
                if (!allowed.Contains(item)) continue;
                double s = Score(byItem[item].Norm, term);
                if (s > 0) hits[item] = s;
            }
            // Over-long cards are only partly covered by postings; a term past the covered head
            // can't appear in candidates, so check those explicitly.
            foreach (var item in longCards)
            {
                if (candidates.Contains(item) || !allowed.Contains(item)) continue;
                double s = Score(byItem[item].Norm, term);
                if (s > 0) hits[item] = s;
            }
        }

        // Fuzzy matching is a deliberate fallback: only when an exact/pinyin match found nothing
        // anywhere, and only as an ordered subsequence (prefix + gaps), never an edit-distance
        // free-for-all that would bury good results under noise.
        if (hits.Count == 0 && fuzzy && term.Length >= 2)
            foreach (var item in allowed)
                if (IsSubsequence(byItem[item].Norm, term)) hits[item] = 25;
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
        foreach (var gram in Grams(term))
        {
            if (!postings.TryGetValue(gram, out var list)) return new HashSet<ClipItem>();
            var set = new HashSet<ClipItem>(list);
            acc = acc == null ? set : Intersect(acc, set);
            if (acc.Count == 0) return acc;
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
