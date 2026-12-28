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
