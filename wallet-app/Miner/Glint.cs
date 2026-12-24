// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Windows;
using System.Windows.Media;

namespace Bitgem.Miner;

/// <summary>Light on one facet of the card (see Facets), so that the gem seems to be worked on while mining.</summary>
public sealed class Glint : FrameworkElement
{
    public const int Faces = 4;
    public static readonly DependencyProperty FaceProperty = DependencyProperty.Register(nameof(Face), typeof(int), typeof(Glint), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));
    public int Face { get => (int)GetValue(FaceProperty); set => SetValue(FaceProperty, value); }

    protected override void OnRender(DrawingContext d)
    {
        // The same corners as Facets.
        double w = ActualWidth, h = ActualHeight, x = Math.Max(w - 180, w * 0.6), y = h * 0.29;
        Point[] p = Face switch
        {
            0 => [new(x - 190, h), new(x, y), new(x - 60, 0), new(x - 298, 0)],
            1 => [new(x - 60, 0), new(x + 90, 0), new(x, y)],
            2 => [new(x, y), new(x + 90, 0), new(w, 0), new(w, h)],
            _ => [new(x - 190, h), new(x, y), new(w, h)],
        };
        var g = new StreamGeometry();
        using (var s = g.Open()) { s.BeginFigure(p[0], true, true); s.PolyLineTo(p[1..], false, false); }
        d.PushClip(new RectangleGeometry(new Rect(0, 0, w, h), 10, 10));
        d.DrawGeometry(Brushes.White, null, g);
        d.Pop();
    }
}
