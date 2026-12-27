using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Shengyi;

// Sticky is last on purpose: Kind is serialized as a number, so old clips.json files keep
// meaning exactly what they did before this type existed.
enum ClipKind { Text, Link, Code, Color, Image, Files, Sticky }

// One thing that was copied. Text lives in the index; images are PNG files in the Images folder.
// Searchable-text extraction lives in ClipText.cs (a partial class kept dependency-free so the
// index can be exercised without WPF).
sealed partial class ClipItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public ClipKind Kind { get; set; }
    public string? Text { get; set; }
    public string? Html { get; set; }
    public string? Rtf { get; set; }
    public string? Image { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public List<string>? Files { get; set; }
    // Original clipboard image format (png / jpg / gif / webp / bmp). Since 0.6.0 the exact bytes
    // are kept on disk instead of always re-encoding to PNG. Null = history from an older version,
    // which is PNG by definition.
    public string? ImageFormat { get; set; }
    // Transient: the exact clipboard bytes, handed from the watcher to Add() and then dropped.
    // Never serialized — clips.json keeps only the file name and the format id.
    [JsonIgnore] public byte[]? OriginalBytes { get; set; }
    public bool Pinned { get; set; }
    public DateTime Time { get; set; }
    public string Hash { get; set; } = "";
    public string? NoteColor { get; set; }            // sticky notes only; null / "auto" follows the theme

    // Where the copy came from, the formats the owning app exposed, and any smart tags.
    // All optional: clips.json written by older versions loads unchanged.
    public string? SourceApp { get; set; }            // process name without .exe, e.g. "chrome"
    public List<string>? Formats { get; set; }        // clipboard format names, e.g. "HTML Format"
    public List<string>? Tags { get; set; }           // canonical smart tags, e.g. "phone" (see SmartTags.cs)
    public string? FileCategory { get; set; }         // file cards: media / archive / document / ...

    // How often the card was taken from 绳忆. TotalUses never decreases; UseTimes holds the UTC
    // Unix-millisecond stamps of the last 90 days, oldest first, so a rolling window can be
    // recomputed at any time (also after the user widens the window in settings).
    public int TotalUses { get; set; }
    public List<long>? UseTimes { get; set; }

    [JsonIgnore] public bool IsRich => Html != null || Rtf != null;
    [JsonIgnore] public bool IsText => Kind is ClipKind.Text or ClipKind.Link or ClipKind.Code or ClipKind.Color;
    [JsonIgnore] public bool IsSticky => Kind == ClipKind.Sticky;
    // Sticky notes are permanent notes, not history: they always lead the line, are never swept,
    // and never take part in frequency ordering (even if someone unpins one by editing the JSON).
    [JsonIgnore] public bool IsFront => Pinned || IsSticky;
    [JsonIgnore] public string? ImagePath => Image == null ? null : Path.Combine(ClipStore.ImageDir, Image);
    [JsonIgnore] public long LastUsedMs => UseTimes is { Count: > 0 } t ? t[^1] : 0;
    [JsonIgnore] public int RecentUses => CountUses(Theme.FreqWindowMinutes);
    // 0.18.0 · derived key terms, cached in memory only; never written to clips.json or journal.
    [JsonIgnore] public List<string>? KeywordsCache;

    // 0.8.0: the argument is minutes. All arithmetic lives in FreqWindow so it can be
    // verified without WPF; the 90-day retention of UseTimes caps the usable range.
    public static long Cutoff(int windowMinutes) => FreqWindow.CutoffUtcMs(windowMinutes);

    public int CountUses(int windowMinutes) => CountUses(Cutoff(windowMinutes));

    public int CountUses(long cutoffUtcMs) => FreqWindow.CountUses(UseTimes, cutoffUtcMs);

}

static class Classify
{
    public static ClipKind Text(string text)
    {
        var t = text.Trim();
        if (t.Length <= 40 && ParseColor(t) != null) return ClipKind.Color;
        if (t.IndexOfAny(new[] { ' ', '\n', '\t' }) < 0 && Uri.TryCreate(t, UriKind.Absolute, out var u)
            && u.Scheme is "http" or "https" or "ftp" or "mailto") return ClipKind.Link;
        if (LooksLikeCode(text)) return ClipKind.Code;
        return ClipKind.Text;
    }

    static bool LooksLikeCode(string s)
    {
        var lines = s.Replace("\r\n", "\n").Split('\n').Where(l => l.Trim().Length > 0).ToList();
        if (lines.Count < 2) return false;
        int score = 0;
        foreach (var l in lines)
        {
            if (l.StartsWith("    ") || l.StartsWith('\t')) score++;
            var end = l.TrimEnd();
            if (end.EndsWith(';') || end.EndsWith('{') || end.EndsWith('}') || end.EndsWith(')')) score++;
            if (l.Contains("=>") || l.Contains("==") || l.Contains("()") || l.Contains("</") || l.Contains("//")) score++;
        }
        return score >= Math.Max(3, lines.Count * 0.6);
    }

    // CSS-style colours: #rgb, #rgba, #rrggbb, #rrggbbaa, rgb(), rgba().
    public static Color? ParseColor(string s)
    {
        s = s.Trim();
        try
        {
            if (Regex.IsMatch(s, "^#([0-9a-fA-F]{3,4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$"))
            {
                var h = s[1..];
                if (h.Length <= 4) h = string.Concat(h.Select(c => new string(c, 2)));
                byte B(int i) => Convert.ToByte(h.Substring(i, 2), 16);
                return Color.FromArgb(h.Length == 8 ? B(6) : (byte)255, B(0), B(2), B(4));
            }
            var m = Regex.Match(s, @"^rgba?\(\s*([\d.]+)[\s,]+([\d.]+)[\s,]+([\d.]+)(?:[\s,/]+([\d.]+%?))?\s*\)$", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            byte C(int g) => (byte)Math.Clamp(double.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture), 0, 255);
            double a = 1;
            if (m.Groups[4].Success)
            {
                var v = m.Groups[4].Value;
                a = v.EndsWith('%') ? double.Parse(v[..^1], CultureInfo.InvariantCulture) / 100 : double.Parse(v, CultureInfo.InvariantCulture);
            }
            return Color.FromArgb((byte)(Math.Clamp(a, 0, 1) * 255), C(1), C(2), C(3));
        }
        catch (Exception e) when (e is FormatException or OverflowException) { return null; }
    }

    public static string HashText(string s) => "t:" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s)));
    public static string HashFiles(IEnumerable<string> files) =>
        "f:" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(string.Join("\n", files).ToLowerInvariant())));
}

// The display order, kept separate from the store so Items stays a plain "newest copy first"
// history. Pinned cards lead; cards used at least FreqThreshold times inside the rolling window
// come next, most uses first; everything else keeps its original time order.
static class Ranking
{
    public static List<ClipItem> Order(IEnumerable<ClipItem> items)
    {
        var all = items.ToList();
        var pinned = all.Where(i => i.IsFront).ToList();
        var rest = all.Where(i => !i.IsFront).ToList();
        int threshold = Theme.FreqThreshold;
        if (threshold <= 0) return pinned.Concat(rest).ToList();

        long cutoff = ClipItem.Cutoff(Theme.FreqWindowMinutes);
        var scored = rest.Select(i => (item: i, uses: i.CountUses(cutoff))).ToList();
        var hot = scored.Where(x => x.uses >= threshold)
            .OrderByDescending(x => x.uses)
            .ThenByDescending(x => x.item.LastUsedMs)
            .ThenByDescending(x => x.item.Time)
            .Select(x => x.item);
        var cold = scored.Where(x => x.uses < threshold).Select(x => x.item);
        return pinned.Concat(hot).Concat(cold).ToList();
    }
}

// The clipboard history. Items[0] is the most recently copied.
sealed class ClipStore : IDisposable
{
    public static string Root { get; set; } = Settings.DataDir; // --shots points this at sample data
    public static string ImageDir => Path.Combine(Root, "Images");
    static string IndexPath => Path.Combine(Root, "clips.json");
    static string JournalPath => Path.Combine(Root, "clips.journal");
    static string ArchivePath => Path.Combine(Root, "archive.json");

    public ObservableCollection<ClipItem> Items { get; } = new();
    // 0.17.0 · cold cards live here instead of the hot snapshot, but the search index sees the
    // union so a query never loses history. A hit recalls the card back into Items on demand.
    readonly List<ClipItem> archived = new();
    readonly HashSet<ClipItem> archivedSet = new();
    readonly AllCardsView allCards;
    bool archiveDirty;

    sealed class AllCardsView : IReadOnlyList<ClipItem>
    {
        readonly ObservableCollection<ClipItem> hot;
        readonly List<ClipItem> cold;
        public AllCardsView(ObservableCollection<ClipItem> hot, List<ClipItem> cold)
        {
            this.hot = hot;
            this.cold = cold;
        }
        public int Count => hot.Count + cold.Count;
        public ClipItem this[int i] => i < hot.Count ? hot[i] : cold[i - hot.Count];
        public IEnumerator<ClipItem> GetEnumerator()
        {
            foreach (var item in hot) yield return item;
            foreach (var item in cold) yield return item;
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
    // 0.14.0 · O(1) dedupe and O(1) budget checks. All three are rebuilt on load and kept in
    // step on every mutation; Sweep only walks the whole list when a budget is actually exceeded.
    readonly Dictionary<string, ClipItem> byHash = new(StringComparer.Ordinal);
    int unpinnedCount;
    ClipItem? oldestUnpinned;
    public event Action<ClipItem>? Bumped;  // copied again: moved back to the front
    public event Action<ClipItem>? Updated; // pinned or edited: its card needs redrawing
    public event Action? UsageReset;       // statistics cleared: re-sort right away

    // A rebuildable index, never persisted: clips.json stays the only source of truth. Version
    // changes whenever the item list or any searchable text changes, so the index is rebuilt
    // only then — not on every keystroke in the search box.
    public SearchIndex Index { get; } = new();
    int version;
    public int Version { get => version; private set { version = value; rankVersion++; } }

    // 0.12.0 · Reveal and every search keystroke used to re-sort the whole history
    // (Ranking.Order: O(N log N) + ~6 List allocations). The order only changes when items,
    // use counts, pin state or the frequency settings change — plus a coarse minute bucket so a
    // use aging out of the rolling window is eventually picked up. Everything else reuses this.
    int rankVersion;
    (long Minute, int Threshold, int Window, int Rev)? rankedKey;
    List<ClipItem>? rankedCache;

    public List<ClipItem> Ranked()
    {
        var key = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 60_000,
                   Theme.FreqThreshold, Theme.FreqWindowMinutes, rankVersion);
        if (rankedCache != null && rankedKey == key) return rankedCache;
        rankedKey = key;
        return rankedCache = Ranking.Order(Items);
    }

    // Call whenever a mutation changes the rank but not the searchable text (so Version, which
    // only drives the index, is intentionally not touched).
    void BumpRank() => rankVersion++;

    public List<(ClipItem item, double score)> Search(SearchQuery q)
    {
        Index.Refresh(allCards, Version);
        var hits = Index.Search(q, settings().FuzzySearch);
        // 0.17.0 · a cold hit is recalled into the hot list so Copy / Pin / Delete behave
        // identically to any other card. Only cards actually matched by the user are recalled.
        foreach (var (item, _) in hits)
            if (archivedSet.Contains(item)) Recall(item);
        return hits;
    }

    // Smart tags are derived, never authoritative: clips.json is still the only source of truth.
    // Turning recognition off removes only the tags we generated, leaving any unknown/manual ones.
    void Retag(ClipItem item) => Retag(item, force: false);

    void Retag(ClipItem item, bool force)
    {
        if (settings().SmartTagging)
        {
            // 0.11.0 · tags are persisted in clips.json. Re-analysing every item on each launch
            // (up to MaxItems × 15 regexes) was a measurable cold-open stall. Only recompute for
            // legacy clips that have no Tags field yet, or when a caller explicitly forces it.
            if (force || item.Tags == null) item.Tags = SmartTags.Analyze(item);
        }
        else if (item.Tags != null)
        {
            var rest = item.Tags.Where(t => !SmartTags.IsKnown(t)).ToList();
            item.Tags = rest.Count > 0 ? rest : null;
        }
    }

    // Recompute tags for history that predates the feature, and right after the setting changes.
    public void RefreshTags()
    {
        foreach (var item in Items) Retag(item, force: true);
        foreach (var item in archived) Retag(item, force: true);
        Version++;                       // tags are part of the indexed metadata
        Index.Reset(allCards, Items.Count); // rebuild resets the shard set; restart the cold build
        ScheduleShards();
        ForceCompact();                  // every card's tags changed; a snapshot is cheaper than N deltas
        if (archived.Count > 0) SaveArchive();
        ScheduleSave();
    }

    // 0.16.0 · build one shard at a time. TakeShard/CommitShard run on the UI thread; only the
    // pure Norm computation runs on the worker. Each completion schedules the next shard, so a
    // 50k history is folded in gradually without a startup stall or a long UI freeze.
    void ScheduleShards()
    {
        lock (shardGate)
        {
            if (shardStopped || shardRunning || Index.UnindexedCount == 0) return;
            shardRunning = true;
            shardGeneration = Index.Generation;
        }
        int gen = shardGeneration;
        var cards = Index.TakeShard(SearchIndex.ShardSize);
        if (cards.Count == 0)
        {
            lock (shardGate) shardRunning = false;
            return;
        }
        Task.Run(() => SearchIndex.BuildNorms(cards)).ContinueWith(t =>
        {
            Dictionary<ClipItem, string>? norms = null;
            bool ok = t.Status == TaskStatus.RanToCompletion;
            if (ok) norms = t.Result;
            try
            {
                dispatcher.BeginInvoke(() =>
                {
                    if (ok && norms != null) Index.CommitShard(gen, cards, norms);
                    else Index.ReturnShard(cards);
                    bool more;
                    lock (shardGate)
                    {
                        shardRunning = false;
                        more = !shardStopped && Index.UnindexedCount > 0;
                    }
                    if (more) ScheduleShards();
                });
            }
            catch (InvalidOperationException)
            {
                Index.ReturnShard(cards); // dispatcher shut down; the index is disposable anyway
                lock (shardGate) shardRunning = false;
            }
        }, TaskScheduler.Default);
    }

    const int MaxUseTimes = 2000;          // safety cap per card
    const int KeepUseDays = 90;            // longest selectable window

    readonly Func<Settings> settings;
    readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    // 0.12.0 · every take (copy/paste/drag) reset a 500 ms timer that rewrote the whole history.
    // 2 s collapses a burst of takes into one write. Since 0.14.0 that write is a small journal
    // delta; a full snapshot is taken only at startup, on Dispose or after 500 deltas / 4 MB.
    readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(2000) };
    readonly DispatcherTimer sweepTimer = new() { Interval = TimeSpan.FromHours(1) };
    readonly Dictionary<string, DispatcherTimer> pending = new(StringComparer.OrdinalIgnoreCase);
    readonly FileSystemWatcher watcher;

    // 0.15.0 · startup writes only when something actually changed. Every path that can mutate
    // Items during startup must set loadDirty / return true here, otherwise the change exists
    // only in memory (no journal record yet) and a crash before the first save would lose it.
    bool loadDirty;
    // 0.15.0 · snapshot writing runs on a background task. The UI thread only takes a reference
    // snapshot and flushes the journal; clearing it is safe only when no new delta was appended
    // in between. compactGate serialises writers and guards journalOps.
    readonly object compactGate = new();
    Task? compactTask;
    readonly List<ClipItem> replayBuffer = new();

    // 0.16.0 · cold shards are built one at a time off the UI thread. shardGate guards the
    // scheduler flags; BuildNorms is pure so the worker may read cards while the UI thread edits
    // them — a generation bump makes any stale result get discarded on commit.
    readonly object shardGate = new();
    bool shardRunning;
    bool shardStopped;
    int shardGeneration;

    public ClipStore(Func<Settings> settings)
    {
        this.settings = settings;
        allCards = new AllCardsView(Items, archived);
        Directory.CreateDirectory(ImageDir);
        saveTimer.Tick += (_, _) => { saveTimer.Stop(); Save(); };
        sweepTimer.Tick += (_, _) => { Sweep(); if (ArchiveCold() > 0) { SaveArchive(); ScheduleSave(); } };
        Items.CollectionChanged += (_, _) => Version++; // add / remove / move invalidates the index
        Load();
        LoadArchive();
        bool dirty = loadDirty;
        dirty |= ImportOldLine();
        dirty |= ReplayJournal() > 0;
        RecomputeUsage();
        RebuildLookup();
        Index.Reset(allCards, Items.Count);
        dirty |= Sweep() > 0;
        dirty |= ArchiveCold() > 0;
        // Snapshot + empty journal is the normal state after startup. Only a startup that really
        // changed something writes a new snapshot; the normal no-change path stays read-only.
        if (dirty) ForceCompact();
        if (archiveDirty) SaveArchive();
        sweepTimer.Start();
        ScheduleShards(); // 0.16.0 · finish indexing cold history off the UI thread

        // Notices edits saved by Paint and images deleted by hand.
        watcher = new FileSystemWatcher(ImageDir) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
        watcher.Changed += (_, e) => OnDisk(e.Name);
        watcher.Created += (_, e) => OnDisk(e.Name);
        watcher.Deleted += (_, e) => OnDisk(e.Name);
        watcher.Renamed += (_, e) => { OnDisk(e.OldName); OnDisk(e.Name); };
        watcher.EnableRaisingEvents = true;
    }

    void RebuildLookup()
    {
        byHash.Clear();
        unpinnedCount = 0;
        oldestUnpinned = null;
        foreach (var item in Items)
        {
            if (!string.IsNullOrEmpty(item.Hash)) byHash[item.Hash] = item;
            if (item.IsFront) continue;
            unpinnedCount++;
            if (oldestUnpinned == null || item.Time < oldestUnpinned.Time) oldestUnpinned = item;
        }
    }

    void RefreshOldest()
    {
        oldestUnpinned = null;
        foreach (var item in Items)
            if (!item.IsFront && (oldestUnpinned == null || item.Time < oldestUnpinned.Time))
                oldestUnpinned = item;
    }

    void Unindex(ClipItem item)
    {
        if (byHash.TryGetValue(item.Hash, out var found) && ReferenceEquals(found, item)) byHash.Remove(item.Hash);
    }

    void Rehash(ClipItem item, string oldHash)
    {
        if (byHash.TryGetValue(oldHash, out var found) && ReferenceEquals(found, item)) byHash.Remove(oldHash);
        if (!string.IsNullOrEmpty(item.Hash)) byHash[item.Hash] = item;
    }

    public void Add(ClipItem item, BitmapSource? bitmap = null)
    {
        byHash.TryGetValue(item.Hash, out var same);
        if (same != null)
        {
            same.Time = DateTime.Now;
            if (ReferenceEquals(same, oldestUnpinned)) RefreshOldest();
            int at = Items.IndexOf(same);
            if (at > 0) Items.Move(at, 0);
            Queue("update", same); // refresh Time in the snapshot
            Queue("bump", id: same.Id); // and restore its place at the head on replay
            Bumped?.Invoke(same);
            ScheduleSave();
            return;
        }
        // Derived from the paths, so every caller (watcher, screenshots, drag-in) gets a
        // category without having to remember to set it. clips.json remains the only truth.
        if (item.Kind == ClipKind.Files) item.FileCategory = FileCategories.Of(item.Files);
        Retag(item);
        if (bitmap != null)
        {
            var raw = item.OriginalBytes;
            item.OriginalBytes = null; // do not keep a second copy of a large image in memory
            item.Image = item.Id + ImageFormats.Extension(item.ImageFormat);
            try
            {
                if (raw is { Length: > 0 })
                    File.WriteAllBytes(item.ImagePath!, raw);
                else
                {
                    using var fs = File.Create(item.ImagePath!);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    encoder.Save(fs);
                }
            }
            catch (IOException) { return; }
            item.Width = bitmap.PixelWidth;
            item.Height = bitmap.PixelHeight;
        }
        item.Time = DateTime.Now;
        Items.Insert(0, item);
        byHash[item.Hash] = item;
        unpinnedCount++;
        if (oldestUnpinned == null) oldestUnpinned = item;
        Index.Add(item);
        Queue("add", item);
        Track(item, +1);
        Sweep();
        ScheduleSave();
    }

    public void Remove(ClipItem item)
    {
        if (!Items.Remove(item)) return;
        Queue("remove", id: item.Id);
        Index.Remove(item);
        Unindex(item);
        if (!item.IsFront) unpinnedCount--;
        if (ReferenceEquals(item, oldestUnpinned)) RefreshOldest();
        Track(item, -1);
        if (item.ImagePath is { } path)
        {
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        ScheduleSave();
    }

    public void SetPinned(ClipItem item, bool pinned)
    {
        bool wasFront = item.IsFront;
        item.Pinned = pinned;
        if (wasFront != item.IsFront) unpinnedCount += item.IsFront ? -1 : 1;
        if (item.IsFront && ReferenceEquals(item, oldestUnpinned)) RefreshOldest();
        Queue("update", item);
        BumpRank();                  // pinned cards always lead the ranking
        Updated?.Invoke(item);
        ScheduleSave();
    }

    // A sticky note is created outside the clipboard watcher, so it can never be swallowed by
    // Hash-based deduplication, and creating one never triggers a history sweep.
    public void AddSticky(ClipItem item)
    {
        item.Kind = ClipKind.Sticky;
        item.Pinned = true;
        item.Time = DateTime.Now;
        item.Hash = "n:" + item.Id;   // a unique namespace: notes never dedupe with copied text
        item.Html = item.Rtf = item.Image = null;
        item.Files = null;
        Retag(item);
        Items.Insert(0, item);
        byHash[item.Hash] = item;
        Index.Add(item);
        Queue("add", item);
        ScheduleSave();
    }

    // Rebuilds the card (color and text live in the visual tree built by CardView.Dress).
    public void UpdateSticky(ClipItem item, string text, string? color)
    {
        if (!Items.Contains(item) || !item.IsSticky) return;
        item.Text = text;
        item.NoteColor = color;
        item.Html = item.Rtf = null;
        item.KeywordsCache = null;
        Retag(item);
        Version++;                 // the note's words and tags are indexed
        Index.Update(item);
        Queue("update", item);
        Updated?.Invoke(item);
        ScheduleSave();
    }

    // One "take" of a card: copy, paste, or a successful drag out. Counting is deliberately
    // independent of the ranking setting, so turning the feature on later still has history.
    // No event is raised here: the new order is picked up the next time the line is revealed,
    // which keeps the card under the pointer (and the Ctrl+1..9 indices) from shifting mid-action.
    public void RecordUse(ClipItem item)
    {
        if (!Items.Contains(item)) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var times = item.UseTimes ??= new List<long>();
        if (times.Count > 0 && now - times[^1] < 500) return; // debounce double clicks
        item.TotalUses++;

        long cutoff = DateTimeOffset.UtcNow.AddDays(-KeepUseDays).ToUnixTimeMilliseconds();
        int stale = 0;
        while (stale < times.Count && times[stale] < cutoff) stale++;
        if (stale > 0) times.RemoveRange(0, stale);
        times.Add(now);
        if (times.Count > MaxUseTimes) times.RemoveRange(0, times.Count - MaxUseTimes);
        Queue("update", item);
        BumpRank();                  // use count changed: re-sort on the next reveal
        ScheduleSave();
    }

    public void ResetUsage()
    {
        foreach (var item in Items) { item.TotalUses = 0; item.UseTimes = null; }
        ForceCompact();
        BumpRank();
        UsageReset?.Invoke();
        ScheduleSave();
    }

    public void UpdateText(ClipItem item, string text)
    {
        if (text == item.Text) return;
        long before = TextSizeOf(item);
        item.Text = text;
        item.Html = item.Rtf = null;
        item.KeywordsCache = null;
        item.Kind = Classify.Text(text);
        string oldHash = item.Hash;
        item.Hash = Classify.HashText(text);
        Rehash(item, oldHash);
        cachedTextBytes += TextSizeOf(item) - before;
        Retag(item);
        Version++;                 // edited text changes the indexed words and tags
        Index.Update(item);
        Queue("update", item);
        Updated?.Invoke(item);
        ScheduleSave();
    }

    public void ClearUnpinned()
    {
        foreach (var item in Items.Where(i => !i.IsFront).ToList()) Remove(item);
        // A user clearing history expects archived cards to be gone too, not to reappear on search.
        if (archived.Count > 0)
        {
            archived.Clear();
            archivedSet.Clear();
            Index.Reset(allCards, Items.Count);
            ScheduleShards();
            archiveDirty = true;
            SaveArchive();
            ScheduleSave();
        }
    }

    // 0.13.0 · live usage, maintained incrementally so the settings panel and Sweep() never have
    // to re-encode every text clip on each copy. Recomputed once on load and after an external
    // image edit; every other mutation updates these numbers in place.
    public sealed class UsageSnapshot
    {
        public int Items;
        public int Images;
        public long TextBytes;
        public long ImageBytes;
    }
    long cachedTextBytes, cachedImageBytes;
    int cachedImages;

    public UsageSnapshot Usage => new()
    {
        Items = Items.Count,
        Images = cachedImages,
        TextBytes = cachedTextBytes,
        ImageBytes = cachedImageBytes,
    };

    static long TextSizeOf(ClipItem item) =>
        (item.Text == null ? 0 : Encoding.UTF8.GetByteCount(item.Text))
      + (item.Html == null ? 0 : Encoding.UTF8.GetByteCount(item.Html))
      + (item.Rtf == null ? 0 : Encoding.UTF8.GetByteCount(item.Rtf));

    static long ImageSizeOf(ClipItem item)
    {
        if (item.Kind != ClipKind.Image || item.ImagePath is not { } path) return 0;
        try { return new FileInfo(path).Length; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    void RecomputeUsage()
    {
        cachedTextBytes = cachedImageBytes = 0;
        cachedImages = 0;
        foreach (var item in Items)
        {
            if (item.IsText) cachedTextBytes += TextSizeOf(item);
            if (item.Kind == ClipKind.Image)
            {
                cachedImages++;
                cachedImageBytes += ImageSizeOf(item);
            }
        }
    }

    void Track(ClipItem item, long sign)
    {
        if (item.IsText) cachedTextBytes += sign * TextSizeOf(item);
        if (item.Kind == ClipKind.Image)
        {
            cachedImages += (int)sign;
            cachedImageBytes += sign * ImageSizeOf(item);
        }
    }

    // Enforces the item limit, the retention period and the two totals. Pinned cards and sticky
    // notes are never dropped, and notes don't count towards MaxItems or the text budget.
    // Over-limit single items are rejected at capture time; Sweep only trims whole-history totals.
    public int Sweep() => Sweep(apply: true);

    /// <summary>How many unpinned cards the given budgets would remove, without changing anything.</summary>
    public int SweepPreview(Settings? draft = null) => Sweep(apply: false, draft);

    int Sweep(bool apply, Settings? draft = null)
    {
        var s = draft ?? settings();
        long maxText = Math.Max(1, s.MaxTotalTextBytes);
        long maxImage = Math.Max(1, s.MaxImageDiskBytes);
        var cutoff = s.RetentionDays > 0 ? DateTime.Now.AddDays(-s.RetentionDays) : DateTime.MinValue;

        // 0.14.0 · all four checks are O(1) now. A normal copy never walks or sorts the history;
        // the full pass below runs only when a budget is actually over (or a preview asks for it).
        bool expired = s.RetentionDays > 0 && oldestUnpinned != null && oldestUnpinned.Time < cutoff;
        bool overCount = unpinnedCount > Math.Max(0, s.MaxItems);
        if (!expired && !overCount && cachedTextBytes <= maxText && cachedImageBytes <= maxImage) return 0;

        var victims = new HashSet<ClipItem>();
        int kept = 0;
        foreach (var item in Items)
        {
            if (item.IsFront) continue;
            if (item.Time < cutoff || ++kept > s.MaxItems) victims.Add(item);
        }
        // Oldest first: when a total is over budget the newest copies are the ones worth keeping.
        long text = cachedTextBytes, image = cachedImageBytes;
        foreach (var item in Items.Where(i => !i.IsFront && !victims.Contains(i)).OrderBy(i => i.Time))
        {
            bool trim = false;
            if (item.IsText && text > maxText) { text -= TextSizeOf(item); trim = true; }
            if (item.Kind == ClipKind.Image && image > maxImage) { image -= ImageSizeOf(item); trim = true; }
            if (trim) victims.Add(item);
        }
        if (apply) foreach (var item in victims) Remove(item);
        return victims.Count;
    }

    void OnDisk(string? name) => dispatcher.BeginInvoke(() =>
    {
        if (name == null || Items.FirstOrDefault(i => string.Equals(i.Image, name, StringComparison.OrdinalIgnoreCase)) is not { } item) return;
        // Editors often save by delete + rename, so wait for the dust to settle before deciding.
        if (!pending.TryGetValue(name, out var timer))
        {
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            timer.Tick += (_, _) => { timer.Stop(); pending.Remove(name); Settle(item); };
            pending[name] = timer;
        }
        timer.Stop();
        timer.Start();
    });

    void Settle(ClipItem item)
    {
        if (!Items.Contains(item)) return;
        if (!File.Exists(item.ImagePath)) { Remove(item); return; }
        if (Thumbs.LoadFull(item.ImagePath!) is not { } bmp) return;
        var hash = ImageHash.Of(bmp);
        if (hash == item.Hash) return; // our own write
        string oldHash = item.Hash;
        item.Hash = hash;
        Rehash(item, oldHash);
        item.Width = bmp.PixelWidth;
        item.Height = bmp.PixelHeight;
        RecomputeUsage(); // Paint / an editor changed the file behind our back
        Queue("update", item);
        Updated?.Invoke(item);
        ScheduleSave();
    }

    void ScheduleSave()
    {
        saveTimer.Stop();
        saveTimer.Start();
    }

    void Load()
    {
        try
        {
            // 0.11.0 · read element-by-element: one malformed clip no longer empties the whole
            // history. Good clips survive even when an old entry has a broken field type.
            var list = new List<ClipItem>();
            var (_, skipped) = JsonRobust.MergeList(File.ReadAllText(IndexPath), list);
            bool enriched = false;
            foreach (var item in list)
            {
                if (item.Kind == ClipKind.Image && !File.Exists(item.ImagePath)) continue;
                // History saved before v0.5.0 gets recognised too, without changing its order.
                Retag(item);
                // File cards saved before 0.6.0 have no category; derive it on load so the
                // chips and cat: filters work immediately after an upgrade.
                if (item.Kind == ClipKind.Files && item.FileCategory == null)
                {
                    item.FileCategory = FileCategories.Of(item.Files);
                    enriched = true;
                }
                Items.Add(item);
            }
            if (skipped > 0)
            {
                Settings.LoadRecovered = true;
                Diag.Warn("history", "bad clips skipped", ("count", skipped), ("kept", Items.Count));
            }
            if (enriched) { loadDirty = true; ScheduleSave(); }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            // 0.13.0 · before giving up, try the rolling .bak so a corrupt main file restores
            // history instead of dropping it. The bad file is still quarantined for inspection.
            var backup = AtomicFile.BackupOf(IndexPath);
            bool restored = false;
            if (File.Exists(backup))
            {
                try
                {
                    var recovered = new List<ClipItem>();
                    JsonRobust.MergeList(File.ReadAllText(backup), recovered);
                    foreach (var item in recovered)
                    {
                        if (item.Kind == ClipKind.Image && !File.Exists(item.ImagePath)) continue;
                        Items.Add(item);
                    }
                    restored = recovered.Count > 0;
                }
                catch (Exception be) when (be is IOException or JsonException or UnauthorizedAccessException)
                {
                    Diag.Warn("history", "backup unreadable too", ("error", be.GetType().Name));
                }
            }
            Settings.LoadRestored = restored;
            Settings.LoadRecovered = AtomicFile.Quarantine(IndexPath, DateTime.UtcNow) || restored;
            try { Diag.Warn("history", "file unreadable", ("restored", restored), ("recovered", Settings.LoadRecovered), ("error", e.GetType().Name)); }
            catch { /* logging must never break startup */ }
            if (restored) { loadDirty = true; ScheduleSave(); }
        }
    }

    // 0.17.0 · cold snapshot kept beside clips.json. Absent or damaged archive is treated as
    // empty (and quarantined) so a bad file never blocks startup; nothing is ever deleted here.
    void LoadArchive()
    {
        try
        {
            if (!File.Exists(ArchivePath)) return;
            var list = new List<ClipItem>();
            var (_, skipped) = JsonRobust.MergeList(File.ReadAllText(ArchivePath), list);
            foreach (var item in list)
            {
                if (item.Kind == ClipKind.Image && !File.Exists(item.ImagePath)) continue;
                Retag(item);
                archived.Add(item);
                archivedSet.Add(item);
            }
            if (skipped > 0)
            {
                Settings.LoadRecovered = true;
                Diag.Warn("archive", "bad archived clips skipped", ("count", skipped), ("kept", archived.Count));
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            Settings.LoadRecovered = AtomicFile.Quarantine(ArchivePath, DateTime.UtcNow);
            try { Diag.Warn("archive", "file unreadable, quarantined", ("error", e.GetType().Name)); }
            catch { /* logging must never break startup */ }
        }
    }

    void SaveArchive()
    {
        try
        {
            AtomicFile.WriteText(ArchivePath, JsonSerializer.Serialize(archived));
            archiveDirty = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Diag.Warn("archive", "write failed", ("error", e.GetType().Name));
        }
    }

    /// <summary>Move eligible cold cards out of the hot snapshot. Keeps the index's source as the
    /// union so search results stay identical; returns the number moved.</summary>
    int ArchiveCold()
    {
        var s = settings();
        if (!s.ArchiveEnabled) return 0;
        var cold = Archive.Select(Items, DateTime.Now, s.ArchiveAfterDays);
        if (cold.Count == 0) return 0;
        foreach (var item in cold)
        {
            Items.Remove(item);
            archived.Add(item);
            archivedSet.Add(item);
        }
        RebuildLookup();
        Index.Reset(allCards, Items.Count); // archived cards stay on the on-demand fallback path
        ScheduleShards();
        BumpRank();
        archiveDirty = true;
        Diag.Debug("archive", "cold cards archived", ("count", cold.Count));
        return cold.Count;
    }

    /// <summary>Bring a searched cold card back into the hot snapshot so every card action works.</summary>
    void Recall(ClipItem item)
    {
        if (!archivedSet.Remove(item)) return;
        archived.Remove(item);
        int at = 0;
        while (at < Items.Count && Items[at].Time > item.Time) at++;
        Items.Insert(at, item);
        RebuildLookup();
        Index.Promote(item);
        BumpRank();
        archiveDirty = true;
        ScheduleSave();
    }

    // 0.14.0 · replay deltas written after the last snapshot. Unknown ids are ignored, and
    // duplicate ops are harmless, so a crash between append and compaction cannot lose or
    // duplicate a card.
    int ReplayJournal()
    {
        int applied = JournalReplay.Apply(Journal.Read(JournalPath), Items, replayBuffer,
            _ => Diag.Warn("journal", "bad record skipped"));
        if (applied > 0)
        {
            Items.Clear();
            foreach (var item in replayBuffer) Items.Add(item);
            Diag.Warn("journal", "deltas replayed", ("count", applied));
        }
        return applied;
    }

    // 0.13.0 · rolling backup state. A successful write every 500 saves (or 24h) keeps a
    // recoverable .bak; a failed copy backs off 15 minutes so a full disk can't stall every save.
    const int BackupEverySaves = 500;
    const int JournalCompactOps = 2000;
    const long JournalCompactBytes = 4L * 1024 * 1024;
    int savesSinceBackup;
    int journalOps;
    readonly List<string> pendingJournal = new();
    DateTime lastBackupSuccessUtc = DateTime.MinValue;
    DateTime lastBackupFailureUtc = DateTime.MinValue;

    void Queue(string op, ClipItem? item = null, string? id = null)
    {
        pendingJournal.Add(JsonSerializer.Serialize(new JournalRecord
        {
            Op = op, Id = id ?? item?.Id, Item = op is "add" or "update" ? item : null,
        }));
    }

    int FlushJournal()
    {
        if (pendingJournal.Count == 0) return 0;
        int count = pendingJournal.Count;
        try { Journal.Append(JournalPath, pendingJournal); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Records are idempotent (add dedupes by Id, remove/update/bump are no-ops when absent),
            // so dropping the batch on a failed write cannot corrupt replay.
            Diag.Warn("history", "journal append failed", ("error", e.GetType().Name), ("dropped", count));
        }
        pendingJournal.Clear();
        lock (compactGate) journalOps += count;
        return count;
    }

    // 0.15.0 · the UI thread only flushes the journal and takes a reference snapshot;
    // serialisation and disk I/O run on a chained background task, so a 50k-card snapshot no
    // longer freezes the line. The journal is cleared only when no new delta was appended while
    // the snapshot was being written; otherwise it is left intact (records are idempotent) and
    // the next compaction will cover it. Backup frequency is unchanged (500 saves / 24 h).
    void Compact(bool backupDue)
    {
        FlushJournal();
        int coveredOps;
        long coveredBytes = Journal.Bytes(JournalPath);
        lock (compactGate) coveredOps = journalOps;
        var snapshot = Items.ToList();

        Task prior;
        lock (compactGate) prior = compactTask ?? Task.CompletedTask;
        var task = prior.ContinueWith(_ =>
        {
            string? json = null;
            try
            {
                json = JsonSerializer.Serialize(snapshot);
                AtomicFile.WriteText(IndexPath, json);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Diag.Warn("history", "snapshot write failed", ("error", e.GetType().Name));
            }
            catch (Exception e)
            {
                Diag.Warn("history", "snapshot write failed", ("error", e.GetType().Name));
            }
            if (json == null) return; // the journal still holds every delta

            try
            {
                dispatcher.BeginInvoke(() =>
                {
                    lock (compactGate) journalOps = Math.Max(0, journalOps - coveredOps);
                    Journal.TruncateKeeping(JournalPath, coveredBytes);
                    if (backupDue) BackupNow();
                });
            }
            catch (InvalidOperationException) { /* dispatcher shut down; Dispose writes the final snapshot */ }
        }, TaskScheduler.Default);
        lock (compactGate) compactTask = task;
    }

    void BackupNow()
    {
        if (AtomicFile.CopyBackup(IndexPath))
        {
            lastBackupSuccessUtc = DateTime.UtcNow;
            lastBackupFailureUtc = DateTime.MinValue;
            savesSinceBackup = 0;
        }
        else
        {
            lastBackupFailureUtc = DateTime.UtcNow;
            Diag.Warn("history", "backup failed, backing off 15 min");
        }
    }

    // Synchronous final write used on shutdown, after the caller has drained compactTask.
    void CompactCore(List<ClipItem> snapshot, bool backupDue, bool clearJournal)
    {
        try
        {
            var json = JsonSerializer.Serialize(snapshot);
            AtomicFile.WriteText(IndexPath, json);
            if (clearJournal)
            {
                Journal.Clear(JournalPath);
                lock (compactGate) journalOps = 0;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Diag.Warn("history", "snapshot write failed", ("error", e.GetType().Name));
            return; // the journal still holds every delta
        }
        if (backupDue) BackupNow();
    }

    void ForceCompact() => Compact(false);

    void Save()
    {
        if (archiveDirty) SaveArchive();
        savesSinceBackup += FlushJournal();
        bool due = AtomicFile.BackupDue(DateTime.UtcNow, lastBackupSuccessUtc, lastBackupFailureUtc,
                                        BackupEverySaves, savesSinceBackup);
        if (due || journalOps >= JournalCompactOps || Journal.Bytes(JournalPath) >= JournalCompactBytes)
            Compact(due);
    }

    // The screenshot version kept its photos in Line\; bring them over once.
    bool ImportOldLine()
    {
        var old = Path.Combine(Root, "Line");
        if (!Directory.Exists(old)) return false;
        bool imported = false;
        foreach (var f in new DirectoryInfo(old).GetFiles().OrderBy(f => f.CreationTimeUtc))
        {
            if (Thumbs.LoadFull(f.FullName) is not { } bmp) continue;
            var item = new ClipItem
            {
                Kind = ClipKind.Image, Time = f.CreationTime, Width = bmp.PixelWidth, Height = bmp.PixelHeight, Hash = ImageHash.Of(bmp),
            };
            item.Image = item.Id + f.Extension.ToLowerInvariant();
            try { File.Move(f.FullName, item.ImagePath!); Items.Insert(0, item); imported = true; }
            catch (IOException) { }
        }
        try { Directory.Delete(old); } catch (IOException) { } // only when nothing is left
        ScheduleSave();
        return imported;
    }

    public void Dispose()
    {
        watcher.Dispose();
        sweepTimer.Stop();
        saveTimer.Stop();
        lock (shardGate) shardStopped = true; // in-flight shards are disposable; do not re-schedule
        // Wait for any in-flight background snapshot before writing the final one; two writers
        // racing on clips.json would leave an old snapshot with a cleared journal.
        Task? pending;
        lock (compactGate) pending = compactTask;
        pending?.Wait();
        CompactCore(Items.ToList(), backupDue: false, clearJournal: true);
        if (archiveDirty) SaveArchive();
    }
}
