// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Windows;
using System.Windows.Media;

namespace Bitgem.Wallet.App;

/// <summary>The cut gem of a wallet, in its color.</summary>
public sealed class Gem : FrameworkElement
{
    public static readonly DependencyProperty ColorProperty = DependencyProperty.Register(nameof(Color), typeof(string), typeof(Gem), new FrameworkPropertyMetadata("emerald", FrameworkPropertyMetadataOptions.AffectsRender));
    public string Color { get => (string)GetValue(ColorProperty); set => SetValue(ColorProperty, value); }

    /// <summary>Four facets from light to dark.</summary>
    public static readonly Dictionary<string, Brush[]> Colors = new()
    {
        ["emerald"] = Set("#1BA777", "#149066", "#0B6B4A", "#085041"),
        ["sapphire"] = Set("#4E93E6", "#3277CC", "#1D539B", "#143A70"),
        ["amber"] = Set("#E2A336", "#C78520", "#935D0E", "#6B4107"),
        ["ruby"] = Set("#E0607A", "#C44360", "#942A44", "#6A1A2E"),
        ["amethyst"] = Set("#A07BE0", "#8259C8", "#5C3999", "#40256F"),
    };
    public static Brush[] Of(string color) => Colors.GetValueOrDefault(color) ?? Colors["emerald"];
    private static Brush[] Set(params string[] c) => [.. c.Select(x => { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(x)); b.Freeze(); return (Brush)b; })];
    private static Geometry G(string path) { var g = Geometry.Parse(path); g.Freeze(); return g; }
    private static readonly Geometry Whole = G("M0,-92 L80,-46 V46 L0,92 L-80,46 V-46 Z"), Light = G("M-80,-46 L0,-92 V0 Z"), Middle = G("M0,-92 L80,-46 L0,0 Z M-80,46 V-46 L0,0 Z"), Dark = G("M80,46 L0,92 V0 Z");

    protected override void OnRender(DrawingContext d)
    {
        var c = Of(Color);
        var s = Math.Min(ActualWidth / 160, ActualHeight / 184);
        d.PushTransform(new MatrixTransform(s, 0, 0, s, ActualWidth / 2, ActualHeight / 2));
        d.DrawGeometry(c[2], null, Whole);
        d.DrawGeometry(c[0], null, Light);
        d.DrawGeometry(c[1], null, Middle);
        d.DrawGeometry(c[3], null, Dark);
        d.Pop();
    }
}

/// <summary>The large faceted surface behind the balance.</summary>
public sealed class Facets : FrameworkElement
{
    public static readonly DependencyProperty ColorProperty = DependencyProperty.Register(nameof(Color), typeof(string), typeof(Facets), new FrameworkPropertyMetadata("emerald", FrameworkPropertyMetadataOptions.AffectsRender));
    public string Color { get => (string)GetValue(ColorProperty); set => SetValue(ColorProperty, value); }

    protected override void OnRender(DrawingContext d)
    {
        var c = Gem.Of(Color);
        double w = ActualWidth, h = ActualHeight, x = Math.Max(w - 180, w * 0.6), y = h * 0.29;
        d.PushClip(new RectangleGeometry(new Rect(0, 0, w, h), 10, 10));
        d.DrawRectangle(c[2], null, new Rect(0, 0, w, h));
        void Face(Brush b, double opacity, params Point[] p)
        {
            var g = new StreamGeometry();
            using (var s = g.Open()) { s.BeginFigure(p[0], true, true); s.PolyLineTo(p[1..], false, false); }
            d.PushOpacity(opacity);
            d.DrawGeometry(b, null, g);
            d.Pop();
        }
        Face(c[1], .28, new(x - 190, h), new(x, y), new(x - 60, 0), new(x - 298, 0));
        Face(c[1], .55, new(x, y), new(x + 90, 0), new(w, 0), new(w, h));
        Face(c[3], 1, new(x - 190, h), new(x, y), new(w, h));
        d.Pop();
    }
}

/// <summary>The Bitgem logo.</summary>
public sealed class Logo : FrameworkElement
{
    /// <summary>White, for use on a colored surface.</summary>
    public bool Plain { get; set; }
    private static readonly Geometry Letter = Geometry.Parse("M-43,-25 L-14,-41.86 V-59 L-5,-64 V-47.09 L0,-50 L5,-47.09 V-64 L14,-59 V-41.86 L43,-25 L24,-14 L0,-28 L-24,-14 V14 L0,28 L24,14 H-3.8 L8,-6 H43 V25 L14,41.86 V59 L5,64 V47.09 L0,50 L-5,47.09 V64 L-14,59 V41.86 L-43,25 Z");
    private static readonly Geometry Whole = Geometry.Parse("M0,-92 L80,-46 V46 L0,92 L-80,46 V-46 Z"), Light = Geometry.Parse("M-80,-46 L0,-92 V0 Z"), Middle = Geometry.Parse("M0,-92 L80,-46 L0,0 Z M-80,46 V-46 L0,0 Z"), Dark = Geometry.Parse("M80,46 L0,92 V0 Z");

    public static void Draw(DrawingContext d, Point center, double radius, bool plain)
    {
        var s = radius / 92;
        d.PushTransform(new MatrixTransform(s, 0, 0, s, center.X, center.Y));
        if (plain) d.DrawGeometry(Brushes.White, null, new CombinedGeometry(GeometryCombineMode.Exclude, Whole, Letter));
        else
        {
            var c = Gem.Of("emerald");
            d.DrawGeometry(c[2], null, Whole);
            d.DrawGeometry(c[0], null, Light);
            d.DrawGeometry(c[1], null, Middle);
            d.DrawGeometry(c[3], null, Dark);
            d.DrawGeometry(Brushes.White, null, Letter);
        }
        d.Pop();
    }

    protected override void OnRender(DrawingContext d) => Draw(d, new Point(ActualWidth / 2, ActualHeight / 2), Math.Min(ActualWidth / 160 * 92, ActualHeight / 2), Plain);
}
