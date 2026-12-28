using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace Shengyi;

// One clip on the line: a photo, a sticky note, a code card, a link card, a colour chip or a file
// card, held by a peg (red when pinned). Handles swing physics, hover/selection and the mouse gestures.
// Colours come from Theme.P; the whole card is scaled with a LayoutTransform so the line can keep
// treating it as a plain box of SizeOf(item).
sealed class CardView : Grid
{
    public readonly double PegDrop = Ornaments.PegDrop(Theme.Ornament); // card top below ornament top
    const double ImageHeight = 112, Radius = 12;
    public const double TallestCard = 132; // sticky notes are the tallest card
    public const double WidestCard = 242;  // widest image card; used for conservative visible-slice search

    public ClipItem Item { get; }
    public double Angle, Velocity; // degrees, degrees per second

    readonly Actions actions;
    readonly Border frame, close, badge, number, ring, check;
    readonly TextBlock badgeText = new() { Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.SemiBold };
    readonly TextBlock numberText = new() { FontSize = 10.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly ScaleTransform scale = new();
    readonly RotateTransform rotate = new();
    readonly DropShadowEffect shadow = new() { BlurRadius = 14, ShadowDepth = 3, Direction = 270, Opacity = 0.20 };
    readonly DispatcherTimer holdTimer = new() { Interval = TimeSpan.FromMilliseconds(550) };
    static readonly SolidColorBrush HighlightBrush = MakeHighlightBrush();
    TextBlock? bodyText;
    Color? tintedBottom; // set by Dress(); the sticky pin follows its card when tinted
    string bodyFull = "", highlight = "";
    Point downAt;
    bool pressed, hover, selected, checkedOn;
    int shownNumber = -1;

    static SolidColorBrush MakeHighlightBrush()
    {
        var brush = new SolidColorBrush(Color.FromArgb(0x90, 0xFF, 0xD5, 0x4F));
        brush.Freeze();
        return brush;
    }

    // Unscaled card size; only the line's layout uses the scaled SizeOf below.
    // 0.19.0 · larger, more legible bases (fixed per kind; still scaled by CardSizePercent).
    public static Size BaseSizeOf(ClipItem item) => item.Kind switch
    {
        ClipKind.Image => new Size(Math.Clamp(ImageHeight * Aspect(item), 76, 232) + 10, ImageHeight + 10),
        ClipKind.Text => new Size(196, 126),
        ClipKind.Code => new Size(224, 126),
        ClipKind.Link => new Size(212, 108),
        ClipKind.Color => new Size(104, 108),
        ClipKind.Sticky => new Size(184, 132),
        _ => new Size(196, 78),
    };

    // Size in line coordinates, including the current card-size setting.
    public static Size SizeOf(ClipItem item)
    {
        var s = BaseSizeOf(item);
        double k = Theme.CardScale;
        return new Size(s.Width * k, s.Height * k);
    }

    public static double PegDropScaled => Ornaments.PegDrop(Theme.Ornament) * Theme.CardScale;

    static double Aspect(ClipItem i) => i.Width > 0 && i.Height > 0 ? (double)i.Width / i.Height : 1.6;

    public CardView(ClipItem item, Actions actions)
    {
        Item = item;
        this.actions = actions;
        var p = Theme.P;
        var size = BaseSizeOf(item);
        Width = size.Width;
        Height = PegDrop + size.Height;
        LayoutTransform = new ScaleTransform(Theme.CardScale, Theme.CardScale);
        RenderTransformOrigin = new Point(0.5, 0);
        RenderTransform = new TransformGroup { Children = { scale, rotate } };

        // Focus ring: an accent outline with a soft glow, a few pixels clear of the card.
        ring = new Border
        {
            CornerRadius = new CornerRadius(Radius + 4),
            BorderThickness = new Thickness(2),
            BorderBrush = Theme.B(p.Accent),
            Background = Theme.B(Theme.WithAlpha(p.Accent, 0x24)),
            Margin = new Thickness(-5, PegDrop - 5, -5, -5),
            Effect = new DropShadowEffect { Color = p.Accent, BlurRadius = 18, ShadowDepth = 0, Opacity = 0.85 },
            Opacity = 0,
            IsHitTestVisible = false,
        };

        frame = new Border
        {
            Width = size.Width,
            Height = size.Height,
            Margin = new Thickness(0, PegDrop, 0, 0),
            VerticalAlignment = VerticalAlignment.Top,
            CornerRadius = new CornerRadius(Radius),
            BorderThickness = new Thickness(1),
            BorderBrush = Theme.B(p.CardBorder),
            Effect = shadow,
            Cursor = Cursors.Hand,
        };

        // Computed on open, so the counts stay current without rebuilding the card on every take.
        var tipText = new TextBlock { FontSize = 12, Foreground = Theme.B(p.WindowInk) };
        var tip = new ToolTip
        {
            Content = tipText,
            Background = Theme.B(p.Window),
            BorderBrush = Theme.B(p.Line),
            Foreground = Theme.B(p.WindowInk),
        };
        tip.Opened += (_, _) =>
        {
            tipText.Text = Item.IsSticky ? S.StickyTip
                : Item.TotalUses == 0 ? S.UsageNone
                : string.Format(S.UsageTip, S.WindowLabel(Theme.FreqWindowMinutes),
                    Item.CountUses(Theme.FreqWindowMinutes), Item.TotalUses);
            if (!string.IsNullOrEmpty(Item.SourceApp))
                tipText.Text += "  ·  " + string.Format(S.SourceTip, Item.SourceApp);
            if (Item.Tags is { Count: > 0 } tags)
                tipText.Text += "  ·  " + string.Format(S.TagsTip, string.Join("、", tags.Select(SmartTags.Name)));
            // The Aa badge was removed from the card face; keep the rich-text hint in the tooltip.
            if (Item.IsRich)
                tipText.Text += Environment.NewLine + S.RichTip;
            // 0.18.0 · the char/line counter moved out of the card footer to make room for chips.
            if (Item.Kind == ClipKind.Code)
                tipText.Text += "  ·  " + string.Format(S.Lines, (Item.Text ?? "").Replace("\r\n", "\n").Split('\n').Length);
            else if (Item.Kind is ClipKind.Text or ClipKind.Link or ClipKind.Sticky)
                tipText.Text += "  ·  " + string.Format(S.Chars, (Item.Text ?? "").Length);
            var kws = KeywordsAll(Item);
            if (kws.Count > 0)
                tipText.Text += Environment.NewLine + string.Format(S.KeywordsTip, string.Join("、", kws));
        };
        ToolTipService.SetToolTip(frame, tip);

        badge = new Border
        {
            Background = Theme.B(p.Badge),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 4, 10, 4),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0,
            IsHitTestVisible = false,
            Child = badgeText,
        };
        var inner = new Grid();
        inner.Children.Add(Dress(item));
        inner.Children.Add(badge);
        // 0.19.0 · 1px top rim highlight gives the paper/card a tangible edge in every theme.
        inner.Children.Add(new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = Theme.B(p.CardHi),
            Margin = new Thickness(1, 0, 1, 0),
            IsHitTestVisible = false,
        });
        Round(inner, Math.Max(3, Radius - 1 - frame.Padding.Left));
        frame.Child = inner;

        // 0.20.0 · perched butterfly or brass petal clasp inside the PegDrop slot.
        var peg = BuildOrnament(item, tintedBottom);

        // Ctrl+number keycap under the card in keyboard mode.
        number = new Border
        {
            MinWidth = 20,
            Height = 18,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(5, 0, 5, 0),
            BorderThickness = new Thickness(1),
            BorderBrush = B(0, 0, 0, 0x22),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, -(TallestCard - size.Height) - 27), // one baseline for every card, below the tallest
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = numberText,
        };

        close = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = Theme.B(p.Close),
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, PegDrop - 7, -7, 0),
            Opacity = 0,
            IsHitTestVisible = false,
            Cursor = Cursors.Hand,
            Child = new TextBlock
            {
                Text = "",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                Foreground = Brushes.White,
                FontSize = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        close.MouseLeftButtonDown += (_, e) => { e.Handled = true; actions.Remove(Item); };

        // Ctrl+Click selection for merge / sequence paste, drawn on the card's top-left corner.
        check = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Background = Theme.B(p.Accent),
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            // Mirror the ✕ on the opposite corner: straddling the card edge keeps the badge
            // clear of the first line of text instead of covering the first character.
            Margin = new Thickness(-7, PegDrop - 6, 0, 0),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = "✓", FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -1, 0, 0),
            },
        };

        Children.Add(ring);
        Children.Add(frame);
        Children.Add(peg);
        Children.Add(number);
        // What the local recogniser found, as a small badge below the bottom-right corner. It
        // shares the Ctrl+number baseline, so it never covers the card body or its char counter.
        if (item.Tags is { Count: > 0 } tags && item.Kind is not (ClipKind.Image or ClipKind.Color))
        {
            string main = SmartTags.Primary(tags) ?? "";
            string more = tags.Count > 1 ? " " + string.Format(S.TagMore, tags.Count - 1) : "";
            Children.Add(new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(6, 1, 6, 1),
                Background = Theme.B(Theme.WithAlpha(p.Accent, 0xE8)),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                // A fixed offset keeps the badge just under the card for every card height;
                // sharing the keycap baseline pushed it into the keyboard toolbar.
                Margin = new Thickness(0, 0, 2, -20),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = main + more, FontSize = 9.5, Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold,
                },
            });
        }
        // File cards carry a coarse category (media / archive / document / picture / folder).
        // It sits on the opposite side from the smart-tag badge, so both can show at once.
        if (item.Kind == ClipKind.Files && item.FileCategory is { } category)
        {
            Children.Add(new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(6, 1, 6, 1),
                Background = Theme.B(p.Panel),
                BorderBrush = Theme.B(Theme.WithAlpha(p.PanelInk, 0x40)),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(2, 0, 0, -20),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = FileCategories.Name(category), FontSize = 9.5,
                    Foreground = Theme.B(p.PanelInk), FontWeight = FontWeights.SemiBold,
                },
            });
        }
        Children.Add(check);
        Children.Add(close);
        Restyle();
        ApplyHighlight();

        MouseEnter += (_, _) =>
        {
            hover = true;
            close.IsHitTestVisible = true;
            Fade(close, 1, 120);
            Wobble();
            Restyle();
        };
        MouseLeave += (_, _) =>
        {
            hover = false;
            close.IsHitTestVisible = false;
            Fade(close, 0, 160);
            Restyle();
        };
        frame.MouseLeftButtonDown += OnDown;
        frame.MouseMove += OnMove;
        frame.MouseLeftButtonUp += OnUp;
        frame.MouseDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Middle) return;
            e.Handled = true;
            actions.QuickLook(Item);
        };
        frame.MouseRightButtonUp += (_, e) => { e.Handled = true; actions.ShowMenu(Item, this); };
        holdTimer.Tick += OnHold;
    }

    public void Detach() => holdTimer.Stop();

    public bool Selected
    {
        set
        {
            if (value == selected) return;
            selected = value;
            Fade(ring, value ? 1 : 0, 160);
            Restyle();
        }
    }

    // Part of the Ctrl+Click merge selection (as opposed to the keyboard cursor above).
    public bool Checked
    {
        set
        {
            if (value == checkedOn) return;
            checkedOn = value;
            check.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            Restyle();
        }
    }

    // Ctrl+1…9 shortcut shown in keyboard mode; 0 hides it.
    public int Number
    {
        set
        {
            if (value == shownNumber) return;
            shownNumber = value;
            numberText.Text = value.ToString();
            number.Visibility = value > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // Words from the search box, painted on the card body. The same CardView is reused while
    // the query changes, so this rebuilds only the Inlines of the body TextBlock.
    public string Highlight
    {
        get => highlight;
        set
        {
            string next = value ?? "";
            if (next == highlight) return;
            highlight = next;
            ApplyHighlight();
        }
    }

    void CaptureBody(UIElement element, string full)
    {
        bodyFull = full;
        bodyText = (element as DockPanel)?.Tag as TextBlock;
    }

    void ApplyHighlight()
    {
        if (bodyText == null) return;
        var inlines = bodyText.Inlines;
        inlines.Clear();
        string text = bodyFull;
        if (text.Length == 0 || highlight.Length == 0) { inlines.Add(new Run(text)); return; }

        var spans = new List<(int start, int end)>();
        foreach (var term in highlight.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int from = 0;
            while (from <= text.Length - term.Length)
            {
                int at = text.IndexOf(term, from, StringComparison.OrdinalIgnoreCase);
                if (at < 0) break;
                spans.Add((at, at + term.Length));
                from = at + Math.Max(1, term.Length);
            }
        }
        if (spans.Count == 0) { inlines.Add(new Run(text)); return; }
        spans.Sort((a, b) => a.start != b.start ? a.start.CompareTo(b.start) : b.end.CompareTo(a.end));

        int cursor = 0;
        foreach (var (start, end) in spans)
        {
            if (start < cursor) continue; // overlapping hit: the earlier run already covers it
            if (start > cursor) inlines.Add(new Run(text[cursor..start]));
            inlines.Add(new Run(text[start..end]) { Background = HighlightBrush });
            cursor = end;
        }
        if (cursor < text.Length) inlines.Add(new Run(text[cursor..]));
    }

    // Selected cards and the one under the pointer lift a little: bigger, deeper shadow, on top.
    void Restyle()
    {
        double s = selected ? 1.07 : (hover || checkedOn) ? 1.035 : 1;
        var a = new DoubleAnimation(s, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, a);
        bool lifted = selected || hover || checkedOn;
        shadow.BlurRadius = lifted ? 20 : 14;
        shadow.ShadowDepth = lifted ? 5 : 3;
        shadow.Opacity = lifted ? 0.28 : 0.20;
        Panel.SetZIndex(this, selected ? 20 : hover ? 10 : 0);
        number.Background = selected ? Theme.B(Theme.P.Accent) : Theme.B(Theme.P.Keycap);
        numberText.Foreground = selected ? Brushes.White : Theme.B(Theme.P.KeycapInk);
    }

    public void Wobble() => Velocity += (Random.Shared.Next(2) == 0 ? -1 : 1) * 40;

    public void Flash(string text)
    {
        badgeText.Text = "✓  " + text;
        var a = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(1100) };
        a.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120))));
        a.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(800))));
        a.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1100))));
        badge.BeginAnimation(OpacityProperty, a);
    }

    // Damped pendulum around the peg, with the occasional gust of breeze.
    public void Step(double dt, Random rng)
    {
        if (rng.NextDouble() < dt * 0.12) Velocity += (rng.NextDouble() - 0.5) * 10;
        Velocity += (-40 * Angle - 1.6 * Velocity) * dt;
        Angle += Velocity * dt;
        rotate.Angle = Angle;
    }

    // ---- 0.19.0 · tactile pegs ----------------------------------------------
    // Three visual styles share the PegDrop slot so switching a style never moves a card.
    UIElement BuildOrnament(ClipItem item, Color? tintedBottom)
    {
        var p = Theme.P;
        return Theme.Ornament == Ornaments.Linen
            ? BuildClasp(item, p)
            : BuildButterfly(item, p, tintedBottom);
    }

    // 0.20.0 · botanical system: a thin filament from the vine to a butterfly (or a blossom
    // for sticky notes) perched on the card's top edge. Pinned cards get the warm-coloured wings.
    UIElement BuildButterfly(ClipItem item, ThemePalette p, Color? tintedBottom)
    {
        var g = new Grid
        {
            Width = 30, Height = PegDrop,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };
        // Filament down from the vine to the butterfly.
        g.Children.Add(new Border
        {
            Width = 0.8, Height = Math.Max(8, PegDrop - 24),
            Background = Theme.B(p.Vine),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
        });
        if (item.IsSticky)
        {
            var flower = new Canvas
            {
                Width = 16, Height = 16,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
            };
            Color paper = tintedBottom ?? Theme.NoteBase(item.NoteColor);
            var petalBrush = Theme.B(Theme.Mix(paper, Colors.White, 0.45));
            for (int k = 0; k < 5; k++)
            {
                double a = k * 2 * Math.PI / 5 - Math.PI / 2;
                var petal = new System.Windows.Shapes.Ellipse { Width = 5.2, Height = 6.4, Fill = petalBrush };
                Canvas.SetLeft(petal, 8 + 4 * Math.Cos(a) - 2.6);
                Canvas.SetTop(petal, 8 + 4 * Math.Sin(a) - 3.2);
                flower.Children.Add(petal);
            }
            var core = new System.Windows.Shapes.Ellipse { Width = 3.6, Height = 3.6, Fill = Theme.B(p.ClaspA) };
            Canvas.SetLeft(core, 6.2);
            Canvas.SetTop(core, 6.2);
            flower.Children.Add(core);
            g.Children.Add(flower);
            return g;
        }

        Color upper = item.Pinned ? p.ClaspPin : p.WingA;
        Color lower = item.Pinned ? Theme.Mix(p.ClaspPin, Colors.White, 0.45) : p.WingB;
        var wing = new Canvas
        {
            Width = 30, Height = 24,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        var line = Theme.B(p.WingLine);
        void Add(Geometry geo, Color fill, double thickness = 0.55)
        {
            wing.Children.Add(new System.Windows.Shapes.Path
            {
                Data = geo, Fill = Theme.B(fill), Stroke = line, StrokeThickness = thickness,
            });
        }
        Add(Geometry.Parse("M 15,12 C 11,2 3,1 1,6 C 0,10 7,13 15,12 Z"), upper);
        Add(Geometry.Parse("M 15,12 C 19,2 27,1 29,6 C 30,10 23,13 15,12 Z"), upper);
        Add(Geometry.Parse("M 15,12 C 9,13 3,17 6,22 C 10,23 14,18 15,12 Z"), lower);
        Add(Geometry.Parse("M 15,12 C 21,13 27,17 24,22 C 20,23 16,18 15,12 Z"), lower);
        // Delicate vein lines and ivory wing specks.
        wing.Children.Add(new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 15,12 L 4,6 M 15,12 L 26,6 M 15,12 L 8,20 M 15,12 L 22,20"),
            Stroke = line, StrokeThickness = 0.4, Opacity = 0.55,
        });
        foreach (double x in new[] { 5.5, 24.5 })
        {
            var spot = new System.Windows.Shapes.Ellipse { Width = 2.2, Height = 2.2, Fill = Theme.B(p.Bloom) };
            Canvas.SetLeft(spot, x);
            Canvas.SetTop(spot, 6.5);
            wing.Children.Add(spot);
        }
        wing.Children.Add(new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 14.5,8 Q 12,3 9,1 M 15.5,8 Q 18,3 21,1"),
            Stroke = line, StrokeThickness = 0.7,
        });
        var body = new Border
        {
            Width = 2.2, Height = 13, CornerRadius = new CornerRadius(1.1),
            Background = line,
        };
        Canvas.SetLeft(body, 13.9);
        Canvas.SetTop(body, 8);
        wing.Children.Add(body);
        g.Children.Add(wing);
        return g;
    }

    // 0.20.0 · linen system: a matte brass flower-bud clasp gripping the card's top edge.
    UIElement BuildClasp(ClipItem item, ThemePalette p)
    {
        var g = new Grid
        {
            Width = 16, Height = PegDrop,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };
        if (item.IsSticky)
        {
            var pin = new Border
            {
                Width = 11, Height = 11, CornerRadius = new CornerRadius(5.5),
                Background = Theme.Vertical(Theme.Mix(p.ClaspA, Colors.White, 0.35), p.ClaspB),
                BorderBrush = Theme.B(p.ClaspShade), BorderThickness = new Thickness(0.8),
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 1),
                Child = new Border
                {
                    Width = 3.5, Height = 3.5, CornerRadius = new CornerRadius(1.75),
                    BorderBrush = Theme.B(Theme.Mix(p.ClaspShade, Colors.White, 0.4)), BorderThickness = new Thickness(0.8),
                },
            };
            g.Children.Add(pin);
            return g;
        }
        Color top = item.Pinned ? p.ClaspPin : p.ClaspA;
        Color bottom = item.Pinned ? Theme.Mix(p.ClaspPin, Colors.Black, 0.25) : p.ClaspB;
        var clasp = new Canvas { Width = 16, Height = PegDrop };
        var edge = Theme.B(p.ClaspShade);
        clasp.Children.Add(new System.Windows.Shapes.Path // two side petals gripping the card
        {
            Data = Geometry.Parse("M 8,9 C 3,10 1,14 2,19 C 5,19 7,15 8,9 Z M 8,9 C 13,10 15,14 14,19 C 11,19 9,15 8,9 Z"),
            Fill = Theme.B(bottom), Stroke = edge, StrokeThickness = 0.6,
        });
        clasp.Children.Add(new System.Windows.Shapes.Path // matte brass bud
        {
            Data = Geometry.Parse("M 8,0 C 11,0 12,4 12,9 C 12,13 10,15 8,15 C 6,15 4,13 4,9 C 4,4 5,0 8,0 Z"),
            Fill = Theme.Vertical(Theme.Mix(top, Colors.White, 0.3), bottom),
            Stroke = edge, StrokeThickness = 0.7,
        });
        clasp.Children.Add(new Border // specular edge
        {
            Width = 1.4, Height = 6, CornerRadius = new CornerRadius(0.7),
            Background = Theme.B(Theme.Mix(top, Colors.White, 0.65)),
            Margin = new Thickness(5.4, 2.5, 0, 0),
        });
        g.Children.Add(clasp);
        return g;
    }

    // ---- 0.18.0 · key terms -------------------------------------------------
    // Derived once per ClipItem, cached in memory only, never written to clips.json.
    static List<string> KeywordsAll(ClipItem item)
    {
        if (item.KeywordsCache is { } hit) return hit;
        var words = Keywords.Extract(KeywordSource(item), Keywords.MaxCount);
        item.KeywordsCache = words;
        return words;
    }

    static List<string> KeywordsOf(ClipItem item)
    {
        if (!Theme.ShowKeywords) return new List<string>();
        var all = KeywordsAll(item);
        return all.Count <= Theme.KeywordCount ? all : all.GetRange(0, Theme.KeywordCount);
    }

    // A URL is masked as a single entity by Keywords.Extract, so for link cards expose the
    // readable domain label and decoded path words instead of the raw address.
    static string KeywordSource(ClipItem item)
    {
        if (item.Kind != ClipKind.Link) return item.Text ?? "";
        string url = item.Text ?? "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return url.Replace('/', ' ');
        string host = u.Host.StartsWith("www.") ? u.Host[4..] : u.Host;
        string domain = host.Split('.')[0];
        string path = System.Net.WebUtility.UrlDecode(u.AbsolutePath + " " + u.Query)
            .Replace('/', ' ').Replace('-', ' ').Replace('_', ' ').Replace('+', ' ');
        return domain + " " + Regex.Replace(path, @"[^\u3400-\u9fffA-Za-z0-9]+", " ");
    }

    WrapPanel? BuildKeywordRow(ClipItem item, Color ink, Color dim)
    {
        var words = KeywordsOf(item);
        if (words.Count == 0) return null;
        var row = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (string word in words)
        {
            var chip = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(5, 2, 5, 2),
                Margin = new Thickness(0, 0, 3, 1),
                Background = Theme.B(Theme.WithAlpha(ink, 0x1C)),
                BorderBrush = Theme.B(Theme.WithAlpha(dim, 0x55)),
                BorderThickness = new Thickness(0.5),
                Cursor = Cursors.Hand,
                Child = new TextBlock
                {
                    Text = word, FontSize = 10, Foreground = Theme.B(ink),
                    TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 64,
                },
            };
            // Swallow the press so the card's drag / hold / take gestures never fire,
            // then copy just this word to the clipboard with the SelfFormat guard.
            chip.MouseLeftButtonDown += (_, e) => e.Handled = true;
            chip.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                if (actions != null && actions.CopyText(word)) Flash(S.KeywordCopied);
            };
            row.Children.Add(chip);
        }
        return row;
    }

    // Styles the frame for the item's kind and returns what goes inside it.
    UIElement Dress(ClipItem item)
    {
        var p = Theme.P;
        var paint = Theme.CardPaint(item);
        bool tinted = paint is not null;
        tintedBottom = paint?.Bottom;

        // Classic colours per card kind. A tint scheme replaces all five at once; 色值卡 and
        // 图片卡 never get a paint, so they (and their real content) stay exactly as before.
        Color bgTop, bgBottom, border, ink, dim;
        switch (item.Kind)
        {
            case ClipKind.Code:
                bgTop = bgBottom = p.CodeA; border = p.CodeBorder; ink = p.CodeInk; dim = p.CodeDim; break;
            case ClipKind.Link:
                bgTop = bgBottom = p.CardA; border = p.CardBorder; ink = p.LinkInk; dim = p.CardDim; break;
            case ClipKind.Files:
                bgTop = p.CardA; bgBottom = p.CardB; border = p.CardBorder; ink = p.CardInk; dim = p.CardDim; break;
            case ClipKind.Text:
                bgTop = p.PaperA; bgBottom = p.PaperB; border = p.PaperBorder; ink = p.PaperInk; dim = p.PaperDim; break;
            default:
                bgTop = bgBottom = p.CardA; border = p.CardBorder; ink = p.CardInk; dim = p.CardDim; break;
        }
        if (paint is { } q)
        {
            bgTop = q.Top; bgBottom = q.Bottom; border = q.Border; ink = q.Ink; dim = q.Dim;
        }
        frame.BorderBrush = Theme.B(border);
        // Tinted cards always use a gentle top→bottom gradient; untinted ones keep their
        // original solid / gradient choice so "off" is pixel-identical to 0.6.1.
        Brush CardBg(bool classicVertical) =>
            tinted || classicVertical ? Theme.Vertical(bgTop, bgBottom) : Theme.B(bgTop);
        Color iconBg = tinted ? Theme.Mix(bgBottom, Colors.White, 0.35) : p.LinkIconBg;
        Color tileBg = tinted ? Theme.Mix(bgTop, Colors.White, 0.45) : p.Tile;

        switch (item.Kind)
        {
            case ClipKind.Image:
            {
                frame.Background = CardBg(false);
                frame.Padding = new Thickness(5);
                var g = new Grid { Background = Theme.B(p.CodeB) };
                g.Children.Add(new Image { Source = Thumbs.LoadFull(item.ImagePath!, 200), Stretch = Stretch.UniformToFill });
                return g;
            }
            case ClipKind.Code:
            {
                frame.Background = CardBg(false);
                frame.Padding = new Thickness(12, 10, 12, 8);
                var lines = (item.Text ?? "").Replace("\r\n", "\n").Split('\n');
                var preview = string.Join("\n", lines.SkipWhile(l => l.Trim().Length == 0).Take(8)).Replace("\t", "    ");
                var dots = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
                foreach (var c in new[] { Color.FromRgb(0xF8, 0x71, 0x71), Color.FromRgb(0xFB, 0xBF, 0x24), Color.FromRgb(0x34, 0xD3, 0x99) })
                    dots.Children.Add(new Border { Width = 6, Height = 6, CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(c), Margin = new Thickness(0, 0, 4, 0) });
                var code = Note(preview, string.Format(S.Lines, lines.Length), Theme.B(ink), Theme.B(dim),
                    wrap: false, mono: true, rich: false, header: dots,
                    keywords: BuildKeywordRow(item, ink, dim));
                CaptureBody(code, preview);
                return code;
            }
            case ClipKind.Link:
            {
                frame.Background = CardBg(false);
                frame.Padding = new Thickness(12, 10, 12, 9);
                bool mail = item.Text!.Trim().StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);
                var (domain, rest) = SplitLink(item.Text!.Trim());
                var head = new DockPanel();
                var icon = new Border
                {
                    Width = 20,
                    Height = 20,
                    CornerRadius = new CornerRadius(10),
                    Background = Theme.B(iconBg),
                    Margin = new Thickness(0, 0, 7, 0),
                    Child = new TextBlock
                    {
                        Text = mail ? "" : "",
                        FontFamily = new FontFamily("Segoe MDL2 Assets"),
                        FontSize = 11,
                        Foreground = Theme.B(p.Accent),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                };
                DockPanel.SetDock(icon, Dock.Left);
                head.Children.Add(icon);
                head.Children.Add(new TextBlock
                {
                    Text = domain, FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Theme.B(ink),
                });
                var stack = new StackPanel();
                stack.Children.Add(head);
                var linkChips = BuildKeywordRow(item, ink, dim);
                stack.Children.Add(new TextBlock
                {
                    Text = rest, FontSize = 11.5, Margin = new Thickness(0, 5, 0, 0),
                    MaxHeight = linkChips == null ? 40 : 18,
                    TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Theme.B(dim),
                });
                if (linkChips != null)
                {
                    // Same hairline + breathing room as the text / code / sticky footers,
                    // so the chips never crowd the URL line above them.
                    stack.Children.Add(new Border
                    {
                        BorderThickness = new Thickness(0, 0.5, 0, 0),
                        BorderBrush = Theme.B(Theme.P.Line),
                        Margin = new Thickness(0, 6, 0, 0),
                        Padding = new Thickness(0, 7, 0, 0),
                        Child = linkChips,
                    });
                }
                return stack;
            }
            case ClipKind.Color:
            {
                // 色值卡不染色：外框跟随主题，内部是复制到的真实颜色。
                frame.Background = CardBg(false);
                frame.Padding = new Thickness(6);
                var dock = new DockPanel();
                var label = new TextBlock
                {
                    Text = item.Text!.Trim(), FontFamily = new FontFamily("Consolas"), FontSize = 10, Margin = new Thickness(0, 4, 0, 1),
                    HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Theme.B(dim),
                };
                DockPanel.SetDock(label, Dock.Bottom);
                dock.Children.Add(label);
                var color = Classify.ParseColor(item.Text!) ?? Colors.Transparent;
                dock.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Background = new SolidColorBrush(color),
                    BorderBrush = B(0, 0, 0, 0x1A),
                    BorderThickness = new Thickness(1),
                });
                return dock;
            }
            case ClipKind.Files:
            {
                frame.Background = CardBg(true);
                frame.Padding = new Thickness(11, 9, 11, 9);
                var files = item.Files ?? new();
                var first = files.FirstOrDefault() ?? "";
                UIElement icon = Thumbs.FileIcon(first) is { } src
                    ? new Image { Source = src, Width = 24, Height = 24 }
                    : new TextBlock
                    {
                        Text = Directory.Exists(first) ? "" : "", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 18,
                        Foreground = Theme.B(dim), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    };
                var tile = new Border
                {
                    Width = 40,
                    Height = 40,
                    CornerRadius = new CornerRadius(9),
                    Background = Theme.B(tileBg),
                    BorderBrush = Theme.B(border),
                    BorderThickness = new Thickness(1),
                    Margin = new Thickness(0, 0, 9, 0),
                    Child = icon,
                };
                var dock = new DockPanel();
                DockPanel.SetDock(tile, Dock.Left);
                dock.Children.Add(tile);
                var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                stack.Children.Add(new TextBlock
                {
                    Text = Path.GetFileName(first.TrimEnd('\\')), FontSize = 12, FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Theme.B(ink),
                });
                stack.Children.Add(new TextBlock
                {
                    Text = files.Count > 1 ? string.Format(S.MoreFiles, files.Count - 1) : Path.GetFileName(Path.GetDirectoryName(first.TrimEnd('\\')) ?? ""),
                    FontSize = 10.5, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Theme.B(dim),
                });
                dock.Children.Add(stack);
                return dock;
            }
            case ClipKind.Sticky:
            {
                var n = Theme.NotePalette(item.NoteColor);
                Color nInk = tinted ? ink : n.ink;
                Color nDim = tinted ? dim : n.dim;
                frame.Background = tinted ? CardBg(true) : Theme.Vertical(n.top, n.bottom);
                frame.BorderBrush = Theme.B(tinted ? border : n.border);
                frame.CornerRadius = new CornerRadius(4);
                frame.Padding = new Thickness(12, 10, 12, 8);
                var text = (item.Text ?? "").Trim().Replace("\r\n", "\n").Replace('\t', ' ');
                if (text.Length > 240) text = text[..240] + "…";

                var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
                var tag = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Background = Theme.B(Theme.WithAlpha(nInk, 0x20)),
                    Padding = new Thickness(5, 1, 5, 1),
                    Child = new TextBlock { Text = S.StickyTag, FontSize = 9, FontWeight = FontWeights.SemiBold, Foreground = Theme.B(nDim) },
                };
                DockPanel.SetDock(tag, Dock.Left);
                head.Children.Add(tag);
                head.Children.Add(new TextBlock
                {
                    Text = item.Time.ToString("MM/dd"), FontSize = 9.5,
                    Foreground = Theme.B(nDim), HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                var dock = new DockPanel();
                DockPanel.SetDock(head, Dock.Top);
                dock.Children.Add(head);
                if (BuildKeywordRow(item, nInk, nDim) is { } noteChips)
                {
                    var noteChipHost = new Border
                    {
                        BorderThickness = new Thickness(0, 0.5, 0, 0),
                        BorderBrush = Theme.B(Theme.WithAlpha(nDim, 0x55)),
                        Padding = new Thickness(0, 4, 0, 0),
                        Child = noteChips,
                    };
                    DockPanel.SetDock(noteChipHost, Dock.Bottom);
                    dock.Children.Add(noteChipHost);
                }
                var noteBody = new TextBlock
                {
                    Text = text.Length == 0 ? S.StickyEmpty : text,
                    FontSize = 12.5, LineHeight = 18,
                    TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = Theme.B(nInk),
                    Opacity = text.Length == 0 ? 0.65 : 1,
                };
                bodyFull = noteBody.Text;
                bodyText = noteBody;
                dock.Children.Add(noteBody);
                var grid = new Grid();
                grid.Children.Add(dock);
                grid.Children.Add(new System.Windows.Shapes.Path // folded bottom-right corner
                {
                    Data = Geometry.Parse("M 0,14 L 14,0 L 14,14 Z"),
                    Fill = Theme.B(Theme.WithAlpha(nInk, 0x20)),
                    Width = 14, Height = 14,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    IsHitTestVisible = false,
                });
                return grid;
            }
            default:
            {
                frame.Background = CardBg(true);
                frame.Padding = new Thickness(12, 10, 12, 8);
                var text = (item.Text ?? "").Trim().Replace("\r\n", "\n").Replace('\t', ' ');
                if (text.Length > 300) text = text[..300];
                var paper = Note(text, string.Format(S.Chars, (item.Text ?? "").Length), Theme.B(ink), Theme.B(dim),
                    wrap: true, mono: false, rich: item.IsRich, header: null,
                    keywords: BuildKeywordRow(item, ink, dim));
                CaptureBody(paper, text);
                return paper;
            }
        }
    }

    static UIElement Note(string text, string footer, Brush fg, Brush dim, bool wrap, bool mono, bool rich, UIElement? header, WrapPanel? keywords = null)
    {
        var dock = new DockPanel();
        if (header != null)
        {
            DockPanel.SetDock(header, Dock.Top);
            dock.Children.Add(header);
        }
        // The old "Aa" rich-text badge is gone: its meaning now lives in the card tooltip.
        var foot = new DockPanel { Margin = new Thickness(0, 3, 0, 0) };
        if (keywords != null)
            // 0.19.0 · a hairline separates the chip row from the body text.
            foot.Children.Add(new Border
            {
                BorderThickness = new Thickness(0, 0.5, 0, 0),
                BorderBrush = Theme.B(Theme.P.Line),
                Padding = new Thickness(0, 4, 0, 0),
                Child = keywords,
            }); // char/line count moved to the tooltip
        else
            foot.Children.Add(new TextBlock { Text = footer, FontSize = 10, Foreground = dim, HorizontalAlignment = HorizontalAlignment.Right });
        DockPanel.SetDock(foot, Dock.Bottom);
        dock.Children.Add(foot);
        var body = new TextBlock
        {
            Text = text,
            Foreground = fg,
            FontSize = mono ? 11 : 12.5,
            LineHeight = mono ? 15 : 18,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        if (mono) body.FontFamily = new FontFamily("Consolas");
        dock.Children.Add(body);
        dock.Tag = body; // CardView uses this to paint search hits
        return dock;
    }

    static (string domain, string rest) SplitLink(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return (url, "");
        if (u.Scheme == "mailto") return (url[7..], "");
        var host = u.Host.StartsWith("www.") ? u.Host[4..] : u.Host;
        var rest = Uri.UnescapeDataString(u.PathAndQuery + u.Fragment);
        return (host, rest == "/" ? "" : rest);
    }

    // Border rounds its background but not its content; clip the content to match.
    static void Round(FrameworkElement e, double r) =>
        e.SizeChanged += (_, _) => e.Clip = new RectangleGeometry(new Rect(e.RenderSize), r, r);

    static void Fade(UIElement e, double to, int ms) =>
        e.BeginAnimation(OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)));

    static SolidColorBrush B(byte r, byte g, byte b, byte a = 0xFF) => new(Color.FromArgb(a, r, g, b));
    static LinearGradientBrush Horizontal(Color a, Color b, Color c) => new(new GradientStopCollection
    {
        new GradientStop(a, 0), new GradientStop(b, 0.55), new GradientStop(c, 1),
    }, 0);

    void OnDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            Cancel();
            actions.Open(Item);
            return;
        }
        // Ctrl+Click picks the card for merge / sequence paste. It never starts a drag, a hold
        // or a take, and it is deliberately ignored outside the real app (Preview passes null).
        if (actions != null && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            actions.ToggleMulti(Item);
            Cancel();
            return;
        }
        pressed = true;
        downAt = e.GetPosition(null);
        frame.CaptureMouse();
        holdTimer.Start();
    }

    void OnMove(object sender, MouseEventArgs e)
    {
        if (!pressed) return;
        var d = e.GetPosition(null) - downAt;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        Cancel();
        actions.DragOut(Item, this);
    }

    void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (!pressed) return;
        e.Handled = true;
        Cancel();
        actions.Primary(Item, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift), this);
    }

    void OnHold(object? sender, EventArgs e)
    {
        if (!pressed) { holdTimer.Stop(); return; }
        Cancel();
        actions.Edit(Item);
    }

    void Cancel()
    {
        pressed = false;
        holdTimer.Stop();
        if (frame.IsMouseCaptured) frame.ReleaseMouseCapture();
    }
}
