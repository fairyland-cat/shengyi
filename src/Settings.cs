using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace Shengyi;

sealed class Settings
{
    public static readonly string DataDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "shengyi");
    static string FilePath => Path.Combine(DataDir, "settings.json");

    public bool ClipboardWelcomeShown { get; set; }
    public uint HotkeyModifiers { get; set; } = 0x1 | 0x2; // Alt + Ctrl
    public uint HotkeyKey { get; set; } = 0x56;            // V
    public bool ReplaceWinV { get; set; }
    public bool PasteOnClick { get; set; }
    public bool RevealAtTopEdge { get; set; } = true;
    public int MaxItems { get; set; } = 200;
    public int RetentionDays { get; set; }                 // 0 = keep forever
    // 0.17.0 · opt-in cold-history archive. Off by default so an upgrade keeps 0.16.0 behaviour;
    // when enabled, cold cards move to archive.json but remain searchable and are recalled on hit.
    public bool ArchiveEnabled { get; set; }
    public int ArchiveAfterDays { get; set; } = Archive.DefaultAfterDays;
    // 0.13.0 · multi-dimensional history budget. Oversize items are rejected at capture time;
    // totals are enforced by ClipStore.Sweep() on save and hourly. Defaults preserve 0.12.1 behaviour.
    public int MaxTextItemBytes { get; set; } = SizeLimits.DefaultMaxTextBytes;
    public long MaxTotalTextBytes { get; set; } = SizeLimits.DefaultMaxTotalTextBytes;
    public int MaxImageItemBytes { get; set; } = SizeLimits.DefaultMaxImageBytes;
    public long MaxImagePixels { get; set; } = SizeLimits.DefaultMaxImagePixels;
    public long MaxImageDiskBytes { get; set; } = SizeLimits.DefaultMaxImageDiskBytes;
    public List<string> ExcludedApps { get; set; } = new() { "1Password", "Bitwarden", "KeePass", "KeePassXC" };

    // Search. Both are local-only: no data leaves the machine, and turning them off keeps the
    // old behaviour (plain substring search, no provenance written into clips.json).
    public bool RecordSourceApp { get; set; } = true;  // also stores the clipboard format list
    public bool FuzzySearch { get; set; } = true;      // subsequence fallback when nothing matches
    public bool SmartTagging { get; set; } = true;     // local regex entity tags; nothing leaves the machine
    // 0.18.0 · key terms on the bottom of text cards; derived on demand, never stored in clips.json.
    public bool ShowKeywords { get; set; } = true;
    public int KeywordCount { get; set; } = 3;         // 1..Keywords.MaxCount

    // P2 · paste modes. Both global shortcuts are OFF by default: an unrequested Ctrl+3 or
    // Ctrl+Alt+Shift+V would otherwise hijack another application's shortcut.
    public bool MergeNumbering { get; set; }                    // "1. ", "2. " in merged text
    public bool QuickInsertEnabled { get; set; }
    public uint QuickInsertModifiers { get; set; } = 0x2;     // Ctrl
    public uint QuickInsertKey { get; set; } = 0x33;          // 3  → Ctrl+3
    public bool QuickInsertCopyOnly { get; set; }             // fallback: copy instead of typing
    public bool SequenceHotkeyEnabled { get; set; }
    public uint SequenceModifiers { get; set; } = 0x7;        // Ctrl+Alt+Shift
    public uint SequenceKey { get; set; } = 0x56;             // V  → Ctrl+Alt+Shift+V
    public int SequenceIntervalMs { get; set; } = 700;        // auto-sequence delay
    public bool SequenceCopyOnly { get; set; }                // fallback for terminals / RDP

    // Appearance. Defaults reproduce the original 绳忆 look exactly.
    public string ThemeName { get; set; } = "soft";        // soft | silver | linen | porcelain | graphite
    public string Accent { get; set; } = "blue";           // blue | terra | mint | navy
    public string CardColor { get; set; } = "auto";        // auto, or a #RRGGBB card colour
    public int RopeSag { get; set; } = 14;                 // 0..48, the horizontal arc's dip in DIPs (0.20.0)
    public int CardSizePercent { get; set; } = 100;        // 70..150
    // 0.20.0 · two full visual systems replace the old rope / peg style pairs.
    public string Ornament { get; set; } = Ornaments.Botanical; // botanical | linen
    // 0.14.0 fields are retained so older settings.json files deserialize cleanly; they are
    // migrated to Ornament on load and are no longer exposed in the UI.
    public string LineStyle { get; set; } = LineStyles.Hemp;
    public string PegStyle { get; set; } = PegStyles.Wood;

    // 0.7.0 · colour cards by content type and splice the rope's gradient from the cards
    // currently hanging in the viewport. Defaults keep an upgraded install looking exactly
    // like 0.6.1 until the user picks a scheme. 色值卡 / 图片卡 are never tinted.
    public string CardTintScheme { get; set; } = "off";    // "off" or one of CardTints.Schemes
    public bool RopeGradient { get; set; } = true;         // only active when a scheme is on
    public int RopeTintStrength { get; set; } = 70;        // 0..100
    public bool RopeGradientBanded { get; set; }           // false = smooth, true = hard seams
    public bool TintStickyNotes { get; set; }              // false = keep the user's paper colour
    public bool FineGrainedFileTints { get; set; }         // false = one colour for all files

    // Frequency ordering: after a card is used this many times within the window, it joins the
    // "frequently used" group at the front. 0 switches the whole feature off.
    public int FreqThreshold { get; set; } = 3;           // 0..20
    // 0.8.0: minutes, 1..129600 (90 days). The old key "FreqWindowDays" is migrated on load.
    public int FreqWindowMinutes { get; set; } = FreqWindow.DefaultMinutes;

    // Paper colour used when a new sticky note is created. "auto" follows the active theme.
    public string NoteColor { get; set; } = "auto";

    // 0.10.0 · local diagnostic log. Default = errors + key events. The log never contains
    // clipboard text, image bytes or full file paths, and is never uploaded.
    public bool DiagnosticsEnabled { get; set; } = true;
    public string DiagnosticsLevel { get; set; } = "standard"; // "errors" | "standard" | "verbose"

    // 0.11.0 · set when a corrupt file had to be quarantined, so the UI can tell the user once
    // instead of silently losing settings/history. Cleared by AppController after it reports.
    public static bool LoadRecovered { get; set; }
    // 0.13.0 · set when history was actually rebuilt from the rolling .bak, so the startup
    // notice can say "restored from backup" instead of the generic "some data was damaged".
    public static bool LoadRestored { get; set; }

    public static Settings Load()
    {
        try
        {
            var json = File.ReadAllText(FilePath);
            var s = new Settings();
            int bad = JsonRobust.MergeObject(json, s);   // one bad field no longer resets all fields
            s.MigrateLegacyWindow(json);
            s.MigrateOrnament(json);
            if (bad > 0)
            {
                LoadRecovered = true;
                Diag.Warn("settings", "bad fields ignored", ("fields", bad));
            }
            return s;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            LoadRecovered = AtomicFile.Quarantine(FilePath, DateTime.UtcNow);
            try { Diag.Warn("settings", "file unreadable, quarantined", ("recovered", LoadRecovered), ("error", e.GetType().Name)); }
            catch { /* logging must never break startup */ }
            return new();
        }
    }

    // 0.7.1 and earlier stored "FreqWindowDays": 1..90, default 7. Convert it to minutes so
    // an upgrade keeps the same effective window instead of silently shrinking 7 days to
    // 7 minutes. A file that already has the new key (or neither key) is left alone.
    void MigrateLegacyWindow(string json) =>
        FreqWindowMinutes = FreqWindow.FromLegacyJson(json, FreqWindowMinutes);

    // 0.20.0 · a save with no "Ornament" key comes from 0.19.0 or earlier. Map thin/dashed
    // rope or metal/dot peg to the restrained linen system; otherwise use the botanical one.
    void MigrateOrnament(string json)
    {
        if (json.Contains("\"Ornament\"", StringComparison.OrdinalIgnoreCase)) return;
        bool restrained = json.Contains("\"dashed\"", StringComparison.OrdinalIgnoreCase)
            || json.Contains("\"thread\"", StringComparison.OrdinalIgnoreCase)
            || json.Contains("\"metal\"", StringComparison.OrdinalIgnoreCase)
            || json.Contains("\"dot\"", StringComparison.OrdinalIgnoreCase);
        Ornament = restrained ? Ornaments.Linen : Ornaments.Botanical;
    }

    public void Save() => AtomicFile.WriteText(FilePath,
        JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));

    public Settings Clone() => JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(this))!;
}

static class HotkeyText
{
    // RegisterHotKey modifier bits match WPF's ModifierKeys: Alt=1, Ctrl=2, Shift=4, Win=8.
    public static string Modifiers(uint mods)
    {
        var s = "";
        if ((mods & 0x2) != 0) s += "Ctrl+";
        if ((mods & 0x1) != 0) s += "Alt+";
        if ((mods & 0x4) != 0) s += "Shift+";
        if ((mods & 0x8) != 0) s += "Win+";
        return s;
    }

    // Delegated to the dependency-free parser so the settings dialog, the tray balloon and the
    // README always spell a chord the same way.
    public static string Describe(uint mods, uint vk) => KeyChord.Describe(mods, vk);
}

static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(S.AppName) is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue(S.AppName, $"\"{Environment.ProcessPath}\"");
            else key.DeleteValue(S.AppName, false);
        }
    }
}
