// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Windows;
using System.Windows.Media;

namespace Bitgem.Wallet.App;

/// <summary>A QR code with the mark of the coin in the middle. Always dark on white, so that every phone can read it.</summary>
public sealed class QrView : FrameworkElement
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string), typeof(QrView), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }

    /// <summary>The coin in the middle.</summary>
    public string Symbol { get; set; } = "GEM";
    /// <summary>Draws the mark; without it the code has no mark.</summary>
    public static Action<DrawingContext, Point, double, string>? Mark { get; set; }

    protected override void OnRender(DrawingContext d)
    {
        d.DrawRoundedRectangle(Brushes.White, null, new Rect(0, 0, ActualWidth, ActualHeight), 6, 6);
        if (Text.Length == 0) return;
        var m = QrCode.Encode(Text);
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var u = Math.Floor(Math.Min(ActualWidth, ActualHeight) / (QrCode.Size + 8) * dpi) / dpi; // whole pixels, 4 quiet modules
        var o = Math.Round((ActualWidth - u * QrCode.Size) / 2 * dpi) / dpi;
        var ink = new SolidColorBrush(Color.FromRgb(0x0a, 0x22, 0x19));
        for (int y = 0; y < QrCode.Size; y++)
            for (int x = 0; x < QrCode.Size; x++)
            {
                if (!m[y, x]) continue;
                int run = 1;
                while (x + run < QrCode.Size && m[y, x + run]) run++;
                d.DrawRectangle(ink, null, new Rect(o + x * u, o + y * u, run * u, u));
                x += run;
            }
        if (Mark is null) return;
        var c = o + QrCode.Size * u / 2;
        var r = u * 4.5;
        d.DrawRectangle(Brushes.White, null, new Rect(c - r, c - r, 2 * r, 2 * r));
        Mark(d, new Point(c, c), r * 1.84, Symbol);
    }
}
