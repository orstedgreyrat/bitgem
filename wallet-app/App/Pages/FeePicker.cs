// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Bitgem.Wallet.App.Pages;

/// <summary>What differs between the fees of Bitcoin and of Bitgem: the unit, the coin and the times of its blocks.</summary>
public sealed record FeeKind(string Unit, string Symbol, Asset Coin, double Min, double Max, string Slow, string Normal, string Fast, string Late)
{
    public static readonly FeeKind Btc = new("sat/vB", "BTC", Asset.Bitcoin, BitcoinService.MinRate, BitcoinService.MaxRate, "About 1 hour or more", "About 30 minutes", "Next block, ~10 min", "Maybe many hours");
    /// <summary>A Bitgem block comes every 5 minutes (mockup rancangan-fee-gem.html, approved 23 Dec 2026).</summary>
    public static readonly FeeKind Gem = new("ors/vB", "GEM", Asset.Gem, WalletService.MinRate, WalletService.MaxRate, "About 30 minutes", "About 15 minutes", "Next block, ~5 min", "Maybe an hour or more");
}

/// <summary>
/// The choice of a fee: Slow, Normal, Fast and "Choose my own" (mockups rancangan-fee.html, approved 22 Dec 2026, and rancangan-fee-gem.html, 23 Dec 2026).
/// For a speed up only Normal and Fast, never lower than <see cref="Floor"/>.
/// </summary>
public sealed class FeePicker : StackPanel
{
    private readonly FeeKind _kind;
    private readonly StackPanel _ownLink;
    private readonly TextBlock _quiet = new() { Text = "The network is quiet now: blocks have room, so even Slow should be in the next block.", TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Margin = new Thickness(0, 9, 0, 0), Visibility = Visibility.Collapsed };
    private readonly (string Name, Button Card, TextBlock Rate)[] _cards;
    private readonly Button _own;
    private readonly TextBox _box = new() { Width = 84, Height = 34, Padding = new Thickness(10, 0, 6, 0), MaxLength = 6, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock _ownHint = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Margin = new Thickness(10, 0, 0, 0) };
    private readonly StackPanel _ownLine = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 9, 0, 0) };
    private BtcRates? _rates;
    private string _chosen = "Normal";
    private double _size;

    /// <summary>The person chose something else.</summary>
    public event Action? Changed;
    /// <summary>The lowest fee that may be chosen: a speed up must pay more than before.</summary>
    public double Floor { get; init; }

    public FeePicker(FeeKind kind, bool speedUp = false)
    {
        _kind = kind;
        Floor = kind.Min;
        string[] names = speedUp ? ["Normal", "Fast"] : ["Slow", "Normal", "Fast"];
        if (speedUp) _chosen = "Fast";
        var grid = new UniformGrid { Columns = names.Length, Rows = 1 };
        _cards = [.. names.Select((n, i) =>
        {
            var rate = new TextBlock { FontSize = 12.5, Text = "...", TextWrapping = TextWrapping.Wrap };
            var time = new TextBlock { FontSize = 12.5, Text = Time(n), TextWrapping = TextWrapping.Wrap };
            time.SetResourceReference(TextBlock.ForegroundProperty, "Mute");
            var card = new Button { Style = (Style)Application.Current.FindResource("FeeCard"), Margin = new Thickness(i == 0 ? 0 : 5, 0, i == names.Length - 1 ? 0 : 5, 0),
                Content = new StackPanel { Children = { new TextBlock { Text = n, FontWeight = FontWeights.SemiBold, FontSize = 14.5 }, time, rate } } };
            AutomationProperties.SetName(card, $"{n} fee");
            card.Click += (_, _) => Choose(n);
            grid.Children.Add(card);
            return (n, card, rate);
        })];
        Children.Add(grid);
        _quiet.SetResourceReference(TextBlock.ForegroundProperty, "In");
        Children.Add(_quiet);
        _own = new Button { Content = "Choose my own", Style = (Style)Application.Current.FindResource("Link"), Padding = new Thickness(0), Height = 24, HorizontalAlignment = HorizontalAlignment.Left };
        _own.Click += (_, _) => { Choose("Own"); _box.Focus(); };
        var ownName = new TextBlock { Text = "My own", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        ownName.SetResourceReference(TextBlock.ForegroundProperty, "In");
        AutomationProperties.SetName(_box, $"Fee in {kind.Unit}");
        _box.TextChanged += (_, _) => { if (_chosen == "Own") { ShowOwn(); Changed?.Invoke(); } };
        var unit = new TextBlock { Text = kind.Unit, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), FontSize = 12.5 };
        _ownHint.SetResourceReference(TextBlock.ForegroundProperty, "Mute");
        _ownLine.Children.Add(ownName);
        _ownLine.Children.Add(_box);
        _ownLine.Children.Add(unit);
        _ownLine.Children.Add(_ownHint);
        var under = new TextBlock { Text = $"— the network takes at least {kind.Min:0.#} {kind.Unit}", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        under.SetResourceReference(TextBlock.ForegroundProperty, "Mute");
        _ownLink = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 9, 0, 0), Children = { _own, under } };
        Children.Add(_ownLink);
        Children.Add(_ownLine);
        Mark();
    }

    private string Time(string name) => name switch { "Slow" => _kind.Slow, "Normal" => _kind.Normal, _ => _kind.Fast };
    private static string Lower(string text) => char.ToLowerInvariant(text[0]) + text[1..];

    /// <summary>True once the fees are known.</summary>
    public bool Known => _rates is not null;

    /// <summary>The fee of a choice, never under the floor; a speed up pays more than before.</summary>
    private double RateOf(string name) => _rates is not { } r ? 0 : Math.Max(Floor, name switch { "Slow" => r.Slow, "Normal" => r.Normal, _ => r.Fast });

    /// <summary>The chosen fee in sat/vB or ors/vB, or null while none is known or the own one is not a number.</summary>
    public double? Rate => _chosen == "Own" ? double.TryParse(_box.Text.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var r) ? r : null : _rates is null ? null : RateOf(_chosen);

    /// <summary>Why there is no fee yet.</summary>
    public string Problem => _chosen == "Own" ? $"Type the fee in {_kind.Unit}, for example 2.5." : "The fees are still being asked.";

    /// <summary>About when a payment with the chosen fee gets into a block.</summary>
    public string Arrives => Rate is not { } r || _rates is not { } k || r < Floor || r > _kind.Max ? "-" : r >= RateOf("Fast") ? _kind.Fast : r >= RateOf("Normal") ? _kind.Normal : r >= k.Slow ? _kind.Slow : _kind.Late;

    /// <summary>The fees of now. Quiet: the node has too few payments to estimate, so the fees are fixed and every choice should be in the next block.</summary>
    public void Show(BtcRates rates, bool quiet = false)
    {
        _rates = rates;
        _quiet.Visibility = quiet && _cards.Length == 3 ? Visibility.Visible : Visibility.Collapsed;
        if (_box.Text.Length == 0) _box.Text = RateOf(_chosen == "Own" ? "Normal" : _chosen).ToString("0.#", CultureInfo.InvariantCulture);
        Texts();
        Changed?.Invoke();
    }

    /// <summary>The size of the payment in vbytes, so the cards can say what each fee costs.</summary>
    public void SizeIs(double vbytes) { _size = vbytes; Texts(); }

    private void Texts()
    {
        foreach (var (name, _, rate) in _cards) rate.Text = _rates is null ? "..." : $"{RateOf(name):0.#} {_kind.Unit}{Cost(RateOf(name))}";
        ShowOwn();
    }

    /// <summary>What a fee costs. Bitgem has no price yet, so its cards show the amount of GEM on a line of its own.</summary>
    private string Cost(double rate)
    {
        if (_size <= 0) return "";
        var paid = (long)Math.Ceiling(_size * rate);
        if (_kind.Coin.IsGem) return $"\n{Units.Format(paid, 8)} GEM";
        return App.Session.WorthOf(_kind.Coin, paid) is { Length: > 0 } worth ? $" · {worth}" : "";
    }

    private void ShowOwn()
    {
        if (Rate is not { } r || _chosen != "Own") { _ownHint.Text = ""; return; }
        var worth = _kind.Coin.IsGem ? "" : Cost(r);
        _ownHint.Text = r < Floor ? $"less than {Floor:0.#} {_kind.Unit} is not taken"
            : $"{(_size > 0 ? $"{Units.Format((long)Math.Ceiling(_size * r), 8)} {_kind.Symbol}{worth} — " : "")}{(_rates is null ? "" : r >= RateOf("Fast") ? "more than Fast, so the next block" : r >= RateOf("Normal") ? Lower(_kind.Normal) : r >= _rates.Slow ? Lower(_kind.Slow) : _kind.Coin.IsGem ? $"lower than Slow, {Lower(_kind.Late)}" : "lower than Slow, it may wait many hours")}";
    }

    private void Choose(string name)
    {
        _chosen = name;
        Mark();
        ShowOwn();
        Changed?.Invoke();
    }

    private void Mark()
    {
        foreach (var (name, card, _) in _cards) card.Tag = name == _chosen ? "on" : null;
        _ownLine.Visibility = _chosen == "Own" ? Visibility.Visible : Visibility.Collapsed;
        _ownLink.Visibility = _chosen == "Own" ? Visibility.Collapsed : Visibility.Visible;
    }
}
