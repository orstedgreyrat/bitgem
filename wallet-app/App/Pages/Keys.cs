// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace Bitgem.Wallet.App.Pages;

/// <summary>The addresses of a wallet, with the private key of each one. Only opened after the app password.</summary>
public partial class KeysPage : UserControl
{
    private sealed record Row(string Address, string Coins);
    private readonly OpenWallet _wallet = App.Session.Current!;

    public KeysPage()
    {
        InitializeComponent();
        Heading.Text = $"Private keys of {_wallet.Info.Name}";
        Warning.Text = _wallet.Info.SingleKey
            ? "This key is the whole wallet. Anyone who has it can take the coins."
            : $"One key opens one address only, and your change goes to other addresses. To back up the whole wallet, write down its {_wallet.Info.WordCount} words instead.";
        Loaded += async (_, _) =>
        {
            // The keys of the other networks do not need the node.
            List<Row> rows = [.. AllNetworks.All.Where(_wallet.Info.Has).GroupBy(n => n.Kind).Select(g => new Row(_wallet.AddressOn(g.Key), string.Join(", ", g.Select(n => n.Name))))];
            var hide = App.Session.Settings.HideBalances;
            if (_wallet.Info.HasBtc) rows.AddRange(BitcoinService.AddressesOf(_wallet).Select(a => new Row(a.Address, "Bitcoin · " + (a.Value > 0 ? App.Session.Bitcoin(a.Value) : a.Used ? "Empty" : "Not used yet"))));
            Rows.ItemsSource = rows;
            if (!_wallet.Info.HasGem) return;
            try
            {
                Rows.ItemsSource = rows.Concat((await App.Session.Service!.AddressesAsync(_wallet)).Select(a => new Row(a.Address, (_wallet.Info.SingleKey ? "" : "Bitgem · ") + (a.Value > 0 ? hide ? "••••••" : Amount.Format(a.Value) + " GEM" : a.Used ? "Empty" : "Not used yet")))).ToList();
            }
            catch (Exception x) when (x is RpcException or HttpRequestException or IOException) { Error.Text = x.Message; }
        };
    }

    private void Back(object sender, RoutedEventArgs e) => App.Shell.Go("Settings");

    private void ShowKey(object sender, RoutedEventArgs e)
    {
        if (App.Session.Service is not { } service || ((FrameworkElement)sender).DataContext is not Row row) return;
        var kind = AllNetworks.All.Where(_wallet.Info.Has).FirstOrDefault(n => _wallet.AddressOn(n.Kind) == row.Address)?.Kind;
        var key = kind is not null ? service.AccountKeyOf(_wallet, kind) : _wallet.BtcOwn.ContainsKey(row.Address) ? App.Session.Btc!.PrivateKeyOf(_wallet, row.Address) : service.PrivateKeyOf(_wallet, row.Address);
        TextBlock Label(string t, double top) => new() { Text = t, Style = (Style)FindResource("Label"), Margin = new Thickness(0, top, 0, 4) };
        TextBox Text(string t)
        {
            var b = new TextBox { Style = (Style)FindResource("Copyable"), Text = t, FontSize = 13 };
            return b;
        }
        var hint = new TextBlock { Text = "Never send this key to anyone. Nobody who helps you needs it.", Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 14, 0, 0) };
        var secret = Text(key);
        System.Windows.Automation.AutomationProperties.SetName(secret, "Private key");
        App.Shell.ShowDialog("Private key", new StackPanel { Children = { Label("Address", 0), Text(row.Address), Label("Private key", 14), secret, hint } }, "Copy key", async () =>
        {
            Copy(key);
            hint.Text = "Copied. It is removed from the clipboard after one minute.";
            await Task.CompletedTask;
            return false;
        }, "Close");
    }

    /// <summary>Copy without leaving the key in the clipboard history or sending it to other devices.</summary>
    private static void Copy(string key)
    {
        var data = new DataObject();
        data.SetText(key);
        foreach (var name in new[] { "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" }) data.SetData(name, new MemoryStream(new byte[4]));
        try { Clipboard.SetDataObject(data, false); }
        catch (COMException) { throw new WalletException("Another program is using the clipboard. Try again."); }
        _ = ClearLaterAsync(data);
    }

    private static async Task ClearLaterAsync(DataObject data)
    {
        await Task.Delay(TimeSpan.FromMinutes(1));
        try { if (Clipboard.IsCurrent(data)) Clipboard.Clear(); }
        catch (COMException) { }
    }
}
