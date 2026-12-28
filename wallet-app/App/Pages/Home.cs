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

public partial class HomePage : UserControl, IRefresh
{
    private bool _mining;
    private string _shown = "";

    public HomePage()
    {
        InitializeComponent();
        MainWindow.Label(Send, "Send", "Send");
        MainWindow.Label(Receive, "Receive", "Receive");
    }

    public void Refresh()
    {
        var s = App.Session;
        MainWindow.ShowRefresh(RefreshButton);
        if (s.Current is not { } w) return;
        Back.Color = w.Info.Color;
        var main = EvmService.AssetsOf(w.Info)[0];
        var all = main.IsGem ? Amount.Format(w.Total) : Units.Short(w.Coins.GetValueOrDefault(main.Id), main.Decimals);
        var point = all.IndexOf('.');
        (Whole.Text, Rest.Text) = s.Settings.HideBalances ? ("••••••", "") : (all[..point], $"{all[point..]} {main.Symbol}");
        PendingBox.Visibility = w.Pending > 0 ? Visibility.Visible : Visibility.Collapsed;
        MaturingBox.Visibility = w.Maturing > 0 ? Visibility.Visible : Visibility.Collapsed;
        Pending.Text = s.Show(w.Pending);
        Maturing.Text = s.Show(w.Maturing);
        // Mined coins belong to the balance, but not to what can be sent now.
        Title.Text = w.Maturing > 0 ? "Balance" : "Available";
        ReadyBox.Visibility = MaturingBox.Visibility;
        Ready.Text = s.Show(w.Available);
        var next = w.NextReady(Session.Net);
        MaturingTitle.Text = next == 0 ? "Maturing" : $"Maturing, next in {Wait(next)}";
        var practice = Session.Net.Practice;
        var problem = w.Info.HasGem ? s.NodeProblem ?? w.Problem : null;
        Notice.Visibility = practice && w.Info.HasGem || problem is not null ? Visibility.Visible : Visibility.Collapsed;
        NoticeText.Text = problem ?? (w.Info.HasGem && !w.Info.HasEvm ? "Practice network: these coins have no value and stay on this computer." : "GEM is still a practice coin without value. All other coins here are real.");
        Mine.Visibility = practice && problem is null && w.Info.HasGem ? Visibility.Visible : Visibility.Collapsed;
        Mine.IsEnabled = s.NodeReady && !_mining && !w.Searching;
        var print = Coins.Print(w) + Accounts.Print(w);
        if (print == _shown) return;
        _shown = print;
        Rows.Children.Clear();
        foreach (var a in Coins.Shown(w))
        {
            Rows.Children.Add(Coins.Row(a, () => { s.CoinId = a.Id; App.Shell.Go("Coin"); }, true));
            if (a.IsGem && w.Accounts.Count > 0) Rows.Children.Add(AccountRows(w));
        }
    }

    /// <summary>The accounts under Bitgem: which address has which balance.</summary>
    private static StackPanel AccountRows(OpenWallet w)
    {
        const int Most = 5;
        // Those with the most first when there is no room for all.
        var few = w.Accounts.Count <= Most ? w.Accounts : [.. w.Accounts.OrderByDescending(a => a.Total).Take(Most)];
        var box = new StackPanel { Margin = new Thickness(50, 0, 0, 4) };
        foreach (var a in few) box.Children.Add(Accounts.Row(a, () => Accounts.Open(a)));
        var links = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(-8, 2, 0, 0) };
        void Link(string text, Action press)
        {
            var b = new Button { Style = (Style)Application.Current.FindResource("Link"), Content = text, Margin = new Thickness(0, 0, 10, 0) };
            b.Click += (_, _) => press();
            links.Children.Add(b);
        }
        if (w.Accounts.Count > few.Count) Link($"All {w.Accounts.Count} addresses", () => Accounts.ShowAll(w));
        if (!w.Info.SingleKey) Link("New address", () => Accounts.New(() => App.Shell.Go("Receive")));
        if (links.Children.Count > 0) box.Children.Add(links);
        return box;
    }

    /// <summary>About how long some blocks take, at 5 minutes each.</summary>
    internal static string Wait(int blocks) => blocks < 12 ? $"about {blocks * 5} min" : $"about {Math.Round(blocks / 12.0)} h";

    private async void GetCoins(object sender, RoutedEventArgs e)
    {
        var s = App.Session;
        if (s.Current is not { } w || s.Service is not { } service) return;
        _mining = true;
        Mine.Content = "Mining blocks...";
        Mine.IsEnabled = false;
        try
        {
            // Mined coins can be used after 100 more blocks, so mine a few more than that.
            await service.MineAsync(103, w.FirstAddress);
            await s.RefreshAsync();
        }
        catch (Exception x) when (x is RpcException or HttpRequestException or IOException) { App.Shell.Tell("Could not mine", x.Message); }
        finally
        {
            _mining = false;
            Mine.Content = "Get practice coins";
            Refresh();
        }
    }

    private void ToSend(object sender, RoutedEventArgs e) => App.Shell.Go("Send");
    private void ToManage(object sender, RoutedEventArgs e) => App.Shell.Go("Manage");
    private void RefreshNow(object sender, RoutedEventArgs e) => _ = App.Session.RefreshAllAsync();
    private void ToReceive(object sender, RoutedEventArgs e) => App.Shell.Go("Receive");
}
