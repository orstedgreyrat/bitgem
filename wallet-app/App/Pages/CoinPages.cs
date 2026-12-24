// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Bitgem.Wallet.App.Pages;

/// <summary>One coin: its balance, its fees and its activity.</summary>
public partial class CoinPage : UserControl, IRefresh
{
    private readonly Asset _coin = App.Session.Coin;
    private readonly string _under;

    public CoinPage()
    {
        InitializeComponent();
        MainWindow.Label(Back, "Back", "All coins", 4);
        MainWindow.Label(Send, "Send", "Send");
        MainWindow.Label(Receive, "Receive", "Receive");
        (Mark.Symbol, Mark.Badge) = (CoinMark.SymbolOf(_coin), CoinMark.BadgeOf(_coin));
        _under = Under.Text = _coin.IsGem ? "Bitgem · checked by your own node" : _coin.IsToken || _coin.Name != _coin.NetworkName ? $"{_coin.Name} on {_coin.NetworkName}" : $"{_coin.NetworkName} network";
        SignedWith.Text = _coin.IsGem ? "ML-DSA, quantum-resistant" : "Not quantum-resistant";
        if (_coin.Net is { } n)
        {
            NoteText.Text = (n.TestName.Length > 0 ? $"This is the test network {n.TestName}. Its coins have no value." : $"These are real coins on {n.Name}. Try the first payment with a very small amount.") + (_coin.IsToken ? $" Fees are paid in {n.Symbol}." : "");
            (FirstName.Text, First.Text) = ("Fee is paid in", $"{n.Symbol} on {n.Name}");
        }
        else if (_coin.IsBitcoin)
        {
            NoteText.Text = _coin.TestName.Length > 0 ? $"This is the test network {_coin.TestName}. Its coins have no value." : "These are real coins on Bitcoin. Try the first payment with a very small amount.";
            FirstName.Text = "On the way";
        }
        else
        {
            NoteText.Text = "This is the practice network. Its coins have no value and stay on this computer.";
            FirstName.Text = "Available now";
        }
    }

    public void Refresh()
    {
        var s = App.Session;
        MainWindow.ShowRefresh(RefreshButton);
        if (s.Current is not { } w) return;
        Value.Text = s.Settings.HideBalances ? "••••••" : _coin.IsGem ? Amount.Format(w.Total) : w.Coins.TryGetValue(_coin.Id, out var v) ? Units.Short(v, _coin.Decimals) : "-";
        Value.ToolTip = s.Settings.HideBalances || _coin.IsGem || !w.Coins.TryGetValue(_coin.Id, out v) ? null : $"{Units.Format(v, _coin.Decimals)} {_coin.Symbol}";
        Symbol.Text = _coin.Symbol;
        Under.Text = s.Worth(w, _coin) is { Length: > 0 } worth ? $"{worth} · {_under}" : _under;
        if (_coin.IsGem) (First.Text, First.ToolTip) = (s.Show(w.Available), w.Maturing > 0 ? $"{s.Show(w.Maturing)} from mining can be sent after 100 more blocks" : null);
        if (_coin.IsBitcoin) First.Text = s.Bitcoin(w.BtcPending);
        var problem = _coin.IsGem ? s.NodeProblem ?? w.Problem : w.NetProblems.GetValueOrDefault(_coin.NetId);
        State.Text = problem is null ? _coin.IsGem ? s.NodeReady ? "Connected" : "Starting..." : w.Online.Contains(_coin.NetId) ? "Connected" : "Connecting..." : "Not connected";
        State.ToolTip = problem;
        var rows = ActivityRow.From(w, s, int.MaxValue, "", _coin.Id);
        ActivityRow.Show(Rows, rows);
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToHome(object sender, RoutedEventArgs e) => App.Shell.Go("Home");
    private void ToSend(object sender, RoutedEventArgs e) => App.Shell.Go("Send");
    private void ToReceive(object sender, RoutedEventArgs e) => App.Shell.Go("Receive");
    private void RefreshNow(object sender, RoutedEventArgs e) => _ = App.Session.RefreshAllAsync();
}

/// <summary>Which coins the Home page shows, and tokens that the app does not know.</summary>
public partial class ManagePage : UserControl
{
    private readonly OpenWallet _wallet = App.Session.Current!;

    public ManagePage()
    {
        InitializeComponent();
        MainWindow.Label(Back, "Back", "All coins", 4);
        foreach (var n in AllNetworks.All.Where(n => n is not SolNetwork && _wallet.Info.Has(n))) Net.Items.Add(new ComboBoxItem { Content = n.Name, Tag = n, IsSelected = Net.Items.Count == 0 });
        if (Net.Items.Count == 0) Other.Visibility = Visibility.Collapsed;
        List();
    }

    private void Filter(object sender, TextChangedEventArgs e) { if (IsInitialized) List(); }

    private void List()
    {
        Rows.Children.Clear();
        var find = Search.Text.Trim();
        foreach (var a in EvmService.AssetsOf(_wallet.Info).Where(a => $"{a.Name} {a.Symbol} {a.NetworkName}".Contains(find, StringComparison.OrdinalIgnoreCase)))
        {
            FrameworkElement right;
            if (a.IsGem) right = Coins.Muted("Always shown");
            else
            {
                var t = new Switch { IsChecked = EvmService.IsShown(_wallet, a) };
                AutomationProperties.SetName(t, $"Show {Coins.Name(a)}");
                t.Flipped += () => App.Session.Evm!.Show(_wallet, a.Id, t.IsChecked == true);
                right = t;
            }
            right.VerticalAlignment = VerticalAlignment.Center;
            var row = new Border { Height = 56, BorderThickness = new Thickness(0, 0, 0, 1), Child = Coins.Line(a, right, false, $"{a.Symbol} on {a.NetworkName}{(a.Custom ? " · added by you" : "")}") };
            row.SetResourceReference(Border.BorderBrushProperty, "Line");
            Rows.Children.Add(row);
        }
        None.Visibility = Rows.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Find(object sender, RoutedEventArgs e)
    {
        Error.Text = "";
        FindButton.IsEnabled = false;
        try
        {
            var (s, evm) = (App.Session, App.Session.Evm!);
            var net = (CoinNetwork)((ComboBoxItem)Net.SelectedItem).Tag;
            var t = await s.For(net)!.FindTokenAsync(net, Contract.Text);
            if (s.Evm != evm) return; // locked meanwhile
            var known = Asset.BuiltIn.FirstOrDefault(a => a.Symbol.Equals(t.Symbol, StringComparison.OrdinalIgnoreCase));
            var same = known is not null && Asset.BuiltIn.Any(a => a.Id == Asset.TokenId(t.Net, t.Contract));
            var text = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"{t.Name} ({t.Symbol}) on {net.Name}" };
            var contract = new TextBox { Style = (Style)FindResource("Copyable"), Text = t.Contract, FontSize = 13, Margin = new Thickness(0, 6, 0, 0) };
            var hint = new TextBlock { Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 12, 0, 0), Text = known is not null && !same ? $"Careful: this is not the {known.Symbol} that this app knows. It only uses the same name." : "Adding a token only shows its balance. It says nothing about its value." };
            if (known is not null && !same) hint.SetResourceReference(TextBlock.ForegroundProperty, "Bad");
            App.Shell.ShowDialog($"Add {t.Symbol}?", new StackPanel { Children = { text, contract, hint } }, $"Add {t.Symbol}", () =>
            {
                evm.AddToken(_wallet, t);
                Contract.Clear();
                List();
                _ = s.RefreshCoinsAsync(true);
                return Task.FromResult(true);
            });
        }
        catch (Exception x) when (x is WalletException or RpcException or HttpRequestException or IOException) { Error.Text = x.Message; }
        finally { FindButton.IsEnabled = true; }
    }

    private void ToHome(object sender, RoutedEventArgs e) => App.Shell.Go("Home");
}

/// <summary>Where the app asks about each network.</summary>
public partial class ServersPage : UserControl, IRefresh
{
    private readonly Dictionary<string, TextBlock> _states = [];
    private static Session S => App.Session;

    public ServersPage()
    {
        InitializeComponent();
        MainWindow.Label(Back, "Back", "Settings", 4);
        Add(Asset.Gem, "gem", "Bitgem", "Your own node on this computer", null);
        Server(Asset.Bitcoin, S.Btc!.Standard, url => S.Btc!.CheckServerAsync(url));
        foreach (var n in AllNetworks.All) Server(Asset.BuiltIn.First(a => a.Id == n.Id), S.For(n)!.Standard(n), url => S.For(n)!.CheckServerAsync(n, url));
    }

    private void Server(Asset a, string standard, Func<string, Task> check)
    {
        var own = S.Settings.Servers.GetValueOrDefault(a.NetId);
        Add(a, a.NetId, a.NetworkName, $"{(own is null ? "Public server" : "Your server")} · {new Uri(own ?? standard).Host}", () => Change(a.NetId, a.NetworkName, standard, check));
    }

    private void Add(Asset a, string id, string name, string where, Action? change)
    {
        var state = Coins.Muted("");
        state.VerticalAlignment = VerticalAlignment.Center;
        _states[id] = state;
        var right = new StackPanel { Orientation = Orientation.Horizontal, Children = { state } };
        if (change is not null)
        {
            var b = new Button { Content = "Change", Height = 34, Margin = new Thickness(14, 0, 0, 0) };
            AutomationProperties.SetName(b, $"Change server of {name}");
            b.Click += (_, _) => change();
            right.Children.Add(b);
        }
        // The mark of the network, not of the coin that pays its fees.
        var line = Coins.Line(a with { Name = name }, right, false, where);
        if (id == "base") { var m = (CoinMark)line.Children[0]; (m.Symbol, m.Badge) = ("BASE", ""); }
        var row = new Border { Height = 58, BorderThickness = new Thickness(0, 0, 0, 1), Child = line };
        row.SetResourceReference(Border.BorderBrushProperty, "Line");
        Rows.Children.Add(row);
    }

    public void Refresh()
    {
        foreach (var (id, t) in _states)
        {
            var problem = id == "gem" ? S.NodeProblem : S.Current?.NetProblems.GetValueOrDefault(id);
            var on = id == "gem" ? S.Service?.Status is not null && S.NodeReady : S.Current?.Online.Contains(id) == true;
            t.Text = problem is not null ? "Not connected" : on ? id == "gem" ? $"Block {S.Service!.Status!.Blocks:N0}" : "Connected" : "Connecting...";
            t.ToolTip = problem;
            t.SetResourceReference(TextBlock.ForegroundProperty, problem is null ? "Mute" : "Bad");
        }
    }

    private static void Change(string id, string name, string standard, Func<string, Task> check)
    {
        var box = new TextBox { Text = S.Settings.Servers.GetValueOrDefault(id) ?? "", Tag = standard, MaxLength = 300 };
        AutomationProperties.SetName(box, "Server address");
        var hint = new TextBlock { Style = (Style)Application.Current.FindResource("Hint"), Text = "Leave it empty to use the standard one. A server sees your address and can show wrong balances, but it can never take coins. Use one that you trust." };
        App.Shell.ShowDialog($"Server for {name}", new StackPanel { Children = { box, hint } }, "Save", async () =>
        {
            var url = box.Text.Trim();
            if (url.Length > 0)
            {
                try { await check(url); }
                catch (Exception x) when (x is RpcException or HttpRequestException) { throw new WalletException($"This server does not work. {x.Message}"); }
                S.Settings.Servers[id] = url;
            }
            else S.Settings.Servers.Remove(id);
            S.SaveSettings();
            _ = id == BtcNetwork.Id ? S.RefreshBitcoinAsync(true) : S.RefreshCoinsAsync(true);
            App.Shell.Go("Servers");
            return false;
        });
        box.Focus();
    }

    private void ToSettings(object sender, RoutedEventArgs e) => App.Shell.Go("Settings");
}
