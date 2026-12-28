using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Shengyi;

enum Filter { All, Text, Images, Links, Files, Pinned, Sticky, Tags }

// Transparent strip along the top of one monitor. Draws the line and the cards (pinned first),
// scrolls sideways, and in keyboard mode shows a search bar and takes the keyboard focus.
// Rope sag, card size and all colours come from the live Theme.
sealed class LineWindow : Window
{
    const double LineTop = 7, CardTop = 1, Gap = 20, PinGap = 44, SideMargin = 48, Fade = 36;
    const int FilterCount = 8;
    const double FilterTopGap = 40;
    static double Sag => Theme.RopeSag;
    static double FilterBottom => BarTop + FilterTopGap + SearchFilterPanel.PanelHeight;
    // 0.13.0 · a short live message sits under the keyboard bar, inside a strip that grows only
    // while the banner is visible so screenshots and the normal hover zone stay unchanged.
    static double BannerTop => BarTop + 38;

    // Grow the strip when the rope dips further or the cards are enlarged, so nothing is clipped.
    // The keyboard bar sits below the deepest possible card, not at a fixed offset.
    static double CardsBottom => CardTop + Sag + CardView.PegDropScaled + CardView.TallestCard * Theme.CardScale + 6;
    public static double BarTop => Math.Max(154, CardsBottom + 12);
    public static double PanelHeight => Math.Max(200, BarTop + 46);

    public Forms.Screen Screen { get; }
    public double Scale { get; private set; }
    public bool IsOut { get; private set; }
    public bool KeyboardMode { get; private set; }
    public event Action? Dismissed;

    // Set by --shots: windows are created off screen at this size and never take focus.
    public static Size? Stage { get; set; }

    readonly ClipStore store;
    readonly Actions actions;
    readonly Func<Settings> settings;
    readonly Canvas shelf = new(), viewport = new(), strip = new();
    readonly TranslateTransform slide = new(), scroll = new();
    readonly Path rope, ropeHi, ropeShade;
    readonly Canvas foliage = new() { IsHitTestVisible = false };
    readonly Ellipse endKnotL, endKnotR;
    // Reused brush + stop pool: scrolling only mutates offsets/colours, never allocates.
    readonly LinearGradientBrush ropePaint = new() { MappingMode = BrushMappingMode.Absolute };
    // 0.11.0 · the fade mask was rebuilt (brush + 4 stops) every frame; pool both and mutate.
    readonly LinearGradientBrush fadePaint = new() { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
    readonly GradientStop[] fadeStops = { new(), new(), new(), new() };
    double lastGradientOffset = double.NaN;
    bool gradientActive, fadeReady;
    readonly Border hint, searchBar, tabBar, helpBar, banner;
    readonly Border searchClear;
    readonly TextBlock hintText = new() { Foreground = Brushes.White, FontSize = 12 };
    readonly TextBlock bannerText;
    bool bannerVisible;
    readonly DispatcherTimer bannerTimer = new() { Interval = TimeSpan.FromMilliseconds(4000) };
    readonly StackPanel bar = new() { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed };
    readonly TextBox search;
    readonly TextBlock placeholder, keysHelp;
    readonly SearchFilterPanel filterPanel;
    readonly Border gear;
    readonly List<(Filter filter, Border tab, TextBlock label)> tabs = new();
    readonly Dictionary<ClipItem, CardView> views = new();
    readonly Random rng = new();
    List<ClipItem> order = new();
    // 0.14.0 · item → rank, rebuilt alongside xs in Relayout. UpdateDecor only visits
    // realised cards, so it must not call IndexOf (O(N)) on every frame.
    readonly Dictionary<ClipItem, int> rank = new();
    // 0.12.0 · Realize() runs every scroll frame; reuse its scratch collections so scrolling
    // no longer allocates a HashSet + LINQ closure + List per frame (Gen0 churn / GC hitches).
    readonly HashSet<ClipItem> wanted = new();
    readonly List<ClipItem> toUnrealize = new();
    readonly List<(double center, Rgb color)> gradientCards = new();
    double[] xs = Array.Empty<double>();
    double offset, target, maxOffset, contentBottom = 40;
    int selected;
    Filter filter;
    IntPtr hwnd;
    bool ticking, filterOpen;
    string highlight = "";
    TimeSpan lastFrame;
    // 0.12.0 · typing in the search box triggered a full Relayout on every keystroke. Debounce the
    // relayout 90 ms; SetQuery (screenshots) and the key handler flush it so they always see fresh
    // state immediately.
    readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(90) };

    public LineWindow(Forms.Screen screen, ClipStore store, Actions actions, Func<Settings> settings)
    {
        Screen = screen;
        this.store = store;
        this.actions = actions;
        this.settings = settings;
        var b = screen.Bounds;
        Scale = Native.ScaleAt(b.Left + b.Width / 2, b.Top + b.Height / 2);

        Title = S.AppName;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Width = b.Width / Scale;
        Height = PanelHeight;
        slide.Y = -Height;

        ropeShade = new Path
        {
            StrokeThickness = 6,
            IsHitTestVisible = false,
            Effect = new DropShadowEffect { BlurRadius = 5, ShadowDepth = 2, Direction = 270, Opacity = 0.16 },
        };
        rope = new Path
        {
            StrokeThickness = Ornaments.RopeThickness(Theme.Ornament),
            IsHitTestVisible = false,
        };
        ropeHi = new Path
        {
            StrokeThickness = 1,
            IsHitTestVisible = false,
        };
        endKnotL = new Ellipse { IsHitTestVisible = false };
        endKnotR = new Ellipse { IsHitTestVisible = false };
        ApplyRopeStyle();
        hint = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 4, 12, 4),
            IsHitTestVisible = false,
            Child = hintText,
        };

        bannerText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 12,
            MaxWidth = 560,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var bannerClose = new TextBlock
        {
            Text = "\uE711",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 10,
            Foreground = Brushes.White,
            Cursor = Cursors.Hand,
            ToolTip = S.BannerClose,
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        bannerClose.MouseLeftButtonUp += (_, e) => { e.Handled = true; HideBanner(); };
        var bannerRow = new DockPanel();
        DockPanel.SetDock(bannerClose, Dock.Right);
        bannerRow.Children.Add(bannerClose);
        bannerRow.Children.Add(bannerText);
        banner = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 5, 8, 5),
            Visibility = Visibility.Collapsed,
            Child = bannerRow,
        };
        bannerTimer.Tick += (_, _) => HideBanner();

        // Keyboard-mode bar: search box, filter tabs, key help.
        search = new TextBox
        {
            Width = 210,
            FontSize = 13,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        placeholder = new TextBlock
        {
            Text = S.SearchPlaceholder,
            FontSize = 13,
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3, 0, 0, 0),
        };
        var glyph = new TextBlock
        {
            Text = "",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        // The gear opens the advanced filter drawer; it lives inside the search field so the
        // crowded keyboard bar doesn't need another full-size control.
        gear = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(12),
            Cursor = Cursors.Hand,
            Margin = new Thickness(8, 0, 0, 0),
            ToolTip = S.FilterGearTip,
            Child = new TextBlock
            {
                Text = "",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        gear.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            SetFiltersOpen(!filterOpen);
            if (KeyboardMode) search.Focus();
        };
        // 0.12.0 · a clear ✕ appears once there is text, so emptying a search no longer means
        // holding Backspace or knowing the Esc gesture.
        searchClear = new Border
        {
            Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Cursor = Cursors.Hand,
            Visibility = Visibility.Collapsed, Background = Brushes.Transparent,
            ToolTip = S.SearchClearTip,
            Child = new TextBlock
            {
                Text = "\uE711", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 10,
                Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        searchClear.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            search.Clear();
            search.Focus();
        };
        var searchRow = new DockPanel();
        DockPanel.SetDock(glyph, Dock.Left);
        searchRow.Children.Add(glyph);
        DockPanel.SetDock(gear, Dock.Right);
        searchRow.Children.Add(gear);
        DockPanel.SetDock(searchClear, Dock.Right);
        searchRow.Children.Add(searchClear);
        searchRow.Children.Add(new Grid { Children = { placeholder, search } });
        searchBar = new Border { CornerRadius = new CornerRadius(15), Padding = new Thickness(12, 5, 12, 5), Child = searchRow };
        bar.Children.Add(searchBar);
        var segments = new StackPanel { Orientation = Orientation.Horizontal };
        tabBar = new Border { CornerRadius = new CornerRadius(15), Padding = new Thickness(3), Margin = new Thickness(8, 0, 0, 0), Child = segments };
        bar.Children.Add(tabBar);
        foreach (var (f, text) in new[]
        {
            (Filter.All, S.FilterAll), (Filter.Text, S.FilterText), (Filter.Images, S.FilterImages),
            (Filter.Links, S.FilterLinks), (Filter.Files, S.FilterFiles), (Filter.Pinned, S.FilterPinned),
            (Filter.Sticky, S.FilterSticky), (Filter.Tags, S.FilterTags),
        })
        {
            var label = new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            var tab = new Border
            {
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(11, 3, 11, 3),
                Cursor = Cursors.Hand,
                Child = label,
            };
            tab.MouseLeftButtonDown += (_, e) => { e.Handled = true; SetFilter(f); };
            tabs.Add((f, tab, label));
            segments.Children.Add(tab);
        }
        keysHelp = new TextBlock { FontSize = 11 };
        helpBar = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(14, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = keysHelp,
        };
        bar.Children.Add(helpBar);
        Canvas.SetLeft(bar, SideMargin);
        Canvas.SetTop(bar, BarTop);

        filterPanel = new SearchFilterPanel { Visibility = Visibility.Collapsed };
        filterPanel.Changed += () => { selected = 0; target = 0; Relayout(false); };
        Canvas.SetLeft(filterPanel, SideMargin);
        Canvas.SetTop(filterPanel, BarTop + FilterTopGap);

        strip.RenderTransform = scroll;
        viewport.Children.Add(strip);
        shelf.Children.Add(ropeShade);
        shelf.Children.Add(rope);
        shelf.Children.Add(ropeHi);
        shelf.Children.Add(foliage);
        shelf.Children.Add(endKnotL);
        shelf.Children.Add(endKnotR);
        shelf.Children.Add(viewport);
        shelf.Children.Add(hint);
        shelf.Children.Add(bar);
        shelf.Children.Add(banner);
        shelf.Children.Add(filterPanel);
        shelf.RenderTransform = slide;
        Content = new Grid { ClipToBounds = true, Children = { shelf } };

        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            var ex = (long)Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE);
            Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE));
            Place();
        };
        SizeChanged += (_, _) => Relayout(false);
        IsVisibleChanged += (_, _) => SetTicking(IsVisible);
        PreviewKeyDown += OnKey;
        PreviewMouseWheel += OnWheel;
        Deactivated += (_, _) => { if (IsOut && KeyboardMode) Dismissed?.Invoke(); };
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); Relayout(false); };
        search.TextChanged += (_, _) =>
        {
            placeholder.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
            searchClear.Visibility = search.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            selected = 0;
            target = 0;
            // Debounce while typing; the key handler and SetQuery flush when an answer is needed now.
            searchTimer.Stop();
            searchTimer.Start();
        };

        store.Items.CollectionChanged += OnItemsChanged;
        store.Bumped += OnBumped;
        store.Updated += OnUpdated;
        store.UsageReset += OnUsageReset;
        actions.MultiChanged += OnMultiChanged;
        Theme.Changed += OnThemeChanged;
        UpdateChrome();
    }

    // Exactly cover the top of the monitor, in physical pixels.
    void Place()
    {
        var b = Screen.Bounds;
        Scale = Native.ScaleAt(b.Left + b.Width / 2, b.Top + b.Height / 2);
        if (Stage is { } stage)
        {
            Native.SetWindowPos(hwnd, IntPtr.Zero, -32000, -32000, (int)(stage.Width * Scale), (int)Math.Ceiling(Height * Scale), Native.SWP_NOACTIVATE);
            return;
        }
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, b.Left, b.Top, b.Width,
            (int)Math.Ceiling(Height * Scale), Native.SWP_NOACTIVATE);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        // WPF applies the suggested rectangle after this; put the window back afterwards.
        if (hwnd != IntPtr.Zero) Dispatcher.BeginInvoke(Place);
    }

    public void Reveal(bool keyboard)
    {
        if (IsOut && KeyboardMode == keyboard) return;
        bool wasOut = IsOut;
        IsOut = true;
        KeyboardMode = keyboard;
        if (!wasOut)
        {
            filter = Filter.All;
            selected = 0;
            target = offset = 0;
            scroll.X = 0;
            filterPanel.Reset();
            SetFiltersOpen(false, false);
            search.Text = "";
        }
        bar.Visibility = keyboard ? Visibility.Visible : Visibility.Collapsed;
        keysHelp.Text = (settings().PasteOnClick ? S.KeysHelpPaste : S.KeysHelpCopy) + S.NewStickyKey;
        UpdateTabs();
        if (!IsVisible) Show();
        SetActivatable(keyboard);
        Relayout(false);
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        if (keyboard && Stage == null)
        {
            Native.ForceForeground(hwnd);
            Activate();
            search.Focus();
            Keyboard.Focus(search);
        }
        if (!wasOut)
        {
            foreach (var v in views.Values) v.Velocity += (rng.NextDouble() - 0.5) * 50;
            SlideTo(0, EasingMode.EaseOut, 280, null);
        }
    }

    public void Retract()
    {
        if (!IsOut) return;
        IsOut = false;
        HideBanner();
        KeyboardMode = false;
        searchTimer.Stop();
        actions.ClearMulti(); // a hidden line must not keep an invisible Ctrl+Click selection
        SetActivatable(false);
        SlideTo(-Height, EasingMode.EaseIn, 200, () => { if (!IsOut) Hide(); });
    }

    // 0.13.0 · action feedback that used to exist only as a tray balloon. Shown on the open
    // line(s) for four seconds; never baked into --shots frames.
    public void ShowBanner(string message)
    {
        if (!IsOut || Stage != null || string.IsNullOrEmpty(message)) return;
        bannerText.Text = message;
        banner.Visibility = Visibility.Visible;
        bannerVisible = true;
        bannerTimer.Stop();
        bannerTimer.Start();
        UpdateWindowHeight();
        Relayout(false);
    }

    void HideBanner()
    {
        if (!bannerVisible) return;
        bannerVisible = false;
        bannerTimer.Stop();
        banner.Visibility = Visibility.Collapsed;
        UpdateWindowHeight();
        if (IsOut) Relayout(false);
    }

    // Keyboard mode needs focus; otherwise the line must never steal it from the app you're working in.
    void SetActivatable(bool on)
    {
        if (hwnd == IntPtr.Zero) return;
        var ex = (long)Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE);
        ex = on ? ex & ~Native.WS_EX_NOACTIVATE : ex | Native.WS_EX_NOACTIVATE;
        Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
    }

    void SlideTo(double y, EasingMode mode, int ms, Action? done)
    {
        var a = new DoubleAnimation(y, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new CubicEase { EasingMode = mode } };
        if (done != null) a.Completed += (_, _) => done();
        slide.BeginAnimation(TranslateTransform.YProperty, a);
    }

    // The area that keeps the line out: the top of the monitor down to just below the cards (or the bar).
    public bool HoverZoneContains(Native.POINT p)
    {
        var b = Screen.Bounds;
        return p.X >= b.Left && p.X < b.Right && p.Y >= b.Top && p.Y <= b.Top + (contentBottom + 14) * Scale;
    }

    void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Relayout(IsOut);

    void OnBumped(ClipItem item)
    {
        if (views.TryGetValue(item, out var v)) v.Wobble();
    }

    void OnUpdated(ClipItem item)
    {
        if (views.ContainsKey(item)) Unrealize(item);
        Relayout(false);
    }

    // A deliberate reset should be visible at once, unlike a single take.
    void OnUsageReset() => Relayout(false);

    // Ctrl+Click selection lives in Actions so every monitor sees the same set.
    void OnMultiChanged() => UpdateDecor();

    // A palette/size change invalidates every realized card: rebuild them from the new theme.
    void OnThemeChanged()
    {
        foreach (var v in views.Values) v.Detach();
        views.Clear();
        strip.Children.Clear();
        UpdateWindowHeight();
        Canvas.SetTop(bar, BarTop);
        Canvas.SetTop(filterPanel, BarTop + FilterTopGap);
        UpdateChrome();
        if (hwnd != IntPtr.Zero) Place();
        Relayout(false);
        if (!IsOut) slide.Y = -Height;
    }

    // 0.20.0 · the horizontal element is either a delicate botanical vine or a woven linen
    // ribbon. Both follow the same Bezier so RopeY() and card positions stay authoritative.
    void ApplyRopeStyle()
    {
        var p = Theme.P;
        bool linen = Theme.Ornament == Ornaments.Linen;
        rope.StrokeThickness = Ornaments.RopeThickness(Theme.Ornament);
        rope.StrokeDashArray = null;
        ropeShade.Visibility = linen ? Visibility.Visible : Visibility.Collapsed;
        ropeHi.Visibility = Visibility.Visible;
        ropeHi.Stroke = Theme.B(linen ? p.RibbonHi : Theme.Mix(p.Vine, Colors.White, 0.45));
        if (linen)
        {
            ropeShade.Stroke = Theme.B(p.RibbonShade);
            ropeShade.StrokeThickness = 6.4;
            ropeShade.StrokeDashArray = new DoubleCollection { 2, 6 };
            ropeShade.StrokeDashOffset = 4;
            ropeHi.StrokeThickness = 4.4;
            ropeHi.StrokeDashArray = new DoubleCollection { 3, 3 };
            endKnotL.Width = endKnotR.Width = 9;
            endKnotL.Height = endKnotR.Height = 9;
            endKnotL.Fill = endKnotR.Fill = Theme.B(p.ClaspA);
            endKnotL.Stroke = endKnotR.Stroke = Theme.B(p.ClaspShade);
            endKnotL.StrokeThickness = endKnotR.StrokeThickness = 1.2;
        }
        else
        {
            ropeHi.StrokeThickness = 0.8;
            ropeHi.StrokeDashArray = new DoubleCollection { 5, 9 };
            endKnotL.Width = endKnotR.Width = 6;
            endKnotL.Height = endKnotR.Height = 6;
            endKnotL.Fill = endKnotR.Fill = Theme.B(p.Leaf);
            endKnotL.Stroke = endKnotR.Stroke = null;
            endKnotL.StrokeThickness = endKnotR.StrokeThickness = 0;
        }
        if (!gradientActive) rope.Stroke = Theme.B(linen ? p.Ribbon : p.Vine);
    }

    void UpdateChrome()
    {
        var p = Theme.P;
        ApplyRopeStyle();
        UpdateRopeGradient(force: true);
        hint.Background = Theme.B(p.Hint);
        banner.Background = Theme.B(p.Hint);
        searchBar.Background = Theme.B(p.Panel);
        tabBar.Background = Theme.B(p.Panel);
        helpBar.Background = Theme.B(p.Hint);
        search.Foreground = Theme.B(p.PanelInk);
        search.CaretBrush = Theme.B(p.PanelInk);
        placeholder.Foreground = Theme.B(Theme.WithAlpha(p.PanelInk, 0x99));
        keysHelp.Foreground = Theme.B(Theme.WithAlpha(p.PanelInk, 0xCC));
        gear.Background = filterOpen ? Theme.B(Theme.P.TabOn) : Brushes.Transparent;
        ((TextBlock)gear.Child).Foreground = filterOpen ? Theme.B(Theme.P.TabOnInk) : Theme.B(p.PanelInk);
        filterPanel.Restyle();
        UpdateTabs();
    }

    // 0.7.0 · dye the rope only where cards hang in the current viewport.
    // centres use the SAME coordinates as PlaceCards(): xs[i] + card width/2 - offset.
    // 色值卡 / 图片卡 (and sticky notes with their own paper) contribute no colour, so bare
    // stretches — including those between two cards — stay the plain hemp colour.
    void UpdateRopeGradient(bool force = false)
    {
        double W = ActualWidth;
        Color baseColor = Theme.Ornament == Ornaments.Linen ? Theme.P.Ribbon : Theme.P.Vine;
        if (W <= 0) { rope.Stroke = Theme.B(baseColor); return; }
        if (!Theme.RopeGradientOn)
        {
            rope.Stroke = Theme.B(baseColor);
            gradientActive = false;
            lastGradientOffset = double.NaN;
            return;
        }
        if (!force && !double.IsNaN(lastGradientOffset) && Math.Abs(offset - lastGradientOffset) < 2) return;
        lastGradientOffset = offset;

        // 0.11.0 · binary-search the visible slice instead of walking all (up to MaxItems) cards
        // every frame. xs is strictly ascending (Gap>0), so only this slice can be on screen.
        gradientCards.Clear();
        int first = VisibleRange.FirstAtOrAfter(xs, Math.Min(order.Count, xs.Length), offset - 60, CardView.WidestCard * Theme.CardScale);
        int end = VisibleRange.LastAtOrBefore(xs, Math.Min(order.Count, xs.Length), offset + W + 60);
        for (int i = first; i < end && i < order.Count && i < xs.Length; i++)
        {
            double center = xs[i] + CardView.SizeOf(order[i]).Width / 2 - offset;
            if (center < -60 || center > W + 60) continue;
            if (Theme.TintOf(order[i]) is { } c) gradientCards.Add((center, c));
        }
        var stops = CardTints.RopeStops(gradientCards, W, Theme.RopeBase, Theme.RopeStrength, Theme.RopeBanded);
        ropePaint.StartPoint = new Point(0, 0);
        ropePaint.EndPoint = new Point(W, 0);
        while (ropePaint.GradientStops.Count < stops.Length)
            ropePaint.GradientStops.Add(new GradientStop());
        for (int i = 0; i < stops.Length; i++)
        {
            ropePaint.GradientStops[i].Offset = stops[i].Offset;
            ropePaint.GradientStops[i].Color = Theme.Wpf(stops[i].Color);
        }
        while (ropePaint.GradientStops.Count > stops.Length)
            ropePaint.GradientStops.RemoveAt(ropePaint.GradientStops.Count - 1);
        if (!gradientActive) { rope.Stroke = ropePaint; gradientActive = true; }
    }

    // Opening the drawer makes the strip taller; the window, the hover zone and the viewport
    // all follow the same height so the panel is never clipped or left outside the hit area.
    void UpdateWindowHeight()
    {
        Height = Math.Max(Math.Max(PanelHeight, filterOpen ? FilterBottom + 16 : 0),
                          bannerVisible ? BannerTop + 36 : 0);
        if (hwnd != IntPtr.Zero) Place();
    }

    public void SetFiltersOpen(bool open, bool relayout = true)
    {
        filterOpen = open;
        filterPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        gear.Background = open ? Theme.B(Theme.P.TabOn) : Brushes.Transparent;
        ((TextBlock)gear.Child).Foreground = open ? Theme.B(Theme.P.TabOnInk) : Theme.B(Theme.P.PanelInk);
        if (open)
        {
            filterPanel.SetApps(store.Items.Where(i => i.SourceApp != null)
                .GroupBy(i => i.SourceApp!, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count()).Select(g => g.Key));
            filterPanel.SetTags(store.Items.Where(i => i.Tags != null)
                .SelectMany(i => i.Tags!).Distinct(StringComparer.OrdinalIgnoreCase));
            filterPanel.SetCategories(store.Items.Where(i => i.FileCategory != null)
                .Select(i => i.FileCategory!).Distinct(StringComparer.OrdinalIgnoreCase));
        }
        UpdateWindowHeight();
        if (relayout) { selected = 0; target = 0; Relayout(false); }
    }

    // Collapse a pending debounce into an immediate relayout (screenshots / key actions).
    void FlushSearch()
    {
        if (!searchTimer.IsEnabled) return;
        searchTimer.Stop();
        Relayout(false);
    }

    // Used by the off-screen screenshots, and handy for any future automation.
    public void SetQuery(string text)
    {
        search.Text = text;
        FlushSearch();
    }

    // Quick insert asks the active line for its first text hit before falling back to "latest text".
    public string Query => search.Text;
    public ClipItem? TopTextResult =>
        order.FirstOrDefault(i => (i.IsText || i.IsSticky) && !string.IsNullOrWhiteSpace(i.Text));

    void SetFilter(Filter f)
    {
        filter = f;
        selected = 0;
        target = 0;
        UpdateTabs();
        Relayout(false);
        if (KeyboardMode) search.Focus();
    }

    void UpdateTabs()
    {
        foreach (var (f, tab, label) in tabs)
        {
            bool on = f == filter;
            tab.Background = on ? Theme.B(Theme.P.TabOn) : Brushes.Transparent;
            label.Foreground = on ? Theme.B(Theme.P.TabOnInk) : Theme.B(Theme.P.TabOffInk);
            label.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    List<ClipItem> Visible()
    {
        if (!KeyboardMode)
        {
            highlight = "";
            return store.Ranked();
        }

        var q = SearchQuery.Parse(search.Text, filterPanel.SelectedApps,
                                  filterPanel.SelectedKinds, filterPanel.WithinDays, filterPanel.SelectedTags,
                                  filterPanel.SelectedCategories);
        q.AddTab(filter);
        highlight = q.Highlight;

        IEnumerable<ClipItem> match;
        Dictionary<ClipItem, double>? scores = null;
        if (q.HasTerms || q.HasFilters)
        {
            var hits = store.Search(q);
            match = hits.Select(h => h.item);
            scores = hits.ToDictionary(h => h.item, h => h.score);
        }
        else match = store.Items;

        // Only this view order changes; Items keeps its physical order for dedup, Sweep() and JSON.
        // 0.12.0 · with relevance scores the old code did Ranking.Order() then a full second sort —
        // the first order was almost entirely discarded. Do it once. Filters-only still keeps the
        // frequency order (all scores are 0 there, so the pinned/hot/cold order is meaningful).
        if (!q.HasTerms || scores == null) return Ranking.Order(match);
        return match
            .OrderBy(i => i.IsFront ? 0 : 1)             // pinned cards and notes always lead
            .ThenByDescending(i => scores.TryGetValue(i, out double s) ? s : 0)
            .ThenByDescending(i => i.Time)
            .ToList();
    }

    // The rope is a quadratic Bezier; at horizontal position x its dip is 4*Sag*t*(1-t).
    double RopeY(double screenX)
    {
        double W = ActualWidth;
        if (W <= 0 || Sag <= 0) return 0;
        double t = Math.Clamp(screenX / W, 0, 1);
        return 4 * Sag * t * (1 - t);
    }

    // Leaves and tiny five-petal blossoms along the vine. Rebuilt on relayout only (resize,
    // sag or theme change), never on scroll frames; ~60 vector elements at 1920px.
    void BuildFoliage(double W)
    {
        foliage.Children.Clear();
        if (Theme.Ornament != Ornaments.Botanical || W <= 0) return;
        var p = Theme.P;
        var leaf = Theme.B(p.Leaf);
        var bloom = Theme.B(p.Bloom);
        var core = Theme.B(p.ClaspA);
        const string up = "M 0,0 Q 7,-10 17,-6 Q 11,3 0,0 Z";
        const string down = "M 0,0 Q -7,10 -17,6 Q -11,-3 0,0 Z";
        for (int x = 44, i = 0; x < W - 30; x += 78, i++)
        {
            double y = LineTop + RopeY(x);
            bool top = i % 2 == 0;
            foliage.Children.Add(new Path
            {
                Data = Geometry.Parse(top ? up : down),
                Fill = leaf,
                RenderTransform = new RotateTransform(top ? -8 : 8),
                RenderTransformOrigin = new Point(0, 0),
                IsHitTestVisible = false,
            });
            var item = foliage.Children[^1];
            Canvas.SetLeft(item, x);
            Canvas.SetTop(item, y);

            if (i % 4 == 1 && x > 110 && x < W - 110)
            {
                var flower = new Canvas { Width = 14, Height = 14, IsHitTestVisible = false };
                for (int k = 0; k < 5; k++)
                {
                    double a = k * 2 * Math.PI / 5 - Math.PI / 2;
                    var petal = new Ellipse { Width = 4.6, Height = 5.8, Fill = bloom };
                    Canvas.SetLeft(petal, 7 + 3.6 * Math.Cos(a) - 2.3);
                    Canvas.SetTop(petal, 7 + 3.6 * Math.Sin(a) - 2.9);
                    flower.Children.Add(petal);
                }
                var dot = new Ellipse { Width = 3, Height = 3, Fill = core };
                Canvas.SetLeft(dot, 5.5);
                Canvas.SetTop(dot, 5.5);
                flower.Children.Add(dot);
                Canvas.SetLeft(flower, x - 7);
                Canvas.SetTop(flower, y + 3);
                foliage.Children.Add(flower);
            }
        }
    }

    void PlaceCards()
    {
        for (int i = 0; i < order.Count; i++)
            if (views.TryGetValue(order[i], out var v))
            {
                double w = CardView.SizeOf(order[i]).Width;
                Canvas.SetTop(v, CardTop + RopeY(xs[i] + w / 2 - offset));
            }
    }

    void Relayout(bool animate)
    {
        double W = ActualWidth;
        if (W <= 0) return;

        var fig = new PathFigure { StartPoint = new Point(0, LineTop) };
        fig.Segments.Add(new QuadraticBezierSegment(new Point(W / 2, LineTop + 2 * Sag), new Point(W, LineTop), true));
        rope.Data = new PathGeometry(new[] { fig });
        ropeHi.Data = rope.Data;
        ropeShade.Data = rope.Data;
        double knot = Theme.Ornament == Ornaments.Linen ? 4.5 : 3;
        Canvas.SetLeft(endKnotL, -knot);
        Canvas.SetTop(endKnotL, LineTop - knot);
        Canvas.SetLeft(endKnotR, W - knot);
        Canvas.SetTop(endKnotR, LineTop - knot);
        BuildFoliage(W);
        viewport.Width = W;
        viewport.Height = Height;

        // Pinned cards first, then a longer stretch of bare line, then the history.
        order = Visible();
        rank.Clear();
        for (int i = 0; i < order.Count; i++) rank[order[i]] = i;
        filterPanel.SetCount(order.Count);
        xs = new double[order.Count];
        double x = SideMargin, tallest = 0;
        for (int i = 0; i < order.Count; i++)
        {
            if (i > 0 && order[i - 1].IsFront && !order[i].IsFront) x += PinGap - Gap;
            xs[i] = x;
            var size = CardView.SizeOf(order[i]);
            x += size.Width + Gap;
            tallest = Math.Max(tallest, size.Height);
        }
        double contentWidth = order.Count == 0 ? 0 : x - Gap + SideMargin;
        if (contentWidth < W)
            for (int i = 0; i < xs.Length; i++) xs[i] += (W - contentWidth) / 2;
        maxOffset = Math.Max(0, contentWidth - W);
        target = Math.Clamp(target, 0, maxOffset);
        offset = Math.Clamp(offset, 0, maxOffset);
        scroll.X = -offset;
        selected = Math.Clamp(selected, 0, Math.Max(0, order.Count - 1));

        var shown = new HashSet<ClipItem>(order);
        foreach (var gone in views.Keys.Where(k => !shown.Contains(k)).ToList()) Unrealize(gone);
        for (int i = 0; i < order.Count; i++)
            if (views.TryGetValue(order[i], out var v)) Move(v, xs[i], animate);
        Realize();
        PlaceCards();
        UpdateRopeGradient(force: true);

        hint.Visibility = order.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (order.Count == 0)
        {
            // 0.13.0 · tell an empty search apart from an empty history: the first needs a
            // different action ("clear the filters") than the second ("copy something").
            bool narrowed = search.Text.Length > 0 || filter != Filter.All || filterOpen;
            hintText.Text = store.Items.Count == 0 ? S.EmptyHistory
                : narrowed ? S.EmptySearch : S.Hint;
            hint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(hint, (W - hint.DesiredSize.Width) / 2);
            Canvas.SetTop(hint, LineTop + Sag + 12);
        }
        if (bannerVisible)
        {
            banner.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(banner, (W - banner.DesiredSize.Width) / 2);
            Canvas.SetTop(banner, BannerTop);
        }
        double cards = order.Count == 0 ? LineTop + Sag + 12 + hint.DesiredSize.Height
            : CardTop + Sag + CardView.PegDropScaled + tallest + 6;
        contentBottom = KeyboardMode ? (filterOpen ? FilterBottom : BarTop + 34) : cards;
        if (bannerVisible) contentBottom = Math.Max(contentBottom, BannerTop + 32);
    }

    // Only cards near the visible stretch exist as elements; the history can be long.
    void Realize()
    {
        double lo = offset - 200, hi = offset + ActualWidth + 200;
        int n = Math.Min(order.Count, xs.Length);
        // 0.11.0 · O(log n + visible) instead of O(n) per frame. The slice bounds are
        // conservative (max-width margin), so the exact overlap test still decides.
        int first = VisibleRange.FirstAtOrAfter(xs, n, lo, CardView.WidestCard * Theme.CardScale);
        int end = VisibleRange.LastAtOrBefore(xs, n, hi);
        wanted.Clear();
        for (int i = first; i < end && i < n; i++)
        {
            var item = order[i];
            double w = CardView.SizeOf(item).Width;
            if (xs[i] + w < lo || xs[i] > hi) continue; // exact test inside the slice
            wanted.Add(item);
            if (!views.ContainsKey(item))
            {
                var v = new CardView(item, actions)
                {
                    Velocity = (rng.Next(2) == 0 ? -1 : 1) * 40,
                    Highlight = highlight,
                };
                views[item] = v;
                strip.Children.Add(v);
                Canvas.SetLeft(v, xs[i]);
                Canvas.SetTop(v, CardTop + RopeY(xs[i] + w / 2 - offset));
            }
        }
        // views holds only on-screen cards (a few), so this diff is cheap and catches cards that
        // scrolled out even though their old index is far outside the new slice. Collect first
        // (can't mutate views while enumerating its keys), then remove — no LINQ/List allocation.
        toUnrealize.Clear();
        foreach (var key in views.Keys)
            if (!wanted.Contains(key)) toUnrealize.Add(key);
        foreach (var item in toUnrealize) Unrealize(item);
        UpdateDecor();
    }

    void Unrealize(ClipItem item)
    {
        var v = views[item];
        v.Detach();
        strip.Children.Remove(v);
        views.Remove(item);
    }

    // Selection ring, Ctrl+number badges, and the fades that say there's more to scroll to.
    void UpdateDecor()
    {
        foreach (var kv in views)
        {
            int i = rank.TryGetValue(kv.Key, out int r) ? r : -1;
            var v = kv.Value;
            v.Number = KeyboardMode && i >= 0 && i < 9 ? i + 1 : 0;
            v.Selected = KeyboardMode && i == selected;
            v.Checked = actions.IsMulti(kv.Key);
            v.Highlight = highlight;
        }
        double W = viewport.Width;
        if (W <= 0 || maxOffset <= 0) { viewport.OpacityMask = null; fadeReady = false; return; }
        if (!fadeReady)
        {
            fadePaint.GradientStops.Clear();
            foreach (var stop in fadeStops) fadePaint.GradientStops.Add(stop);
            fadeReady = true;
        }
        fadePaint.EndPoint = new Point(W, 0);
        fadeStops[0].Offset = 0;    fadeStops[0].Color = offset > 1 ? Colors.Transparent : Colors.Black;
        fadeStops[1].Offset = Fade / W; fadeStops[1].Color = Colors.Black;
        fadeStops[2].Offset = 1 - Fade / W; fadeStops[2].Color = Colors.Black;
        fadeStops[3].Offset = 1;    fadeStops[3].Color = offset < maxOffset - 1 ? Colors.Transparent : Colors.Black;
        if (!ReferenceEquals(viewport.OpacityMask, fadePaint)) viewport.OpacityMask = fadePaint;
    }

    static void Move(UIElement v, double left, bool animate)
    {
        if (!animate)
        {
            v.BeginAnimation(Canvas.LeftProperty, null);
            Canvas.SetLeft(v, left);
            return;
        }
        var a = new DoubleAnimation(left, TimeSpan.FromMilliseconds(260)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        v.BeginAnimation(Canvas.LeftProperty, a);
    }

    void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (maxOffset <= 0) return;
        target = Math.Clamp(target - e.Delta, 0, maxOffset);
        e.Handled = true;
    }

    void Select(int i)
    {
        if (order.Count == 0) return;
        selected = Math.Clamp(i, 0, order.Count - 1);
        double x = xs[selected], w = CardView.SizeOf(order[selected]).Width, W = ActualWidth;
        if (x - target < SideMargin) target = x - SideMargin;
        else if (x + w - target > W - SideMargin) target = x + w - W + SideMargin;
        target = Math.Clamp(target, 0, maxOffset);
        UpdateDecor();
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        if (!KeyboardMode) return;
        var mods = Keyboard.Modifiers;
        bool ctrl = mods.HasFlag(ModifierKeys.Control), shift = mods.HasFlag(ModifierKeys.Shift);
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        bool empty = search.Text.Length == 0;

        // 0.12.0 · when the search box holds text these keys belong to text editing (moving the
        // caret, editing the query), not to card navigation. Home/End/Space/Delete were already
        // gated on `empty`; Left/Right were not, so fixing a typo moved the selection instead of
        // the caret. Card navigation stays available while the box is empty.
        bool editing = !empty && Keyboard.FocusedElement == search;
        if (editing && key is Key.Left or Key.Right or Key.Home or Key.End or Key.Space or Key.Delete)
            return; // let the TextBox handle it

        // A command key needs the freshly-filtered order; plain typing keeps the debounce.
        bool command = key is Key.Escape or Key.Enter or Key.Tab
                    || (ctrl && key is Key.P or Key.E or Key.N or Key.M or >= Key.D1 and <= Key.D9)
                    || (empty && key is Key.Left or Key.Right or Key.Home or Key.End or Key.Space or Key.Delete);
        if (command) FlushSearch();

        var item = selected < order.Count ? order[selected] : null;

        switch (key)
        {
            case Key.Escape:
                if (filterOpen) SetFiltersOpen(false);
                else if (!empty) search.Clear();
                else Dismissed?.Invoke();
                break;
            case Key.Left when empty: Select(selected - 1); break;
            case Key.Right when empty: Select(selected + 1); break;
            case Key.Home when empty: Select(0); break;
            case Key.End when empty: Select(order.Count - 1); break;
            case Key.Tab: SetFilter((Filter)(((int)filter + (shift ? FilterCount - 1 : 1)) % FilterCount)); break;
            case Key.Enter when item != null:
                actions.Primary(item, shift, views.GetValueOrDefault(item));
                Dismissed?.Invoke();
                break;
            case Key.Space when empty && item != null: actions.QuickLook(item); break;
            case Key.Delete when empty && item != null: actions.Remove(item); break;
            case Key.P when ctrl && item != null: actions.TogglePin(item); break;
            case Key.E when ctrl && item != null: actions.Edit(item); break;
            case Key.N when ctrl: actions.NewSticky(); break;
            // Ctrl+M merges the Ctrl+Click selection into the clipboard; add Shift to paste it too.
            // (Ctrl+C is deliberately left alone so it still copies text inside the search box.)
            case Key.M when ctrl && actions.MultiItems.Count >= 2: actions.Merge(shift); break;
            case >= Key.D1 and <= Key.D9 when ctrl:
            {
                int n = key - Key.D1;
                if (n >= order.Count) break;
                actions.Primary(order[n], shift, views.GetValueOrDefault(order[n]));
                Dismissed?.Invoke();
                break;
            }
            default: return;
        }
        e.Handled = true;
    }

    void SetTicking(bool on)
    {
        if (on == ticking) return;
        ticking = on;
        lastFrame = TimeSpan.Zero;
        if (on) CompositionTarget.Rendering += OnFrame;
        else CompositionTarget.Rendering -= OnFrame;
    }

    void OnFrame(object? sender, EventArgs e)
    {
        var t = ((RenderingEventArgs)e).RenderingTime;
        if (t == lastFrame) return;
        double dt = lastFrame == TimeSpan.Zero ? 0.016 : Math.Min((t - lastFrame).TotalSeconds, 0.05);
        lastFrame = t;

        if (offset != target)
        {
            offset = Math.Abs(target - offset) < 0.5 ? target : offset + (target - offset) * Math.Min(1, dt * 12);
            scroll.X = -offset;
            Realize();
            PlaceCards();
            UpdateRopeGradient();
        }
        foreach (var v in views.Values) v.Step(dt, rng);
    }

    protected override void OnClosed(EventArgs e)
    {
        SetTicking(false);
        Theme.Changed -= OnThemeChanged;
        store.Items.CollectionChanged -= OnItemsChanged;
        store.Bumped -= OnBumped;
        store.Updated -= OnUpdated;
        store.UsageReset -= OnUsageReset;
        actions.MultiChanged -= OnMultiChanged;
        foreach (var v in views.Values) v.Detach();
        base.OnClosed(e);
    }
}
