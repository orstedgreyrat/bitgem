// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Bitgem.Miner;

/// <summary>The amber faceted surface of the card, as Facets in App/Gem.cs draws it.</summary>
public sealed class Facets : Control
{
    // The amber gem: four facets from light to dark.
    private static readonly IBrush[] Amber = [.. new[] { "#E2A336", "#C78520", "#935D0E", "#6B4107" }.Select(c => (IBrush)new ImmutableSolidColorBrush(Color.Parse(c)))];

    internal static Geometry Face(Point[] p)
    {
        var g = new StreamGeometry();
        using (var s = g.Open()) { s.BeginFigure(p[0], true); foreach (var q in p[1..]) s.LineTo(q); s.EndFigure(true); }
        return g;
    }

    /// <summary>The corners that both Facets and Glint use.</summary>
    internal static (double X, double Y) Corner(Size size) => (Math.Max(size.Width - 180, size.Width * 0.6), size.Height * 0.29);

    public override void Render(DrawingContext d)
    {
        double w = Bounds.Width, h = Bounds.Height;
        var (x, y) = Corner(Bounds.Size);
        using (d.PushClip(new RoundedRect(new Rect(0, 0, w, h), 10)))
        {
            d.DrawRectangle(Amber[2], null, new Rect(0, 0, w, h));
            using (d.PushOpacity(.28)) d.DrawGeometry(Amber[1], null, Face([new(x - 190, h), new(x, y), new(x - 60, 0), new(x - 298, 0)]));
            using (d.PushOpacity(.55)) d.DrawGeometry(Amber[1], null, Face([new(x, y), new(x + 90, 0), new(w, 0), new(w, h)]));
            d.DrawGeometry(Amber[3], null, Face([new(x - 190, h), new(x, y), new(w, h)]));
        }
    }
}

/// <summary>Light on one facet of the card, so that the gem seems to be worked on while mining (Miner/Glint.cs).</summary>
public sealed class Glint : Control
{
    public const int Faces = 4;
    private int _face;
    public int Face { get => _face; set { _face = value; InvalidateVisual(); } }

    public override void Render(DrawingContext d)
    {
        double w = Bounds.Width, h = Bounds.Height;
        var (x, y) = Facets.Corner(Bounds.Size);
        Point[] p = Face switch
        {
            0 => [new(x - 190, h), new(x, y), new(x - 60, 0), new(x - 298, 0)],
            1 => [new(x - 60, 0), new(x + 90, 0), new(x, y)],
            2 => [new(x, y), new(x + 90, 0), new(w, 0), new(w, h)],
            _ => [new(x - 190, h), new(x, y), new(w, h)],
        };
        using (d.PushClip(new RoundedRect(new Rect(0, 0, w, h), 10))) d.DrawGeometry(Brushes.White, null, Facets.Face(p));
    }
}
