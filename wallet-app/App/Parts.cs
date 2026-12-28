// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Bitgem.Wallet.App;

/// <summary>Choose the gem color of a wallet.</summary>
public sealed class ColorPicker : StackPanel
{
    public string Selected { get; private set; } = "";

    public ColorPicker()
    {
        Orientation = Orientation.Horizontal;
        foreach (var c in Gem.Colors.Keys)
        {
            var b = new Button { Width = 62, Height = 62, Padding = new Thickness(0), Margin = new Thickness(0, 0, 8, 0), Background = Brushes.Transparent, BorderThickness = new Thickness(2), Content = new Gem { Color = c, Width = 40, Height = 46 }, Tag = c };
            AutomationProperties.SetName(b, c);
            b.Click += (_, _) => Select(c);
            Children.Add(b);
        }
    }

    public void Select(string color)
    {
        Selected = color;
        foreach (Button b in Children)
        {
            if ((string)b.Tag == color) b.SetResourceReference(Control.BorderBrushProperty, "Brand");
            else b.BorderBrush = Brushes.Transparent;
        }
    }

    /// <summary>The first color that no wallet has yet.</summary>
    public void SelectFree() => Select(Gem.Colors.Keys.FirstOrDefault(c => App.Session.Vault!.Wallets.All(w => w.Color != c)) ?? "emerald");
}

/// <summary>A few options next to each other, each with a line of explanation. The first one is chosen at the start.</summary>
public sealed class ChoiceCards : UniformGrid
{
    public int Selected { get; private set; }
    public event Action? Changed;

    public ChoiceCards() => Rows = 1;

    public ChoiceCards Add(string title, string text)
    {
        var n = Children.Count;
        var small = new TextBlock { Text = text, FontSize = 12.5, FontWeight = FontWeights.Normal, TextWrapping = TextWrapping.Wrap };
        small.SetResourceReference(TextBlock.ForegroundProperty, "Mute");
        var b = new Button { Height = 64, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(0, 0, 8, 0), HorizontalContentAlignment = HorizontalAlignment.Left, Content = new StackPanel { Children = { new TextBlock { Text = title }, small } } };
        AutomationProperties.SetName(b, title);
        AutomationProperties.SetHelpText(b, text);
        b.Click += (_, _) => { if (Selected == n) return; Selected = n; Mark(); Changed?.Invoke(); };
        Children.Add(b);
        Mark();
        return this;
    }

    private void Mark()
    {
        for (int i = 0; i < Children.Count; i++)
        {
            var b = (Button)Children[i];
            b.BorderThickness = new Thickness(i == Selected ? 2 : 1);
            b.SetResourceReference(Control.BorderBrushProperty, i == Selected ? "Brand" : "Line");
            AutomationProperties.SetItemStatus(b, i == Selected ? "Chosen" : "");
        }
    }
}

/// <summary>Buttons next to each other with the mark of a network. One of them is chosen.</summary>
public sealed class NetworkChoice : StackPanel
{
    public string Selected { get; private set; } = "";
    public event Action? Changed;

    public NetworkChoice() => Orientation = Orientation.Horizontal;

    public NetworkChoice Add(string id, string name, string symbol)
    {
        var mark = new CoinMark { Symbol = symbol, Width = 22, Height = 22, Margin = new Thickness(0, 0, 8, 0) };
        var b = new Button { Tag = id, Height = 42, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(0, 0, 8, 0), Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { mark, new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center } } } };
        AutomationProperties.SetName(b, name);
        b.Click += (_, _) => { if (Selected == id) return; Selected = id; Mark(); Changed?.Invoke(); };
        if (Children.Count == 0) Selected = id;
        Children.Add(b);
        Mark();
        return this;
    }

    private void Mark()
    {
        foreach (Button b in Children)
        {
            var on = (string)b.Tag == Selected;
            // The thicker border goes inwards, so that nothing moves.
            (b.BorderThickness, b.Padding) = (new Thickness(on ? 2 : 1), new Thickness(on ? 11 : 12, 0, on ? 11 : 12, 0));
            b.SetResourceReference(Control.BorderBrushProperty, on ? "Brand" : "Line");
            AutomationProperties.SetItemStatus(b, on ? "Chosen" : "");
        }
    }
}

/// <summary>The recovery words with their numbers.</summary>
public sealed class WordGrid : UniformGrid
{
    public WordGrid() => Columns = 4;

    public void Show(string[] words)
    {
        Children.Clear();
        for (int i = 0; i < words.Length; i++)
        {
            var number = new TextBlock { Text = (i + 1).ToString(), Width = 18, FontSize = 12, TextAlignment = TextAlignment.Right, Margin = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            number.SetResourceReference(TextBlock.ForegroundProperty, "Mute");
            var word = new TextBlock { Text = words[i], FontSize = 15, VerticalAlignment = VerticalAlignment.Center };
            var box = new Border { Height = 40, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 8, 8), Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { number, word } } };
            box.SetResourceReference(Border.BackgroundProperty, "Card");
            box.SetResourceReference(Border.BorderBrushProperty, "Line");
            Children.Add(box);
        }
    }
}

/// <summary>One line in a list of activity.</summary>
/// <param name="Source">The payment itself (an <see cref="Activity"/>, <see cref="EvmEntry"/> or <see cref="BtcTx"/>), for its details window.</param>
public sealed record ActivityRow(string Title, string Detail, string Value, string State, bool Income, string Symbol, string Badge, string Tip, object Source)
{
    /// <summary>The newest first, of all networks together or of one coin.</summary>
    public static List<ActivityRow> From(OpenWallet w, Session s, int count, string search = "", string coin = "", IReadOnlyList<Activity>? gem = null)
    {
        var rows = new List<(DateTimeOffset Time, ActivityRow Row)>();
        var hide = s.Settings.HideBalances;
        if (coin is "" or "gem") foreach (var a in gem ?? w.Activity)
        {
            var note = w.Info.Notes.GetValueOrDefault(a.TxId) ?? "";
            var title = a.Kind switch
            {
                ActivityKind.Mined => "Mining reward",
                ActivityKind.Received => "Received",
                _ => a.OtherWallet is null ? "Sent" : $"Sent to {a.OtherWallet}",
            };
            var place = a.Kind switch
            {
                ActivityKind.Mined => $"Block {a.Block:N0}",
                ActivityKind.Sent => $"To {Brief(a.Address)}",
                _ => $"At {Brief(a.Address)}",
            };
            if (!Match(title, note, a.Address, a.TxId, place, "GEM", "Bitgem")) continue;
            var state = a.Failed ? "Not valid"
                : a.Maturing ? $"Ready in {Math.Max(1, Session.Net.Maturity + 1 - a.Confirmations)} blocks"
                : a.Confirmations == 0 ? "Waiting for a block"
                : a.Kind == ActivityKind.Mined ? "Confirmed"
                : a.Confirmations < Finality.Blocks(a.Value, s.Service?.Reward ?? 0, s.Settings.FinalTimes) ? $"{a.Confirmations} of {Finality.Blocks(a.Value, s.Service?.Reward ?? 0, s.Settings.FinalTimes)} confirmations"
                : "Confirmed";
            var value = hide ? "••••••" : $"{(a.Kind == ActivityKind.Sent ? "−" : "+")} {Amount.Format(a.Value)} GEM";
            var tip = $"{a.Time:d MMMM yyyy, HH:mm}\nAddress {a.Address}\nTransaction {a.TxId}" + (a.Fee > 0 && !hide ? $"\nNetwork fee {Amount.Format(a.Fee)} GEM" : "");
            rows.Add((a.Time, new(title, note.Length > 0 ? note : place, value, $"{Day(a.Time)} · {state}", a.Kind != ActivityKind.Sent && !a.Failed, "GEM", "", tip, a)));
        }
        var assets = EvmService.AssetsOf(w.Info).ToDictionary(a => a.Id);
        foreach (var e in w.Info.Evm)
        {
            if (coin.Length > 0 && e.Coin != coin || !assets.TryGetValue(e.Coin, out var a)) continue;
            var note = w.Info.Notes.GetValueOrDefault(e.Hash) ?? "";
            var other = e.To.Length == 0 ? null : s.Service?.Wallets.FirstOrDefault(o => o.AddressOn(a.Net!.Kind) == e.To)?.Info.Name;
            var (title, place) = e.Kind switch
            {
                EvmKind.Sent => (other is null ? "Sent" : $"Sent to {other}", $"To {Brief(e.To)}"),
                EvmKind.Received => ("Received", $"On {a.NetworkName}"),
                EvmKind.Found => ("Already there", $"On {a.NetworkName}, before this app"),
                _ => ("Sent with another app", $"On {a.NetworkName}, with the same key"),
            };
            if (!Match(title, note, e.To, e.Hash, place, a.Symbol, a.Name, a.NetworkName)) continue;
            var state = e.State switch { EvmState.Waiting => "Waiting for a block", EvmState.Failed => "Not completed", _ => "Confirmed" };
            var income = e.Kind is EvmKind.Received or EvmKind.Found;
            var time = e.Time.ToLocalTime();
            var value = hide ? "••••••" : $"{(income ? "+" : "−")} {Units.Short(e.Value, a.Decimals)} {a.Symbol}";
            var tip = $"{time:d MMMM yyyy, HH:mm}{(e.Hash.Length == 0 ? " (seen by this app)" : "")}" + (hide ? "" : $"\n{Units.Format(e.Value, a.Decimals)} {a.Symbol} on {a.NetworkName}") + (e.Hash.Length > 0 ? $"\nAddress {e.To}\nTransaction {e.Hash}" : "")
                + (e.Fee.IsZero || hide ? "" : $"\nNetwork fee {(e.State == EvmState.Waiting ? "at most " : "")}{Units.Format(e.Fee, a.Net!.Decimals)} {a.FeeSymbol}");
            rows.Add((time, new(title, note.Length > 0 ? note : place, value, $"{Day(time)} · {state}", income, CoinMark.SymbolOf(a), CoinMark.BadgeOf(a), tip, e)));
        }
        foreach (var t in w.Info.Btc.Txs)
        {
            if (!w.Info.HasBtc || coin.Length > 0 && coin != BtcNetwork.Id) break;
            var note = w.Info.Notes.GetValueOrDefault(t.Id) ?? "";
            var other = t.Outgoing && t.Other.Length > 0 ? s.Service?.Wallets.FirstOrDefault(o => o.BtcOwn.ContainsKey(t.Other))?.Info.Name : null;
            var title = t.Mined ? "Mining reward" : !t.Outgoing ? "Received" : other is null ? "Sent" : $"Sent to {other}";
            var place = t.Other.Length == 0 ? "On Bitcoin" : $"{(t.Outgoing ? "To" : "From")} {Brief(t.Other)}";
            if (!Match([title, note, t.Other, t.Id, place, "BTC", "Bitcoin", .. t.Out.Select(c => c.Address)])) continue;
            var deep = t.Height == 0 ? 0 : Math.Max(1, w.Info.Btc.Tip - t.Height + 1);
            var state = t.Failed ? "Not valid" : deep == 0 ? "Waiting for a block" : t.Mined && deep < 100 ? $"Ready in {100 - deep} blocks" : deep < 6 ? $"{deep} confirmation{(deep == 1 ? "" : "s")}" : "Confirmed";
            var time = t.Time.LocalDateTime;
            var value = hide ? "••••••" : $"{(t.Outgoing ? "−" : "+")} {Units.Short(t.Value, 8)} BTC";
            var tip = $"{time:d MMMM yyyy, HH:mm}" + (t.Other.Length > 0 ? $"\nAddress {t.Other}" : "") + $"\nTransaction {t.Id}" + (t.Outgoing && !hide ? $"\nNetwork fee {Units.Format(t.Fee, 8)} BTC" : "");
            rows.Add((time, new(title, note.Length > 0 ? note : place, value, $"{Day(time)} · {state}", !t.Outgoing && !t.Failed, "BTC", "", tip, t)));
        }
        return [.. rows.OrderByDescending(r => r.Time).Take(count).Select(r => r.Row)];

        bool Match(params string[] texts) => search.Length == 0 || texts.Any(t => t.Contains(search, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Replace the rows only when something changed, so that the list keeps its place.</summary>
    public static void Show(ListBox list, List<ActivityRow> rows)
    {
        if (list.Tag is null)
        {
            // A click or Enter on a line opens its details.
            list.Tag = "details";
            list.Cursor = System.Windows.Input.Cursors.Hand;
            list.PreviewMouseLeftButtonUp += (_, e) => { if (ItemsControl.ContainerFromElement(list, (DependencyObject)e.OriginalSource) is ListBoxItem { DataContext: ActivityRow r }) Pages.PaymentDetails.Open(r); };
            list.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter && list.SelectedItem is ActivityRow r) { e.Handled = true; Pages.PaymentDetails.Open(r); } };
        }
        if (list.ItemsSource is List<ActivityRow> old && old.SequenceEqual(rows)) return;
        list.ItemsSource = rows;
    }

    public static string Brief(string address) => address.Length < 24 ? address : $"{address[..12]}...{address[^6..]}";

    public static string Day(DateTimeOffset t) => t.Date == DateTime.Today ? t.ToString("HH:mm")
        : t.Date == DateTime.Today.AddDays(-1) ? "Yesterday"
        : t.Year == DateTime.Today.Year ? t.ToString("d MMMM") : t.ToString("d MMMM yyyy");
}
