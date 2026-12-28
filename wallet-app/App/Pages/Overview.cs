// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace Bitgem.Wallet.App.Pages;

public partial class ActivityPage : UserControl, IRefresh
{
    private string _coin = "", _chips = "";
    public ActivityPage() => InitializeComponent();
    private void Filter(object sender, TextChangedEventArgs e) => Refresh();

    public void Refresh()
    {
        if (App.Session.Current is not { } w) return;
        // A button for every coin that has activity.
        var used = EvmService.AssetsOf(w.Info).Where(a => a.IsGem ? w.Activity.Count > 0 : a.IsBitcoin ? w.Info.Btc.Txs.Count > 0 : w.Info.Evm.Any(e => e.Coin == a.Id)).ToList();
        if (used.All(a => a.Id != _coin)) _coin = "";
        var chips = string.Join(",", used.Select(a => a.Id)) + _coin;
        if (chips != _chips)
        {
            _chips = chips;
            Chips.Children.Clear();
            Chips.Visibility = used.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            void Chip(string id, string text)
            {
                var b = new Button { Style = (Style)FindResource("Chip"), Content = text, Tag = id == _coin ? "on" : null };
                b.Click += (_, _) => { _coin = id; Refresh(); };
                Chips.Children.Add(b);
            }
            Chip("", "All");
            foreach (var a in used) Chip(a.Id, used.Count(o => o.Symbol == a.Symbol) > 1 ? $"{a.Symbol} on {a.NetworkName}" : a.Symbol);
        }
        var rows = ActivityRow.From(w, App.Session, int.MaxValue, Search.Text.Trim(), _coin);
        ActivityRow.Show(Rows, rows);
        Empty.Text = rows.Count > 0 ? "" : used.Count == 0 ? "Nothing here yet." : "Nothing matches this search.";
    }
}

public partial class WalletsPage : UserControl, IRefresh
{
    private string _shown = "";
    public WalletsPage() => InitializeComponent();
    private void Restore(object sender, RoutedEventArgs e) => App.Shell.Go("Restore");

    private static string LastUse(OpenWallet w)
    {
        if (w.Problem is not null) return w.Problem;
        if (w.Searching) return w.Info.Restored ? "Looking for your coins..." : "Loading...";
        var last = new[] { w.Activity.Count > 0 ? w.Activity[0].Time : (DateTimeOffset?)null, w.Info.Evm.Count > 0 ? w.Info.Evm.Max(e => e.Time).ToLocalTime() : null, w.Info.Btc.Txs.Count > 0 ? w.Info.Btc.Txs.Max(t => t.Time).ToLocalTime() : null }.Max();
        var key = w.Info.KeyNetwork switch { AddressKind.Bitcoin => "Bitcoin", AddressKind.Tron => "Tron", AddressKind.Solana => "Solana", _ => "Ethereum" };
        return (w.Info.HasGem ? "" : $"{key} key · ") + (last is null ? "Not used yet" : $"Used {ActivityRow.Day(last.Value).Replace("Yesterday", "yesterday")}");
    }

    public void Refresh()
    {
        var s = App.Session;
        if (s.Service is null) return;
        // Make the tiles again only when something changed, so that the keyboard focus stays where it is.
        var now = string.Join("\n", s.Service.Wallets.Select(w => $"{w.Info.Name}|{w.Info.Color}|{s.Balance(w)}|{LastUse(w)}")) + ".";
        if (now == _shown) return;
        _shown = now;
        Tiles.Children.Clear();
        foreach (var w in s.Service.Wallets)
        {
            var last = new TextBlock { Text = LastUse(w), FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis };
            last.SetResourceReference(TextBlock.ForegroundProperty, "Mute");
            var text = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Children =
                {
                    new TextBlock { Text = w.Info.Name, FontSize = 16, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = s.Balance(w), FontSize = 20, TextTrimming = TextTrimming.CharacterEllipsis },
                    last,
                },
            };
            var gem = new Gem { Color = w.Info.Color, Width = 64, Height = 72, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            var tile = new Button { Style = (Style)FindResource("Tile"), Content = new Grid { Children = { gem, text } } };
            AutomationProperties.SetName(tile, w.Info.Name);
            tile.Click += (_, _) => { s.Select(w); App.Shell.Go("Home"); };
            Tiles.Children.Add(tile);
        }
        var hint = new TextBlock { Text = "One set of words for every network", FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Center };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Mute");
        var icon = MainWindow.IconText("Plus", "", 0);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        var title = new TextBlock { Text = "New wallet", FontSize = 16, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 6) };
        var add = new Button { Style = (Style)FindResource("Tile"), Background = Brushes.Transparent, Content = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { icon, title, hint } } };
        AutomationProperties.SetName(add, "New wallet");
        add.Click += (_, _) => App.Shell.Go("New");
        Tiles.Children.Add(add);
    }
}
