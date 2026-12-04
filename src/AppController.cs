using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Shengyi;

// Wires everything together and owns the tray icon.
sealed class AppController : IDisposable
{
    readonly Application app;
    readonly List<LineWindow> windows = new();
    // 0.12.0 · Program already loaded settings for Diag.Init; taking it as a constructor arg
    // avoids a second synchronous read+merge of settings.json on the startup critical path.
    Settings settings;
    ClipStore store = null!;
    RevealController reveal = null!;
    Actions actions = null!;
    MessageWindow messages = null!;
    KeyboardHook hook = null!;
    ClipboardWatcher clipboard = null!;
    Forms.NotifyIcon tray = null!;
    Forms.ToolStripMenuItem toggleItem = null!, pauseItem = null!, resumeItem = null!;
    bool settingsOpen;
    bool noteHotkeyFailed;
    AuxHotkeyResult auxResult = new(true, true);

    public AppController(Application app, Settings? boot = null)
    {
        this.app = app;
        settings = boot ?? Settings.Load();
    }

    public void Start()
    {
        Theme.Apply(settings); // must run before any window or card is built
        store = new ClipStore(() => settings);
        reveal = new RevealController(() => windows, () => settings.RevealAtTopEdge);
        actions = new Actions(store, reveal, () => settings);
        BuildWindows();
        SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;

        messages = new MessageWindow();
        messages.Hotkey += reveal.Toggle;
        messages.NoteHotkey += () => actions.NewSticky();
        messages.HotkeyRestoreFailed += () => tray.ShowBalloonTip(8000, S.AppName, S.HotkeyRestoredFailed, Forms.ToolTipIcon.Warning);
        messages.NextHotkey += () => actions.SequenceNext();
        messages.InsertHotkey += () => actions.QuickInsert();
        hook = new KeyboardHook { Enabled = settings.ReplaceWinV };
        hook.WinV += reveal.Toggle;
        hook.Escape += () => actions.StopSequence();
        clipboard = new ClipboardWatcher(() => settings, store.Add);
        messages.ClipboardChanged += clipboard.Notify;
        actions.SequenceChanged += SyncHook;

        BuildTray();
        // 0.13.0 · mirror action messages into the open line as well: a tray balloon is often
        // swallowed by the notification centre, which made a delete or a failed copy look dead.
        actions.Notify = msg =>
        {
            tray.ShowBalloonTip(3000, S.AppName, msg, Forms.ToolTipIcon.Info);
            foreach (var w in windows) w.ShowBanner(msg);
        };
        ApplyAuxHotkeys();
        bool mainOk = messages.SetHotkey(settings.HotkeyModifiers, settings.HotkeyKey);
        ReportHotkeyFailures(mainOk, false);
        if (!settings.ClipboardWelcomeShown)
        {
            settings.ClipboardWelcomeShown = true;
            settings.Save();
            tray.ShowBalloonTip(5000, S.AppName, string.Format(S.Welcome, CurrentHotkey), Forms.ToolTipIcon.Info);
        }
        // 0.11.0 · tell the user once when a corrupt settings/history file was quarantined.
        if (Settings.LoadRecovered)
        {
            bool restored = Settings.LoadRestored;
            Settings.LoadRecovered = false;
            Settings.LoadRestored = false;
            tray.ShowBalloonTip(8000, S.AppName, restored ? S.DataRestored : S.DataRecovered, Forms.ToolTipIcon.Warning);
        }
        reveal.Start();
        LogStartup();
    }

    string CurrentHotkey => HotkeyText.Describe(settings.HotkeyModifiers, settings.HotkeyKey);
    string VersionText => typeof(AppController).Assembly.GetName().Version?.ToString() ?? "unknown";

    // A whitelist of non-sensitive runtime state. Clipboard text, image bytes, excluded app
    // names and full paths are intentionally absent — from both the log and the export.
    void LogStartup()
    {
        Diag.Info("boot", "startup complete",
            ("edge_reveal", settings.RevealAtTopEdge),
            ("record_source", settings.RecordSourceApp),
            ("quick_insert", settings.QuickInsertEnabled),
            ("sequence_hotkey", settings.SequenceHotkeyEnabled),
            ("win_v", settings.ReplaceWinV),
            ("tint_scheme", settings.CardTintScheme),
            ("freq_window_minutes", settings.FreqWindowMinutes),
            ("hotkey", CurrentHotkey));
        Diag.Info("boot", "dpi", ("mode", "PerMonitorV2 (app.manifest)"));
        LogDisplays("enumerate");
    }

    void LogDisplays(string reason)
    {
        var screens = Forms.Screen.AllScreens;
        Diag.Info("display", reason, ("count", screens.Length));
        for (int i = 0; i < screens.Length; i++)
            Diag.Info("display", "screen", ("index", i),
                ("bounds", screens[i].Bounds.ToString()), ("primary", screens[i].Primary));
    }

    // Both P2 global chords are optional. Registering them is idempotent: unregister first, so
    // toggling a setting off really releases the key instead of leaving a stale binding.
    void ApplyAuxHotkeys()
    {
        auxResult = messages.SetAuxHotkeys(
            settings.SequenceHotkeyEnabled, settings.SequenceModifiers, settings.SequenceKey,
            settings.QuickInsertEnabled, settings.QuickInsertModifiers, settings.QuickInsertKey);
    }

    // A tray balloon is easily swallowed by the notification centre, and the old one did
    // not even say WHICH chord was dead. Name every failed shortcut and show a modal box;
    // at startup defer it so Start() can finish registering the remaining hotkeys first.
    void ReportHotkeyFailures(bool mainOk, bool interactive)
    {
        string[] failed = HotkeyCheck.FailedChords(
            mainOk, string.Format(S.HotkeyFailedMain, CurrentHotkey),
            !noteHotkeyFailed, string.Format(S.HotkeyFailedNote, HotkeyText.Describe(0x3, 0x4E)),
            settings.SequenceHotkeyEnabled, auxResult.NextOk,
                string.Format(S.HotkeyFailedNext, HotkeyText.Describe(settings.SequenceModifiers, settings.SequenceKey)),
            settings.QuickInsertEnabled, auxResult.InsertOk,
                string.Format(S.HotkeyFailedInsert, HotkeyText.Describe(settings.QuickInsertModifiers, settings.QuickInsertKey)));
        if (failed.Length == 0) return;
        string msg = string.Format(S.HotkeyFailedDetail, string.Join("\n", failed));
        // 0.12.0 · the modal box alone is enough; showing an 8 s balloon as well was a duplicate
        // interruption on every startup. One channel, one message.
        Action show = () => MessageBox.Show(msg, S.AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        if (interactive) show();
        else app.Dispatcher.BeginInvoke(show);
    }

    // Esc only cancels a running paste sequence, and the low-level hook is installed on demand
    // for that purpose — a user who never enables Win+V should still be able to press Esc.
    void SyncHook()
    {
        bool running = actions.SequenceActive;
        hook.EscapeEnabled = running;
        hook.Enabled = settings.ReplaceWinV || running;
    }

    void OnDisplaysChanged(object? sender, EventArgs e)
    {
        // Docking / undocking / scaling changes are exactly when stale Screen.Bounds would
        // make the top-edge hot strip unreachable. Record both the event and the new geometry.
        Diag.Info("display", "DisplaySettingsChanged");
        LogDisplays("changed");
        app.Dispatcher.BeginInvoke(BuildWindows);
    }

    void BuildWindows()
    {
        foreach (var w in windows) w.Close();
        windows.Clear();
        foreach (var screen in Forms.Screen.AllScreens)
        {
            var w = new LineWindow(screen, store, actions, () => settings);
            w.Dismissed += reveal.RetractAll;
            windows.Add(w);
            Diag.Info("display", "window", ("index", windows.Count - 1),
                ("scale", w.Scale), ("bounds", screen.Bounds.ToString()));
        }
    }

    void BuildTray()
    {
        var menu = new Forms.ContextMenuStrip();
        toggleItem = new Forms.ToolStripMenuItem(S.ToggleLine, null, (_, _) => reveal.Toggle());
        pauseItem = new Forms.ToolStripMenuItem(S.Pause);
        pauseItem.DropDownItems.Add(S.Pause10, null, (_, _) => PauseFor(TimeSpan.FromMinutes(10)));
        pauseItem.DropDownItems.Add(S.Pause60, null, (_, _) => PauseFor(TimeSpan.FromHours(1)));
        pauseItem.DropDownItems.Add(S.PauseManual, null, (_, _) => { clipboard.PausedUntil = DateTime.MaxValue; UpdatePause(); });
        resumeItem = new Forms.ToolStripMenuItem(S.Resume, null, (_, _) => { clipboard.PausedUntil = DateTime.MinValue; UpdatePause(); });

        menu.Items.Add(toggleItem);
        var noteItem = new Forms.ToolStripMenuItem(S.NewSticky, null, (_, _) => actions.NewSticky());
        if (messages.SetNoteHotkey()) noteItem.ShortcutKeyDisplayString = HotkeyText.Describe(0x3, 0x4E);
        else noteHotkeyFailed = true;
        menu.Items.Add(noteItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(pauseItem);
        menu.Items.Add(resumeItem);
        menu.Items.Add(new Forms.ToolStripMenuItem(S.SettingsMenu, null, (_, _) => OpenSettings()));
        menu.Items.Add(new Forms.ToolStripMenuItem(S.OpenFolder, null, (_, _) =>
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Settings.DataDir}\"") { UseShellExecute = true })));
        menu.Items.Add(new Forms.ToolStripMenuItem(S.DiagExportMenu, null, (_, _) => ExportDiagnostics()));
        menu.Items.Add(new Forms.ToolStripMenuItem(S.ClearLine, null, (_, _) => ClearHistory()));
        menu.Items.Add(new Forms.ToolStripMenuItem(S.ResetUsage, null, (_, _) => ResetUsage()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem(S.Quit, null, (_, _) => app.Shutdown()));
        menu.Opening += (_, _) => UpdatePause();

        tray = new Forms.NotifyIcon { Icon = Art.TrayIcon(), Text = S.AppName, ContextMenuStrip = menu, Visible = true };
        // 0.12.0 · a double-click on the tray icon fired MouseClick twice, so Toggle() ran twice
        // and the line flashed open-then-closed. The second click of a double-click reports
        // Clicks==2; ignore it so one physical double-click still toggles exactly once.
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left && e.Clicks == 1) reveal.Toggle(); };
        UpdateShortcutLabel();
        UpdatePause();
    }

    // Local-only bundle: runtime state + the rolled log files. Nothing is uploaded; the user
    // decides where to save it and whether to attach it to a bug report.
    void ExportDiagnostics()
    {
        using var dlg = new Forms.SaveFileDialog
        {
            Title = S.DiagExportTitle,
            FileName = $"shengyi-diag-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
            Filter = "Zip files (*.zip)|*.zip",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        };
        if (dlg.ShowDialog() != Forms.DialogResult.OK) return;
        try
        {
            var info = new Dictionary<string, string>
            {
                ["app_version"] = VersionText,
                ["os"] = Environment.OSVersion.VersionString,
                ["runtime"] = Environment.Version.ToString(),
                ["dpi_awareness"] = "PerMonitorV2 (app.manifest)",
                ["screens"] = string.Join(" ; ", Forms.Screen.AllScreens.Select(s => s.Bounds.ToString())),
                ["diag_mode"] = Diag.ModeId(Diag.Mode),
                ["settings.reveal_at_top_edge"] = settings.RevealAtTopEdge.ToString(),
                ["settings.record_source_app"] = settings.RecordSourceApp.ToString(),
                ["settings.quick_insert_enabled"] = settings.QuickInsertEnabled.ToString(),
                ["settings.sequence_hotkey_enabled"] = settings.SequenceHotkeyEnabled.ToString(),
                ["settings.freq_window_minutes"] = settings.FreqWindowMinutes.ToString(),
                ["settings.card_tint_scheme"] = settings.CardTintScheme,
            };
            Diag.Export(dlg.FileName, info);
            Diag.Info("diag", "bundle exported", ("log_files", Diag.Files().Count));
            tray.ShowBalloonTip(3500, S.AppName, string.Format(S.DiagExportDone, dlg.FileName), Forms.ToolTipIcon.Info);
        }
        catch (Exception e)
        {
            Diag.Crash("diag.export", e);
            MessageBox.Show(e.Message, S.AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    void PauseFor(TimeSpan span)
    {
        clipboard.PausedUntil = DateTime.Now + span;
        UpdatePause();
    }

    void UpdatePause()
    {
        bool paused = clipboard.Paused;
        pauseItem.Text = !paused ? S.Pause
            : clipboard.PausedUntil == DateTime.MaxValue ? S.PausedForever
            : string.Format(S.PausedUntil, clipboard.PausedUntil);
        pauseItem.Checked = paused;
        resumeItem.Visible = paused;
        tray.Text = paused ? $"{S.AppName} — {pauseItem.Text}" : S.AppName;
    }

    void UpdateShortcutLabel() => toggleItem.ShortcutKeyDisplayString = CurrentHotkey;

    void OpenSettings()
    {
        if (settingsOpen) return;
        settingsOpen = true;
        reveal.RetractAll();
        var w = new SettingsWindow(settings, Autostart.Enabled, messages.ClearHotkey,
            () => messages.SetHotkey(settings.HotkeyModifiers, settings.HotkeyKey),
            messages.ProbeChord,
            () => store.Usage,
            store.SweepPreview);
        bool ok = w.ShowDialog() == true;
        settingsOpen = false;
        if (!ok) return;

        var next = w.Result;
        if (!messages.SetHotkey(next.HotkeyModifiers, next.HotkeyKey))
        {
            MessageBox.Show(string.Format(S.HotkeyFailed, HotkeyText.Describe(next.HotkeyModifiers, next.HotkeyKey)),
                S.AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            next.HotkeyModifiers = settings.HotkeyModifiers;
            next.HotkeyKey = settings.HotkeyKey;
            messages.SetHotkey(next.HotkeyModifiers, next.HotkeyKey);
        }
        settings = next;
        settings.Save();
        Diag.Configure(Diag.ParseMode(settings.DiagnosticsEnabled, settings.DiagnosticsLevel));
        store.RefreshTags();   // re-recognise history when 智能标签 was toggled
        Theme.Apply(settings); // repaints every line window and rebuilds its cards
        ApplyAuxHotkeys();     // pick up the two optional paste-mode chords
        noteHotkeyFailed = !messages.SetNoteHotkey(); // idempotent re-register after a chord probe
        ReportHotkeyFailures(true, true); // main chord's failure was handled above + rolled back
        SyncHook();            // Win+V / Esc hook follows the saved settings and any live sequence
        try { Autostart.Enabled = w.StartWithWindows; }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException) { }
        int trimmed = store.Sweep();
        if (trimmed > 0) actions.Notify?.Invoke(string.Format(S.BudgetTrimmed, trimmed));
        UpdateShortcutLabel();
    }

    void ClearHistory()
    {
        int count = 0;
        foreach (var item in store.Items) if (!item.IsFront) count++;
        if (count == 0) return;
        var answer = MessageBox.Show(string.Format(S.ClearConfirm, count), S.AppName, MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.OK)
        {
            store.ClearUnpinned();
            actions.Notify?.Invoke(string.Format(S.RemovedMany, count));
        }
    }

    void ResetUsage()
    {
        int used = store.Items.Count(i => i.TotalUses > 0);
        var answer = MessageBox.Show(string.Format(S.ResetUsageConfirm, used), S.AppName,
            MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.OK) store.ResetUsage();
    }

    public void Dispose()
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
        reveal?.Stop();
        if (tray != null) { tray.Visible = false; tray.Dispose(); }
        hook?.Dispose();
        messages?.Dispose();
        store?.Dispose();
    }
}

static class Art
{
    // The app icon, embedded from assets/shengyi.ico; the size that suits the tray is picked from it.
    public static Drawing.Icon TrayIcon()
    {
        using var stream = typeof(Art).Assembly.GetManifestResourceStream("shengyi.ico")!;
        return new Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
    }
}
