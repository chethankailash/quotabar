using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using QuotaBar.Core;
using Path = System.Windows.Shapes.Path;

namespace QuotaBar;

/// <summary>Building blocks for the popup and the desktop widget, built in code (the views
/// are re-created on every change, like the macOS app's SwiftUI views).</summary>
public static class Views
{
    // Layout helpers

    public static StackPanel VStack(double spacing, params UIElement?[] children) =>
        Stack(Orientation.Vertical, spacing, children);

    public static StackPanel HStack(double spacing, params UIElement?[] children) =>
        Stack(Orientation.Horizontal, spacing, children);

    private static StackPanel Stack(Orientation o, double spacing, UIElement?[] children)
    {
        var panel = new StackPanel { Orientation = o };
        foreach (var child in children)
        {
            if (child is null) continue;
            if (panel.Children.Count > 0 && child is FrameworkElement fe)
            {
                var m = fe.Margin;
                fe.Margin = o == Orientation.Vertical
                    ? new Thickness(m.Left, m.Top + spacing, m.Right, m.Bottom)
                    : new Thickness(m.Left + spacing, m.Top, m.Right, m.Bottom);
            }
            panel.Children.Add(child);
        }
        return panel;
    }

    public static TextBlock Text(string text, double size, Brush brush, FontWeight? weight = null,
        FontFamily? font = null, bool wrap = false) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = brush,
        FontWeight = weight ?? FontWeights.Normal,
        FontFamily = font ?? Theme.Font,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static T Named<T>(T element, string name) where T : DependencyObject
    {
        AutomationProperties.SetName(element, name);
        return element;
    }

    // Small pieces

    public static Border Pill(DerivedProvider p, Theme.Palette pal, double size = 11)
    {
        var (text, kind) = Derive.StatusPill(p);
        var c = kind switch
        {
            PillKind.Live => pal.Live,
            PillKind.Bad => pal.Bad,
            _ => pal.Idle,
        };
        return new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(7, 1, 7, 2),
            Background = Theme.Solid(Color.FromArgb((byte)(c.A * 0.16), c.R, c.G, c.B)),
            Child = Text(text, size, Theme.Solid(c), FontWeights.SemiBold),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
    }

    public static Border Chip(string text, Theme.Palette pal) => new()
    {
        CornerRadius = new CornerRadius(999),
        Padding = new Thickness(6, 0, 6, 1),
        Background = pal.Chip,
        Child = Text(text, 10, pal.Text, FontWeights.SemiBold),
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static FrameworkElement Logo(ProviderInfo info, double size, Brush fallbackBrush)
    {
        if (Theme.Logo(info.Icon) is { } src)
        {
            var img = new Image { Source = src, Width = size, Height = size, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            return img;
        }
        var t = Text(info.Name[..1], size * 0.7, fallbackBrush, FontWeights.Bold);
        t.HorizontalAlignment = HorizontalAlignment.Center;
        return new Grid { Width = size, Height = size, Children = { t } };
    }

    /// <summary>A ring <paramref name="fraction"/> full, clockwise from the top. The stroke is
    /// centred on a circle of diameter <paramref name="size"/>.</summary>
    public static Grid Ring(double fraction, (string, string) colors, bool dimmed, double size,
        double thickness, Brush track, UIElement? center = null)
    {
        var f = Math.Clamp(fraction, 0, 1);
        var outer = size + thickness;
        var grid = new Grid { Width = outer, Height = outer };
        grid.Children.Add(new Ellipse
        {
            Width = outer,
            Height = outer,
            Stroke = track,
            StrokeThickness = thickness,
        });
        var brush = Theme.Gradient(colors, 45);
        UIElement? arc = null;
        if (f >= 0.9995)
        {
            arc = new Ellipse { Width = outer, Height = outer, Stroke = brush, StrokeThickness = thickness };
        }
        else if (f > 0)
        {
            var c = outer / 2;
            var r = size / 2;
            var a = 2 * Math.PI * f;
            var figure = new PathFigure { StartPoint = new Point(c, c - r), IsClosed = false, IsFilled = false };
            figure.Segments.Add(new ArcSegment(
                new Point(c + r * Math.Sin(a), c - r * Math.Cos(a)), new Size(r, r), 0,
                isLargeArc: f > 0.5, SweepDirection.Clockwise, isStroked: true));
            var geometry = new PathGeometry([figure]);
            geometry.Freeze();
            arc = new Path
            {
                Data = geometry,
                Stroke = brush,
                StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
            };
        }
        if (arc is not null)
        {
            arc.Opacity = dimmed ? 0.45 : 1;
            grid.Children.Add(arc);
        }
        if (center is FrameworkElement fe)
        {
            fe.HorizontalAlignment = HorizontalAlignment.Center;
            fe.VerticalAlignment = VerticalAlignment.Center;
        }
        if (center is not null) grid.Children.Add(center);
        return grid;
    }

    private static TextBlock Link(string text, string url, Brush brush)
    {
        var link = new Hyperlink(new Run(text))
        {
            NavigateUri = new Uri(url),
            Foreground = brush,
            TextDecorations = null,
        };
        link.RequestNavigate += (_, e) =>
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            e.Handled = true;
        };
        return new TextBlock(link) { FontSize = 11, FontFamily = Theme.Font, HorizontalAlignment = HorizontalAlignment.Right };
    }

    // Popup

    /// <summary>One limit: label, big percentage, bar and reset time.</summary>
    public static FrameworkElement WindowRow(DerivedWindow w, (string, string) providerGradient, long now,
        Theme.Palette pal)
    {
        var colors = Derive.LevelGradient(Derive.LevelFor(w.Remaining)) ?? providerGradient;

        var top = new DockPanel { LastChildFill = true };
        var left = Text("left", 11, pal.Secondary);
        left.VerticalAlignment = VerticalAlignment.Bottom;
        left.Margin = new Thickness(4, 0, 0, 3);
        DockPanel.SetDock(left, Dock.Right);
        var pct = Text(Derive.FormatPercent(w.Remaining), 20, pal.Text, FontWeights.Bold, Theme.DisplayFont);
        pct.VerticalAlignment = VerticalAlignment.Bottom;
        DockPanel.SetDock(pct, Dock.Right);
        var label = Text(w.Label, 13, pal.Text);
        label.VerticalAlignment = VerticalAlignment.Bottom;
        label.Margin = new Thickness(0, 0, 0, 2);
        top.Children.Add(left);
        top.Children.Add(pct);
        top.Children.Add(label);

        var bar = new Grid { Height = 7 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w.Remaining, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100 - w.Remaining, GridUnitType.Star) });
        var track = new Border { CornerRadius = new CornerRadius(3.5), Background = pal.Track };
        Grid.SetColumnSpan(track, 2);
        bar.Children.Add(track);
        if (w.Remaining > 0)
            bar.Children.Add(new Border { CornerRadius = new CornerRadius(3.5), Background = Theme.Gradient(colors) });

        var bottom = new DockPanel();
        if (w.Pending)
        {
            bottom.Children.Add(Text("Reset pending", 11, pal.Secondary));
        }
        else if (w.ResetsAt is { } r)
        {
            var inText = Text($"in {Derive.FormatDuration(w.ResetsIn ?? 0)}", 11, pal.Text, FontWeights.SemiBold);
            DockPanel.SetDock(inText, Dock.Right);
            bottom.Children.Add(inText);
            bottom.Children.Add(Text($"Resets {Derive.FormatClock(r, now)}", 11, pal.Secondary));
        }
        else
        {
            bottom.Children.Add(Text("Reset time unknown", 11, pal.Secondary));
        }

        return Named(VStack(5, top, bar, bottom), $"{w.Label}: {Derive.FormatPercent(w.Remaining)} left");
    }

    public static FrameworkElement ProviderCard(DerivedProvider p, long now, Theme.Palette pal)
    {
        var info = p.Info!;
        var tint = info.Gradient.Dark;

        var logoTile = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(8),
            Background = Theme.Solid(tint, 0.15),
            Child = Logo(info, 22, pal.Text),
        };
        var nameRow = HStack(6, Text(info.Name, 16, pal.Text, FontWeights.SemiBold),
            p.Plan is { } plan ? Chip(Capitalize(plan), pal) : null);
        var titles = VStack(0, nameRow, Text(info.Via, 11, pal.Secondary));
        titles.Margin = new Thickness(10, 0, 0, 0);
        var pill = Pill(p, pal);
        DockPanel.SetDock(pill, Dock.Right);
        var header = new DockPanel { LastChildFill = true };
        header.Children.Add(pill);
        DockPanel.SetDock(logoTile, Dock.Left);
        header.Children.Add(logoTile);
        header.Children.Add(titles);

        var body = new List<UIElement?> { header };
        body.AddRange(p.Windows.Select(w => WindowRow(w, info.Gradient, now, pal)));
        if (Derive.GuiMessage(p) is { } msg)
            body.Add(Text(msg, 11, pal.Secondary, wrap: true));
        else if (p.State == "stale" && info.IdleHint is { } hint)
            body.Add(Text(hint, 11, pal.Secondary, wrap: true));
        body.Add(Link("Usage settings ↗", info.UsageUrl, pal.Secondary));

        return Named(new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14),
            Background = new LinearGradientBrush(
                Theme.Hex(tint, pal.Dark ? 0.22 : 0.12), Theme.Hex(tint, 0.04), 45),
            BorderBrush = Theme.Solid(tint, 0.3),
            BorderThickness = new Thickness(1),
            Opacity = Derive.IsQuiet(p) ? 0.75 : 1,
            Child = VStack(10, [.. body]),
        }, info.Name);
    }

    // Desktop widget (always dark, like the macOS widget)

    public static FrameworkElement CompactBlock(DerivedProvider p, long now, Theme.Palette pal)
    {
        var info = p.Info!;
        var tight = p.Tightest;
        var ring = Ring(
            (tight?.Remaining ?? 0) / 100,
            tight is null ? info.Gradient : Derive.RingGradient(tight, info),
            tight is null || Derive.IsDimmed(p, tight),
            52, 6, pal.Track, Logo(info, 24, pal.Text));

        var lines = new List<UIElement?>
        {
            HStack(6, Text(info.Name, 13, pal.Text, FontWeights.SemiBold), Pill(p, pal, 10)),
        };
        if (tight is not null)
        {
            var big = Text(Derive.FormatPercent(tight.Remaining), 26, pal.Text, FontWeights.Bold, Theme.DisplayFont);
            var sub = Text($"left · {tight.ShortLabel}", 11, pal.Secondary);
            sub.VerticalAlignment = VerticalAlignment.Bottom;
            sub.Margin = new Thickness(0, 0, 0, 5);
            lines.Add(HStack(4, big, sub));
            lines.Add(Text(Derive.CompactResetText(tight, now), 11, pal.Text));
            if (Derive.OtherWindowsSummary(p) is { } others)
                lines.Add(Text(others, 10, pal.Secondary));
        }
        else
        {
            var t = Text(Derive.GuiMessage(p) ?? "No data", 11, pal.Secondary, wrap: true);
            t.MaxWidth = 180;
            lines.Add(t);
        }
        var text = VStack(2, [.. lines]);
        text.VerticalAlignment = VerticalAlignment.Center;
        var label = tight is null
            ? $"{info.Name}: {Derive.StatusPill(p).Text}"
            : $"{info.Name}: {Derive.FormatPercent(tight.Remaining)} left, {Derive.CompactResetText(tight, now)}";
        return Named(HStack(12, ring, text), label);
    }

    public static FrameworkElement DetailedBlock(DerivedProvider p, long now, Theme.Palette pal)
    {
        var info = p.Info!;
        var tint = info.Gradient.Dark;
        var pill = Pill(p, pal);
        DockPanel.SetDock(pill, Dock.Right);
        var header = new DockPanel();
        header.Children.Add(pill);
        header.Children.Add(HStack(8, Logo(info, 18, pal.Text),
            Text(info.Name, 14, pal.Text, FontWeights.SemiBold),
            p.Plan is { } plan ? Chip(Capitalize(plan), pal) : null));

        var body = new List<UIElement?> { header };
        if (p.Windows.Count == 0)
        {
            body.Add(Text(Derive.GuiMessage(p) ?? "No data", 11, pal.Secondary, wrap: true));
        }
        else
        {
            var row = new UniformGrid { Rows = 1, Columns = p.Windows.Count };
            foreach (var w in p.Windows)
            {
                var (when, at) = Derive.DetailedResetText(w, now);
                var center = VStack(0,
                    Text(Derive.FormatPercent(w.Remaining), 20, pal.Text, FontWeights.Bold, Theme.DisplayFont),
                    Text("left", 10, pal.Secondary));
                foreach (UIElement c in center.Children)
                    if (c is FrameworkElement fe) fe.HorizontalAlignment = HorizontalAlignment.Center;
                var cell = VStack(3,
                    Ring(w.Remaining / 100, Derive.RingGradient(w, info), Derive.IsDimmed(p, w), 84, 8,
                        pal.Track, center),
                    Text(w.Label, 11, pal.Text, FontWeights.SemiBold),
                    Text(when, 11, pal.Text),
                    at.Length > 0 ? Text(at, 10, pal.Secondary) : null);
                cell.HorizontalAlignment = HorizontalAlignment.Center;
                foreach (UIElement c in cell.Children)
                    if (c is FrameworkElement fe) fe.HorizontalAlignment = HorizontalAlignment.Center;
                row.Children.Add(Named(cell, $"{w.Label}: {Derive.FormatPercent(w.Remaining)} left, {when}"));
            }
            body.Add(row);
            if (p.State != "fresh" && Derive.GuiMessage(p) is { } msg)
                body.Add(Text(msg, 11, pal.Secondary, wrap: true));
        }

        return Named(new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12),
            Background = new LinearGradientBrush(Theme.Hex(tint, 0.22), Theme.Hex(tint, 0.06), 45),
            Child = VStack(12, [.. body]),
        }, info.Name);
    }

    private static string Capitalize(string s) =>
        s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
