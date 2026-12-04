using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Shengyi;

// Hidden message-only window: receives the global hotkey and clipboard notifications.
sealed class MessageWindow : IDisposable
{
    const int HotkeyId = 1, NoteHotkeyId = 2, NextHotkeyId = 3, InsertHotkeyId = 4, ProbeHotkeyId = 5;
    const uint NoRepeat = 0x4000;   // MOD_NOREPEAT
    const uint NoteMods = 0x1 | 0x2;
    const uint NoteVk = 0x4E;
    readonly HwndSource source;

    // Mirror of what is registered right now, so ProbeChord can release everything and
    // faithfully put it back. ClearHotkey() is also used while the settings window records
    // a new primary chord; that suspended state must NOT be resurrected by a probe.
    bool mainOn, noteOn, nextOn, insertOn;
    uint mainMods, mainVk, nextMods, nextVk, insertMods, insertVk;

    public event Action? Hotkey;
    public event Action? NoteHotkey;
    public event Action? NextHotkey;      // paste the next clip in a sequence
    public event Action? InsertHotkey;    // quick insert without touching the clipboard
    public event Action? ClipboardChanged;
    // 0.11.0 · raised once when a chord probe could not restore a previously working hotkey.
    public event Action? HotkeyRestoreFailed;
    bool restoreWarned;

    public MessageWindow()
    {
        source = new HwndSource(new HwndSourceParameters("shengyiMessages") { ParentWindow = new IntPtr(-3) });
        source.AddHook(Hook);
        Native.AddClipboardFormatListener(source.Handle);
    }

    IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY && wParam == NoteHotkeyId) { NoteHotkey?.Invoke(); handled = true; }
        else if (msg == Native.WM_HOTKEY && wParam == HotkeyId) { Hotkey?.Invoke(); handled = true; }
        else if (msg == Native.WM_HOTKEY && wParam == NextHotkeyId) { NextHotkey?.Invoke(); handled = true; }
        else if (msg == Native.WM_HOTKEY && wParam == InsertHotkeyId) { InsertHotkey?.Invoke(); handled = true; }
        else if (msg == Native.WM_CLIPBOARDUPDATE) ClipboardChanged?.Invoke();
        return IntPtr.Zero;
    }

    public bool SetHotkey(uint mods, uint vk)
    {
        ClearHotkey();
        mainMods = mods; mainVk = vk;
        mainOn = Native.RegisterHotKey(source.Handle, HotkeyId, mods | NoRepeat, vk);
        int err = mainOn ? 0 : Marshal.GetLastWin32Error();
        Diag.Write(mainOn ? DiagLevel.Info : DiagLevel.Warn, "hotkey", "main register",
            ("chord", HotkeyText.Describe(mods, vk)), ("mods", mods), ("vk", vk),
            ("ok", mainOn), ("win32", err), ("hint", "1409=already registered"));
        return mainOn;
    }

    public void ClearHotkey()
    {
        Native.UnregisterHotKey(source.Handle, HotkeyId);
        mainOn = false;
    }

    // A second, fixed chord for "new sticky note" — notes are for catching a thought at any
    // moment, including while the line is hidden and has no keyboard focus.
    public bool SetNoteHotkey()
    {
        Native.UnregisterHotKey(source.Handle, NoteHotkeyId); // idempotent: a repeat must not fail with 1409
        noteOn = Native.RegisterHotKey(source.Handle, NoteHotkeyId, NoteMods | NoRepeat, NoteVk);
        Diag.Write(noteOn ? DiagLevel.Info : DiagLevel.Warn, "hotkey", "note register",
            ("chord", HotkeyText.Describe(NoteMods, NoteVk)), ("ok", noteOn),
            ("win32", noteOn ? 0 : Marshal.GetLastWin32Error()));
        return noteOn;
    }

    // The two P2 shortcuts are optional and configured in Settings. MOD_NOREPEAT keeps a
    // held key from firing a whole sequence at once. Returning a per-chord result lets the
    // tray name the exact shortcut that lost a race for a chord.
    public AuxHotkeyResult SetAuxHotkeys(bool nextOnReq, uint nMods, uint nVk, bool insertOnReq, uint iMods, uint iVk)
    {
        ClearAuxHotkeys();
        nextMods = nMods; nextVk = nVk; insertMods = iMods; insertVk = iVk;
        int nextErr = 0, insertErr = 0;
        if (nextOnReq)
        {
            nextOn = Native.RegisterHotKey(source.Handle, NextHotkeyId, nextMods | NoRepeat, nextVk);
            if (!nextOn) nextErr = Marshal.GetLastWin32Error();
        }
        if (insertOnReq)
        {
            insertOn = Native.RegisterHotKey(source.Handle, InsertHotkeyId, insertMods | NoRepeat, insertVk);
            if (!insertOn) insertErr = Marshal.GetLastWin32Error();
        }
        Diag.Write(nextErr == 0 && insertErr == 0 ? DiagLevel.Info : DiagLevel.Warn, "hotkey", "aux register",
            ("next_requested", nextOnReq), ("next_ok", nextOn), ("next_win32", nextErr),
            ("insert_requested", insertOnReq), ("insert_ok", insertOn), ("insert_win32", insertErr));
        return new AuxHotkeyResult(!nextOnReq || nextOn, !insertOnReq || insertOn);
    }

    public void ClearAuxHotkeys()
    {
        Native.UnregisterHotKey(source.Handle, NextHotkeyId);
        Native.UnregisterHotKey(source.Handle, InsertHotkeyId);
        nextOn = insertOn = false;
    }

    // Windows has no "is this chord free?" API: the only authoritative answer is to try
    // RegisterHotKey (failure = ERROR_HOTKEY_ALREADY_REGISTERED, 1409). Our own four
    // chords would always look taken, so release them for the duration of the probe.
    // Verified on Windows 11: UnregisterHotKey followed by re-registering the same id and
    // chord succeeds, and MOD_NOREPEAT does not change a chord's identity.
    public bool ProbeChord(uint mods, uint vk)
    {
        bool hadMain = mainOn, hadNote = noteOn, hadNext = nextOn, hadInsert = insertOn;
        var hwnd = source.Handle;
        foreach (int id in new[] { HotkeyId, NoteHotkeyId, NextHotkeyId, InsertHotkeyId })
            Native.UnregisterHotKey(hwnd, id);

        bool free = Native.RegisterHotKey(hwnd, ProbeHotkeyId, mods | NoRepeat, vk);
        int err = free ? 0 : Marshal.GetLastWin32Error();
        if (free) Native.UnregisterHotKey(hwnd, ProbeHotkeyId);

        if (hadMain) mainOn = Native.RegisterHotKey(hwnd, HotkeyId, mainMods | NoRepeat, mainVk);
        if (hadNote) noteOn = Native.RegisterHotKey(hwnd, NoteHotkeyId, NoteMods | NoRepeat, NoteVk);
        if (hadNext) nextOn = Native.RegisterHotKey(hwnd, NextHotkeyId, nextMods | NoRepeat, nextVk);
        if (hadInsert) insertOn = Native.RegisterHotKey(hwnd, InsertHotkeyId, insertMods | NoRepeat, insertVk);
        // Debug level: probes fire on every keystroke in the chord field. Verbose mode only.
        Diag.Debug("hotkey", "probe",
            ("chord", HotkeyText.Describe(mods, vk)), ("free", free), ("win32", err),
            ("restored_main", mainOn), ("restored_note", noteOn),
            ("restored_next", nextOn), ("restored_insert", insertOn));
        // 0.11.0 · a chord grabbed by another app during the probe would otherwise leave a
        // previously working shortcut silently dead until restart. Report the edge once.
        bool lost = (hadMain && !mainOn) || (hadNote && !noteOn)
                 || (hadNext && !nextOn) || (hadInsert && !insertOn);
        if (lost && !restoreWarned)
        {
            restoreWarned = true;
            Diag.Warn("hotkey", "probe lost a registered chord",
                ("main", mainOn), ("note", noteOn), ("next", nextOn), ("insert", insertOn));
            HotkeyRestoreFailed?.Invoke();
        }
        else if (!lost) restoreWarned = false;
        return free;
    }

    public void Dispose()
    {
        ClearHotkey();
        Native.UnregisterHotKey(source.Handle, NoteHotkeyId);
        noteOn = false;
        ClearAuxHotkeys();
        Native.RemoveClipboardFormatListener(source.Handle);
        source.Dispose();
    }
}

// Win+V is reserved by Windows, so RegisterHotKey can't have it; a low-level hook takes it instead.
// Only installed while the setting is on.
sealed class KeyboardHook : IDisposable
{
    const int VK_V = 0x56, VK_ESCAPE = 0x1B;
    readonly Native.HookProc proc;
    readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    IntPtr hook;
    bool swallowing;

    public event Action? WinV;
    public event Action? Escape;

    // Only while a paste sequence is running. Esc is swallowed so it cancels the sequence instead
    // of reaching the target app; the hook is enabled on demand by AppController.
    public bool EscapeEnabled { get; set; }

    public KeyboardHook() => proc = Callback;

    public bool Enabled
    {
        get => hook != IntPtr.Zero;
        set
        {
            if (value == Enabled) return;
            if (value) hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, proc, Native.GetModuleHandle(null), 0);
            else
            {
                Native.UnhookWindowsHookEx(hook);
                hook = IntPtr.Zero;
            }
        }
    }

    IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var k = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            bool injected = (k.flags & 0x10) != 0;
            if (EscapeEnabled && k.vkCode == VK_ESCAPE && !injected)
            {
                if ((int)wParam is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN)
                    dispatcher.BeginInvoke(() => Escape?.Invoke());
                return new IntPtr(1); // swallow both press and release
            }
            if (k.vkCode == VK_V && !injected)
            {
                bool down = (int)wParam is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN;
                if (down && (swallowing || WinOnly()))
                {
                    if (!swallowing)
                    {
                        swallowing = true;
                        dispatcher.BeginInvoke(Fire);
                    }
                    return new IntPtr(1);
                }
                if (!down && swallowing)
                {
                    swallowing = false;
                    return new IntPtr(1);
                }
            }
        }
        return Native.CallNextHookEx(hook, code, wParam, lParam);
    }

    static bool WinOnly() => (Native.KeyDown(0x5B) || Native.KeyDown(0x5C))
        && !Native.KeyDown(0x10) && !Native.KeyDown(0x11) && !Native.KeyDown(0x12);

    void Fire()
    {
        // A stray key between Win down and Win up keeps the Start menu from opening on release.
        Native.SendKeys((0xE8, false), (0xE8, true));
        WinV?.Invoke();
    }

    public void Dispose() => Enabled = false;
}

// Records everything copied: text (with its formatting), links, colours, images and files.
sealed class ClipboardWatcher
{
    public const string SelfFormat = "shengyi.Self";
    static readonly uint SelfId = Native.RegisterClipboardFormat(SelfFormat);
    static readonly uint ExcludeFormat = Native.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    static readonly uint ViewerIgnoreFormat = Native.RegisterClipboardFormat("Clipboard Viewer Ignore");
    static readonly uint HistoryFormat = Native.RegisterClipboardFormat("CanIncludeInClipboardHistory");
    const int MaxRich = 4_000_000;
    // 0.13.0 · capture limits come from Settings so the budget panel actually governs capture.
    int MaxText => Math.Max(1, settings().MaxTextItemBytes);
    int MaxImageBytes => Math.Max(1, settings().MaxImageItemBytes);
    long MaxImagePixels => Math.Max(1, settings().MaxImagePixels);
    // Standard clipboard format ids (Win32 CF_* constants) used by the pre-read size probe.
    const uint CfUnicodeText = 13, CfDib = 8, CfDibV5 = 17;
    // 0.13.0 · application cache roots for the "single cached image = image card" rule.
    static readonly string[] CacheFolders =
    {
        Path.GetTempPath(),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
    };

    readonly Func<Settings> settings;
    readonly Action<ClipItem, BitmapSource?> onClip;
    readonly DispatcherTimer settle = new() { Interval = TimeSpan.FromMilliseconds(150) };
    // 0.11.0 · clipboard retries used Thread.Sleep(60) on the UI thread (up to 300 ms freeze).
    // A dispatcher timer spreads the same 5 attempts over ticks without blocking rendering.
    readonly DispatcherTimer retry = new() { Interval = TimeSpan.FromMilliseconds(60) };
    int retriesLeft;
    string? owner;

    public DateTime PausedUntil { get; set; } = DateTime.MinValue;
    public bool Paused => DateTime.Now < PausedUntil;

    public ClipboardWatcher(Func<Settings> settings, Action<ClipItem, BitmapSource?> onClip)
    {
        this.settings = settings;
        this.onClip = onClip;
        settle.Tick += (_, _) => { settle.Stop(); retriesLeft = 5; TryRead(); };
        retry.Tick += (_, _) => { if (retriesLeft <= 0) retry.Stop(); else TryRead(); };
    }

    // Wait a moment so the owner finishes putting all its formats on the clipboard.
    public void Notify()
    {
        if (Paused) return;
        owner = Native.ProcessName(Native.GetClipboardOwner()) ?? Native.ProcessName(Native.GetForegroundWindow());
        settle.Stop();
        settle.Start();
    }

    bool Excluded(string? app)
    {
        if (app == null) return false;
        foreach (var raw in settings().ExcludedApps)
        {
            var name = raw.Trim();
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            if (name.Length > 0 && string.Equals(name, app, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    // One attempt per call; a locked clipboard schedules the next retry on the dispatcher instead
    // of sleeping on the UI thread. Net behaviour (5 attempts, 60 ms apart) is unchanged.
    void TryRead()
    {
        // Our own copies, and entries that password managers mark private.
        if (Native.IsClipboardFormatAvailable(SelfId) || Native.IsClipboardFormatAvailable(ExcludeFormat)
            || Native.IsClipboardFormatAvailable(ViewerIgnoreFormat) || Excluded(owner)) { retry.Stop(); return; }
        try { retry.Stop(); Capture(); }
        catch (Exception e) when (e is ExternalException or IOException)
        {
            retriesLeft--;
            if (retriesLeft > 0) retry.Start();
            else Diag.Warn("clipboard.capture", "all retries failed, clipboard locked",
                ("attempts", 5), ("error", e.GetType().Name));
        }
    }

    void Capture()
    {
        if (Native.IsClipboardFormatAvailable(HistoryFormat)
            && Clipboard.GetData("CanIncludeInClipboardHistory") is MemoryStream h
            && h.Length >= 4 && new BinaryReader(h).ReadInt32() == 0) return;

        // 0.13.0 · gather the four signals first, then let the pure policy decide the kind.
        // The old order checked files first, so a chat app copying an image (which puts both a
        // cached file path and a bitmap) was filed as a file card.
        string[] formats = Array.Empty<string>();
        try { formats = Clipboard.GetDataObject()?.GetFormats(false) ?? Array.Empty<string>(); }
        catch (Exception e) when (e is ExternalException or IOException or UnauthorizedAccessException)
        {
            Diag.Debug("clipboard.capture", "format list unavailable", ("error", e.GetType().Name));
        }
        bool hasText = Clipboard.ContainsText();
        bool hasImage = Clipboard.ContainsImage() || HasRawImage();
        bool isRichText = formats.Any(f => f.Equals("Rich Text Format", StringComparison.OrdinalIgnoreCase)
                                        || f.Equals("Csv", StringComparison.OrdinalIgnoreCase)
                                        || f.Equals(TextDataFormat.Html.ToString(), StringComparison.OrdinalIgnoreCase));
        string[]? files = null;
        if (Clipboard.ContainsFileDropList())
        {
            var list = Clipboard.GetFileDropList().Cast<string>().Where(f => !string.IsNullOrEmpty(f)).ToArray();
            if (list.Length > 0) files = list;
        }
        // HasRawImage()/ContainsImage() are cheap; a registered raw-image format may still be
        // present when WPF's ContainsImage() returns false, so combine both rather than trusting one.
        bool singleCached = files is { Length: 1 }
            && ClipboardContentPolicy.IsCachedImage(files[0], CacheFolders);
        var choice = ClipboardContentPolicy.Choose(files?.Length ?? 0, hasText, hasImage, isRichText, singleCached);

        switch (choice)
        {
            case ClipChoice.Text:
                CaptureText();
                return;
            case ClipChoice.Files:
                if (files != null) onClip(Enrich(new ClipItem
                {
                    Kind = ClipKind.Files, Files = files.ToList(), Hash = Classify.HashFiles(files),
                }), null);
                return;
            case ClipChoice.ImageFile:
                // Single cached image file: read its bytes and treat it as an image, not a path.
                if (files != null && ReadCachedImageFile(files[0]) is { } cached)
                    StoreImage(cached);
                return;
            case ClipChoice.Image:
                if (ReadImage() is { } image) StoreImage(image);
                return;
        }
    }

    void StoreImage(CapturedImage image) => onClip(Enrich(new ClipItem
    {
        Kind = ClipKind.Image,
        Hash = ImageHash.Of(image.Bitmap),
        ImageFormat = image.FormatId,
        OriginalBytes = image.Bytes,
    }), image.Bitmap);

    // A chat app's cached image file is read as raw bytes and decoded through the same path as a
    // native clipboard image; the original bytes are kept so pasting stays lossless.
    CapturedImage? ReadCachedImageFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxImageBytes) return null;
            var bytes = File.ReadAllBytes(path);
            if (Decode(new MemoryStream(bytes)) is not { } bmp) return null;
            if (!WithinPixelLimit(bmp)) return null;
            // An unknown cache extension (.tmp, hash-only names, ...) still decodes fine, but we
            // must not label its bytes as a format we didn't verify. Re-encode those to PNG so the
            // file name (.png), FormatId (null) and on-disk bytes always agree.
            string? id = ImageFormats.FromExtension(Path.GetExtension(path));
            if (id == null)
            {
                var encoded = new MemoryStream();
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bmp));
                png.Save(encoded);
                bytes = encoded.ToArray();
            }
            return new CapturedImage { Bitmap = bmp, Bytes = bytes, FormatId = id };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Diag.Warn("clipboard.capture", "cached image file unreadable", ("error", e.GetType().Name));
            return null;
        }
    }

    void CaptureText()
    {
        // 0.13.0 · check the raw memory block BEFORE GetText() copies a huge string into managed
        // memory. GlobalSize==0 means the format is absent or the clipboard was locked; in that
        // case fall through to the old read-then-check behaviour rather than dropping a copy.
        long raw = Native.ClipboardDataSize(CfUnicodeText);
        if (raw > SizeLimits.TextDataLimit(MaxText))
        {
            Diag.Warn("clipboard.capture", "text rejected by pre-check", ("bytes", raw), ("limit", MaxText));
            return;
        }
        var text = Clipboard.GetText();
        if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > MaxText) return;
        onClip(Enrich(new ClipItem
        {
            Kind = Classify.Text(text),
            Text = text,
            Html = Rich(TextDataFormat.Html),
            Rtf = Rich(TextDataFormat.Rtf),
            Hash = Classify.HashText(text),
        }), null);
    }

    bool WithinPixelLimit(BitmapSource bmp) =>
        SizeLimits.WithinPixelLimit(bmp.PixelWidth, bmp.PixelHeight, MaxImagePixels);

    // Attach the provenance that makes "只搜浏览器里复制的内容" possible. The owner was already
    // sampled in Notify(); the format list is best-effort and never blocks a capture.
    ClipItem Enrich(ClipItem item)
    {
        // Provenance is optional for privacy. The file category is deliberately NOT set here:
        // ClipStore.Add derives it for every caller, including screenshots and old history.
        if (!settings().RecordSourceApp) return item;
        item.SourceApp = owner;
        item.Formats = ReadFormats();
        return item;
    }

    static List<string>? ReadFormats()
    {
        try
        {
            var names = Clipboard.GetDataObject()?.GetFormats(false) ?? Array.Empty<string>();
            var list = names.Where(n => !string.IsNullOrWhiteSpace(n) && n.Length <= 64)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(24).ToList();
            return list.Count == 0 ? null : list;
        }
        catch (Exception e) when (e is ExternalException or IOException or UnauthorizedAccessException)
        {
            Diag.Debug("clipboard.capture", "format list unavailable", ("error", e.GetType().Name));
            return null;
        }
    }

    static string? Rich(TextDataFormat format)
    {
        if (!Clipboard.ContainsText(format)) return null;
        var s = Clipboard.GetText(format);
        return string.IsNullOrEmpty(s) || s.Length > MaxRich ? null : s;
    }

    // Some apps publish PNG/JFIF/GIF without a CF_BITMAP, so ContainsImage() alone is not enough.
    static bool HasRawImage()
    {
        try
        {
            var formats = Clipboard.GetDataObject()?.GetFormats(false) ?? Array.Empty<string>();
            foreach (var f in formats)
                if (ImageFormats.TryMatch(f, out _)) return true;
        }
        catch (ExternalException e)
        {
            Diag.Debug("clipboard.capture", "raw image probe failed", ("error", e.GetType().Name));
        }
        return false;
    }

    // The decoded bitmap is for the card and the fingerprint; the raw bytes (when the source app
    // supplied a real image file) are what we store and later put back on the clipboard.
    sealed class CapturedImage
    {
        public BitmapSource Bitmap = null!;
        public byte[]? Bytes;
        public string? FormatId;
    }

    CapturedImage? ReadImage()
    {
        string[] formats = Array.Empty<string>();
        string flavours = "";
        try
        {
            formats = Clipboard.GetDataObject()?.GetFormats(false) ?? Array.Empty<string>();
            flavours = string.Join(",", formats.Take(12));
            string? id = ImageFormats.Best(formats, out string? readFormat);
            if (id != null && readFormat != null)
            {
                // 0.13.0 · GlobalSize before GetData(), so an oversized image is never copied.
                long raw = Native.ClipboardDataSize(Native.RegisterClipboardFormat(readFormat));
                if (raw > MaxImageBytes)
                {
                    Diag.Warn("clipboard.capture", "image rejected by pre-check",
                        ("fmt", id), ("bytes", raw), ("limit", MaxImageBytes));
                    return null;
                }
            }
            if (id != null && readFormat != null && Clipboard.GetData(readFormat) is MemoryStream stream)
            {
                var bytes = stream.ToArray();
                if (bytes.Length > 0 && bytes.Length <= MaxImageBytes
                    && Decode(new MemoryStream(bytes)) is { } exact && WithinPixelLimit(exact))
                {
                    Diag.Info("clipboard.capture", "image native format",
                        ("fmt", id), ("bytes", bytes.Length), ("flavours", flavours));
                    return new CapturedImage { Bitmap = exact, Bytes = bytes, FormatId = id };
                }
                Diag.Warn("clipboard.capture", "native image rejected",
                    ("fmt", id ?? "none"), ("bytes", bytes.Length), ("limit", MaxImageBytes));
            }
        }
        catch (Exception e) when (e is ExternalException or IOException or UnauthorizedAccessException)
        {
            Diag.Warn("clipboard.capture", "native image read threw, falling back",
                ("error", e.GetType().Name), ("flavours", flavours));
        }

        // CF_DIB and friends have no file header, or the format is one WPF cannot decode. A
        // lossless PNG conversion keeps the pixels (and still restores the image on paste).
        // This is the ONLY source of history images with ImageFormat=null — worth logging.
        try
        {
            // 0.13.0 · an uncompressed DIB can be enormous; check the block before GDI+ decodes it.
            long dib = Math.Max(Native.ClipboardDataSize(CfDibV5), Native.ClipboardDataSize(CfDib));
            if (dib > SizeLimits.DibByteLimit(MaxImageBytes))
            {
                Diag.Warn("clipboard.capture", "DIB rejected by pre-check", ("bytes", dib), ("limit", MaxImageBytes));
                return null;
            }
            using var img = Forms.Clipboard.GetImage();
            if (img == null)
            {
                Diag.Warn("clipboard.capture", "GDI+ returned no image", ("flavours", flavours));
                return null;
            }
            if (!SizeLimits.WithinPixelLimit(img.Width, img.Height, MaxImagePixels))
            {
                Diag.Warn("clipboard.capture", "image rejected by pixel limit", ("w", img.Width), ("h", img.Height));
                return null;
            }
            var ms = new MemoryStream();
            img.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            if (Decode(ms) is not { } converted)
            {
                Diag.Warn("clipboard.capture", "converted PNG undecodable");
                return null;
            }
            Diag.Info("clipboard.capture", "image fallback to PNG (FormatId=null)",
                ("reason", "no usable native image file"), ("flavours", flavours),
                ("hint", "legacy history with null ImageFormat is PNG on disk"));
            return new CapturedImage { Bitmap = converted, Bytes = null, FormatId = null };
        }
        catch (Exception e) when (e is ExternalException or IOException or System.ComponentModel.Win32Exception)
        {
            Diag.Warn("clipboard.capture", "GDI+ fallback failed", ("error", e.GetType().Name));
            return null;
        }
    }

    static BitmapSource? Decode(Stream s)
    {
        try
        {
            s.Position = 0;
            var frame = BitmapDecoder.Create(s, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            frame.Freeze();
            return frame;
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or IOException or ArgumentException)
        {
            Diag.Debug("clipboard.capture", "WIC decode failed", ("error", e.GetType().Name));
            return null;
        }
    }
}
