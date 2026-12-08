using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Shengyi;

// 0.14.0 · append-only delta log next to clips.json. Each record is
// "<utf8 byte length>\t<json>\n", so a torn write at the end is simply ignored (and trimmed on
// the next load) instead of losing the whole history. clips.json remains a readable snapshot,
// so older versions still see everything up to the last compaction.
static class Journal
{
    public static string PathOf(string root) => Path.Combine(root, "clips.journal");

    public static void Append(string path, IReadOnlyList<string> records)
    {
        if (records.Count == 0) return;
        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None);
        foreach (var json in records)
        {
            byte[] body = Encoding.UTF8.GetBytes(json);
            byte[] head = Encoding.ASCII.GetBytes(body.Length.ToString(CultureInfo.InvariantCulture) + "\t");
            fs.Write(head, 0, head.Length);
            fs.Write(body, 0, body.Length);
            fs.WriteByte((byte)'\n');
        }
        fs.Flush(flushToDisk: true);
    }

    public static List<string> Read(string path)
    {
        var result = new List<string>();
        if (!File.Exists(path)) return result;
        byte[] data = File.ReadAllBytes(path);
        int pos = 0, safe = 0;
        while (pos < data.Length)
        {
            int nl = Array.IndexOf(data, (byte)'\n', pos);
            if (nl < 0) break; // trailing partial record: ignore, trim below
            int tab = Array.IndexOf(data, (byte)'\t', pos, nl - pos);
            if (tab > pos && int.TryParse(Encoding.ASCII.GetString(data, pos, tab - pos),
                                          NumberStyles.None, CultureInfo.InvariantCulture, out int len)
                && len >= 0 && tab + 1 + len == nl)
            {
                result.Add(Encoding.UTF8.GetString(data, tab + 1, len));
            }
            pos = nl + 1;
            safe = pos;
        }
        if (safe < data.Length)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
                fs.SetLength(safe);
            }
            catch (IOException) { /* next load will trim it again */ }
        }
        return result;
    }

    public static void Clear(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // 0.15.0 · background compaction keeps only the records it has already folded into the
    // snapshot. Anything appended while serialisation was running stays on disk for the next
    // startup. Unlike Clear(), this can never erase a concurrent delta.
    public static void TruncateKeeping(string path, long keepBytes)
    {
        try
        {
            if (!File.Exists(path)) return;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
            if (fs.Length > keepBytes) fs.SetLength(keepBytes);
        }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public static long Bytes(string path) =>
        File.Exists(path) ? new FileInfo(path).Length : 0;
}

// One delta. The item is carried whole for add/update so replay needs no other state.
sealed class JournalRecord
{
    public string Op { get; set; } = "";
    public string? Id { get; set; }
    public ClipItem? Item { get; set; }
}
