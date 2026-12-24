// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace Bitgem.Wallet.App;

/// <summary>The round mark of a coin, with a small mark of its network when that is another one.</summary>
public sealed class CoinMark : FrameworkElement
{
    private static DependencyProperty Property(string name, Type type, object? start) => DependencyProperty.Register(name, type, typeof(CoinMark), new FrameworkPropertyMetadata(start, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty SymbolProperty = Property(nameof(Symbol), typeof(string), "GEM");
    public static readonly DependencyProperty BadgeProperty = Property(nameof(Badge), typeof(string), "");
    public static readonly DependencyProperty RingProperty = Property(nameof(Ring), typeof(Brush), null);
    public string Symbol { get => (string)GetValue(SymbolProperty); set => SetValue(SymbolProperty, value); }
    public string Badge { get => (string)GetValue(BadgeProperty); set => SetValue(BadgeProperty, value); }
    /// <summary>The color behind the mark, for the gap around the small one.</summary>
    public Brush Ring { get => (Brush)GetValue(RingProperty); set => SetValue(RingProperty, value); }

    public CoinMark() => SetResourceReference(RingProperty, "Win");
    public CoinMark(Asset a, double size) : this() { (Symbol, Badge) = (SymbolOf(a), BadgeOf(a)); Width = Height = size; }

    /// <summary>A token that the person added never gets the mark of a known coin, whatever it calls itself.</summary>
    public static string SymbolOf(Asset a) => a.Custom ? "?" + a.Symbol : a.Symbol;
    public static string BadgeOf(Asset a) => a.Net is not { } n || !a.IsToken && n.Id != "base" ? "" : Mark(n);
    public static string Mark(CoinNetwork n) => n.Id == "base" ? "BASE" : n.Symbol;

    private static Brush B(string c) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(c)); b.Freeze(); return b; }
    private static Geometry G(string path) { var g = Geometry.Parse(path); g.Freeze(); return g; }
    private static Pen P(double width) { var p = new Pen(Brushes.White, width) { LineJoin = PenLineJoin.Round }; p.Freeze(); return p; }
    private sealed record Shape(Geometry Path, Brush? Fill, Pen? Line = null);
    /// <summary>Drawn on a square of 32 by 32.</summary>
    private static readonly Dictionary<string, (Brush Back, Shape[] Shapes)> Marks = new()
    {
        ["ETH"] = (B("#5063c4"), [new(G("M16,5 L9.5,16.2 L16,20 Z M9.5,17.8 L16,27 V21.6 Z"), Brushes.White), new(G("M16,5 L22.5,16.2 L16,20 Z M22.5,17.8 L16,27 V21.6 Z"), B("#cdd5f7"))]),
        ["BNB"] = (B("#e0a800"), [new(G("M16,6 L20,10 L16,14 L12,10 Z M9,13 L12,16 L9,19 L6,16 Z M23,13 L26,16 L23,19 L20,16 Z M16,13 L19,16 L16,19 L13,16 Z M16,18 L20,22 L16,26 L12,22 Z"), Brushes.White)]),
        ["USDT"] = (B("#1d8468"), [new(G("M9,8 H23 V12 H18 V15 C22,15.2 24,15.9 24,16.9 C24,17.9 22,18.6 18,18.8 V25 H14 V18.8 C10,18.6 8,17.9 8,16.9 C8,15.9 10,15.2 14,15 V12 H9 Z"), Brushes.White)]),
        ["POL"] = (B("#6b3fd4"), [new(G("M16,7 L23.5,11.5 V20.5 L16,25 L8.500,20.5 V11.5 Z"), null, P(2.2))]),
        ["BASE"] = (B("#1f4fe0"), [new(G("M16,7 A9,9 0 1 1 7.1,17.3 H18 V14.7 H7.1 A9,9 0 0 1 16,7 Z"), Brushes.White)]),
        ["SOL"] = (B("#5b2fb3"), [new(G("M11,9 H25 L21.5,12.5 H7.5 Z M11,19.5 H25 L21.5,23 H7.5 Z"), B("#5ff0c0")), new(G("M7.5,14.3 H21.5 L25,17.8 H11 Z"), B("#b9a2ff"))]),
        ["TRX"] = (B("#c2232a"), [new(G("M7.5,8.5 L21,11 L25,15.2 L15,25.5 Z M7.5,8.5 L16.5,16 L25,15.2 M16.5,16 L15,25.5"), null, P(1.8))]),
        ["USDC"] = (B("#2566b8"), []),
        ["BTC"] = (B("#d9720b"), []),
    };
    private static readonly Brush Other = B("#5b6b64");

    public static void Draw(DrawingContext d, Point center, double size, string symbol)
    {
        if (symbol == "GEM") { Logo.Draw(d, center, size / 2, false); return; }
        var (back, shapes) = Marks.GetValueOrDefault(symbol, (Other, []));
        var s = size / 32;
        d.PushTransform(new MatrixTransform(s, 0, 0, s, center.X - size / 2, center.Y - size / 2));
        d.DrawEllipse(back, null, new Point(16, 16), 16, 16);
        foreach (var p in shapes) d.DrawGeometry(p.Fill, p.Line, p.Path);
        if (shapes.Length == 0)
        {
            var text = new FormattedText(symbol == "USDC" ? "$" : symbol == "BTC" ? "₿" : symbol.TrimStart('?')[..1].ToUpperInvariant(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), symbol is "USDC" or "BTC" ? 20 : 17, Brushes.White, 1);
            d.DrawText(text, new Point(16 - text.Width / 2, 16 - text.Height / 2));
        }
        d.Pop();
    }

    protected override void OnRender(DrawingContext d)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        Draw(d, new Point(size / 2, size / 2), size, Symbol);
        if (Badge.Length == 0) return;
        var small = Math.Round(size * 0.4);
        var at = new Point(size + 3 - small / 2, size + 3 - small / 2);
        d.DrawEllipse(Ring, null, at, small / 2 + 2, small / 2 + 2);
        Draw(d, at, small, Badge);
    }
}

/// <summary>Parts that show coins, used by several pages.</summary>
public static class Coins
{
    private static Session S => App.Session;

    public static TextBlock Muted(string text, double size = 12.5)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Mute");
        return t;
    }

    public static string Under(Asset a) => a.IsGem ? "Checked by your own node" : a.NetworkName == a.Name ? $"{a.NetworkName} network" : a.NetworkName;

    /// <summary>Mark, name and network on the left. <paramref name="right"/> goes to the other side.</summary>
    public static Grid Line(Asset a, UIElement? right, bool tag = false, string? under = null, string ring = "Win")
    {
        var mark = new CoinMark(a, 36) { HorizontalAlignment = HorizontalAlignment.Left };
        mark.SetResourceReference(CoinMark.RingProperty, ring);
        var name = new StackPanel { Orientation = Orientation.Horizontal, Children = { new TextBlock { Text = a.Name, FontWeight = FontWeights.SemiBold } } };
        if (tag && a.IsGem)
        {
            var t = new TextBlock { Text = "Quantum-resistant", FontSize = 11.5, FontWeight = FontWeights.SemiBold };
            t.SetResourceReference(TextBlock.ForegroundProperty, "In");
            var box = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 1, 7, 2), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Child = t };
            box.SetResourceReference(Border.BackgroundProperty, "Soft");
            name.Children.Add(box);
        }
        var g = new Grid { ColumnDefinitions = { new() { Width = new GridLength(50) }, new(), new() { Width = GridLength.Auto } }, Children = { mark } };
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { name, Muted(under ?? Under(a)) } };
        Grid.SetColumn(words, 1);
        g.Children.Add(words);
        if (right is not null) { Grid.SetColumn(right, 2); g.Children.Add(right); }
        return g;
    }

    public static string Name(Asset a) => $"{a.Symbol} on {a.NetworkName}";

    /// <summary>One coin with its balance, to press on.</summary>
    public static Button Row(Asset a, Action press, bool tag)
    {
        var w = S.Current!;
        var value = new TextBlock { Text = S.Balance(w, a), FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };
        value.Typography.NumeralAlignment = FontNumeralAlignment.Tabular;
        var state = Muted(w.NetProblems.ContainsKey(a.NetId) ? "Not connected" : a.IsGem && w.Maturing > 0 ? $"{S.Show(w.Maturing)} maturing" : a.IsBitcoin && w.BtcPending > 0 ? $"{S.Bitcoin(w.BtcPending)} on the way" : a.IsGem ? (Session.Net.Practice ? "Practice coin" : Session.Net.Chain == "test" ? "Test coin" : "") : a.TestName.Length > 0 ? "Test coin" : S.Worth(w, a));
        state.HorizontalAlignment = HorizontalAlignment.Right;
        var b = new Button { Style = (Style)Application.Current.FindResource("CoinRow"), Content = Line(a, new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 4, 0), Children = { value, state } }, tag) };
        if (w.NetProblems.TryGetValue(a.NetId, out var why)) b.ToolTip = why;
        AutomationProperties.SetName(b, Name(a));
        AutomationProperties.SetHelpText(b, value.Text);
        b.Click += (_, _) => press();
        return b;
    }

    /// <summary>The coins that the person wants to see.</summary>
    public static IEnumerable<Asset> Shown(OpenWallet w) => EvmService.AssetsOf(w.Info).Where(a => EvmService.IsShown(w, a));

    /// <summary>What would look different in a list of coins. Lists are only made again when this changes.</summary>
    public static string Print(OpenWallet w) => string.Join("\n", Shown(w).Select(a => $"{a.Id}|{S.Balance(w, a)}|{S.Worth(w, a)}|{w.NetProblems.ContainsKey(a.NetId)}")) + $"|{w.Maturing}|{w.BtcPending}|" + w.Info.Id;

    /// <summary>The field on Send and Receive that shows the coin and opens the list.</summary>
    public static void Field(Button b, string page)
    {
        var a = S.Coin;
        var down = new System.Windows.Shapes.Path { Style = (Style)Application.Current.FindResource("Icon"), Data = (Geometry)Application.Current.FindResource("IconDown") };
        b.Content = Line(a, down, false, $"{a.NetworkName}{(a.NetworkName.Contains("Chain") ? "" : " network")}", "Card");
        ((TextBlock)((StackPanel)((StackPanel)((Grid)b.Content).Children[1]).Children[0]).Children[0]).Text = $"{a.Name} ({a.Symbol})";
        AutomationProperties.SetName(b, "Coin and network");
        AutomationProperties.SetHelpText(b, Name(a));
        b.Click += (_, _) => Choose(page);
    }

    private static void Choose(string page)
    {
        var rows = new StackPanel();
        foreach (var a in Shown(S.Current!)) rows.Children.Add(Row(a, () => { S.CoinId = a.Id; App.Shell.Go(page); }, false));
        App.Shell.ShowList("Choose a coin", new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, MaxHeight = 400, Margin = new Thickness(0, 0, -12, 0), Padding = new Thickness(0, 0, 12, 0), Content = rows });
    }
}
