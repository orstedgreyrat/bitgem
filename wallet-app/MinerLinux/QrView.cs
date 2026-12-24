// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Bitgem.Wallet;

namespace Bitgem.Miner;

/// <summary>A QR code, always dark on white, as App/QrView.cs.</summary>
public sealed class QrView : Control
{
    private static readonly IBrush Ink = new ImmutableSolidColorBrush(Color.FromRgb(0x0a, 0x22, 0x19));
    private string _text = "";
    public string Text { get => _text; set { _text = value; InvalidateVisual(); } }

    public override void Render(DrawingContext d)
    {
        d.DrawRectangle(Brushes.White, null, new RoundedRect(new Rect(Bounds.Size), 6));
        if (Text.Length == 0) return;
        var m = QrCode.Encode(Text);
        double u = Math.Floor(Math.Min(Bounds.Width, Bounds.Height) / (QrCode.Size + 8)), o = Math.Round((Bounds.Width - u * QrCode.Size) / 2);
        for (int y = 0; y < QrCode.Size; y++)
            for (int x = 0; x < QrCode.Size; x++)
            {
                if (!m[y, x]) continue;
                int run = 1;
                while (x + run < QrCode.Size && m[y, x + run]) run++;
                d.DrawRectangle(Ink, null, new Rect(o + x * u, o + y * u, run * u, u));
                x += run;
            }
    }
}
