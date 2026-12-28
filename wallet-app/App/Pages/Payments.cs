// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Bitgem.Wallet.App.Pages;

public partial class SendPage : UserControl, IRefresh
{
    private readonly DispatcherTimer _typing = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly Asset _coin = App.Session.Coin;
    /// <summary>One of the three, when the payment is ready.</summary>
    private Payment? _gem;
    private CoinPayment? _other;
    private BtcPayment? _btc;
    private bool _max, _setting;
    private int _round;
    /// <summary>Bitcoin and Bitgem: the choice of fee.</summary>
    private readonly FeePicker? _fees;

    public SendPage()
    {
        InitializeComponent();
        _typing.Tick += async (_, _) => { _typing.Stop(); await PlanAsync(); Planned(); };
        Unloaded += (_, _) => _typing.Stop();
        Heading.Text = $"Send {_coin.Symbol}";
        Coins.Field(Pick, "Send");
        Unit.Text = _coin.Symbol;
        AutomationProperties.SetName(Value, $"Amount in {_coin.Symbol}");
        NetName.Text = _coin.NetworkName;
        FeeName.Text = _coin.Net is null ? "Network fee" : "Fee, at most";
        TotalRow.Visibility = _coin.IsToken ? Visibility.Collapsed : Visibility.Visible;
        if (_coin.IsBitcoin || _coin.IsGem)
        {
            _fees = new FeePicker(_coin.IsGem ? FeeKind.Gem : FeeKind.Btc);
            _fees.Changed += Again;
            FeeHost.Content = _fees;
            FeeArea.Visibility = ArrivesRow.Visibility = Visibility.Visible;
            Loaded += async (_, _) =>
            {
                try
                {
                    if (_coin.IsBitcoin && App.Session.Btc is { } btc) _fees.Show(await btc.RatesAsync());
                    else if (_coin.IsGem && App.Session.NodeReady && App.Session.Service is { } service) { var (rates, quiet) = await service.RatesAsync(); _fees.Show(rates, quiet); }
                }
                catch (Exception x) when (x is WalletException or HttpRequestException or RpcException or IOException) { Error.Text = x.Message; }
            };
        }
        Clear();
        Ready();
    }

    partial void Ready();
    partial void Refreshed(OpenWallet w);
    partial void Cleared();
    partial void Planned();

    public void Refresh()
    {
        var s = App.Session;
        if (s.Current is not { } w) return;
        var account = Account;
        From.Text = !_coin.IsGem ? w.Info.Name : account?.Name ?? (s.AllAccounts ? "All accounts" : w.Info.Name);
        if (_coin.IsGem)
        {
            FromArea.Visibility = Visibility.Visible;
            Accounts.Field(FromPick, w, true);
        }
        ValueHint.Text = s.Settings.HideBalances ? "" : _coin.IsGem ? $"{Amount.Format(account?.Available ?? w.Together)} GEM available{(account is null ? "" : $" in {account.Name}")}" : w.Coins.TryGetValue(_coin.Id, out var v) ? $"{Units.Format(v, _coin.Decimals)} {_coin.Symbol} available" : "";
        FeeHint(_other?.Extra ?? "");
        Refreshed(w);
    }

    /// <summary>The account that pays, or null for all of them together.</summary>
    private Account? Account => _coin.IsGem && !App.Session.AllAccounts ? App.Session.FromAccount : null;

    private void ChooseFrom(object sender, RoutedEventArgs e)
    {
        if (App.Session.Current is { } w) Accounts.Choose(w, true, () => { if (_max) SetValue("All"); Refresh(); Again(); });
    }

    /// <summary>Which coin pays the fee of a token, and what is special about the fee of this payment.</summary>
    private void FeeHint(string extra)
    {
        var paid = _coin.IsToken && App.Session.Current is { } w ? $"The fee is paid in {_coin.FeeSymbol}. You have {App.Session.Balance(w, _coin.FeeCoin)}." : "";
        FeeNote.Text = $"{paid} {extra}".Trim();
        FeeNote.Visibility = FeeNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Clear()
    {
        _round++;
        (_gem, _other, _btc) = (null, null, null);
        FeeHint("");
        Ok.IsEnabled = false;
        SumValue.Text = SumFee.Text = SumTotal.Text = "-";
        CombineBox.Visibility = LeftRow.Visibility = Visibility.Collapsed;
        Arrives.Text = _fees?.Arrives ?? "-";
        Error.Text = "";
        Cleared();
    }

    private void Changed(object sender, TextChangedEventArgs e) { if (!_setting) Again(); }
    private void ValueChanged(object sender, TextChangedEventArgs e) { if (_setting) return; _max = false; Again(); }
    private void Max(object sender, RoutedEventArgs e) { _max = true; SetValue("All"); Again(); }
    private void Again() { Clear(); _typing.Stop(); _typing.Start(); }
    private void SetValue(string value) { _setting = true; Value.Text = value; _setting = false; }

    private async Task PlanAsync()
    {
        var round = _round;
        var s = App.Session;
        ToHint.Text = "";
        if (s.Current is not { } w || s.Service is not { } service || s.Btc is not { } btc || To.Text.Trim().Length == 0) return;
        try
        {
            var address = CheckAddress(w, service);
            if (!_max && Value.Text.Trim().Length == 0) return;
            if (_coin.IsGem)
            {
                long? value = _max ? null : Amount.Parse(Value.Text);
                if (!s.NodeReady) throw new WalletException("The Bitgem node is still starting. Try again in a moment.");
                if (!_fees!.Known) { var (rates, quiet) = await service.RatesAsync(); if (round != _round) return; _fees.Show(rates, quiet); return; } // the node was not ready when the page opened
                var rate = _fees.Rate ?? throw new WalletException(_fees.Problem);
                var account = Account;
                var plan = await service.PlanAsync(w, address, value, rate, from: account?.Address);
                if (round != _round) return; // typed something else meanwhile
                _gem = plan;
                ShowCombined(plan);
                _fees.SizeIs(Transaction.VirtualSize(plan.Inputs, plan.Outputs.Count));
                Arrives.Text = _fees.Arrives;
                if (_max) SetValue(Amount.Format(plan.Value).Replace(",", ""));
                (SumValue.Text, SumFee.Text, SumTotal.Text) = (Amount.Format(plan.Value), Amount.Format(plan.Fee), Amount.Format(plan.Total) + " GEM");
                if (account is not null && !s.Settings.HideBalances)
                {
                    LeftRow.Visibility = Visibility.Visible;
                    (LeftName.Text, Left.Text) = ($"Stays in {account.Name}", Amount.Short(Math.Max(0, account.Available - plan.Total)) + " GEM");
                }
            }
            else if (_coin.IsBitcoin)
            {
                long? value = _max ? null : (long)Units.Parse(Value.Text, _coin);
                var rate = _fees!.Rate ?? throw new WalletException(_fees.Problem);
                var plan = await btc.PlanAsync(w, address, value, rate);
                if (round != _round) return;
                _btc = plan;
                _fees.SizeIs(plan.Fee / rate);
                Arrives.Text = _fees.Arrives;
                if (_max) SetValue(Units.Format(plan.Value, 8).Replace(",", ""));
                (SumValue.Text, SumFee.Text, SumTotal.Text) = ($"{Units.Format(plan.Value, 8)} BTC", $"{Units.Format(plan.Fee, 8)} BTC", $"{Units.Format(plan.Value + plan.Fee, 8)} BTC");
            }
            else
            {
                System.Numerics.BigInteger? value = _max ? null : Units.Parse(Value.Text, _coin);
                var plan = await s.For(_coin.Net!)!.PlanAsync(w, _coin, address, value);
                if (round != _round) return;
                _other = plan;
                FeeHint(plan.Extra);
                if (_max) SetValue(Units.Format(plan.Value, _coin.Decimals).Replace(",", ""));
                SumValue.Text = $"{Units.Short(plan.Value, _coin.Decimals)} {_coin.Symbol}";
                SumFee.Text = $"{Units.Short(plan.MaxFee, _coin.Net!.Decimals, true)} {_coin.FeeSymbol}";
                SumTotal.Text = $"{Units.Short(plan.Value + plan.MaxFee, _coin.Net!.Decimals, true)} {_coin.Symbol}";
            }
            Ok.IsEnabled = true;
        }
        catch (Exception x) when (x is WalletException or RpcException or HttpRequestException or IOException)
        {
            if (round == _round) Error.Text = x.Message;
        }
    }

    /// <summary>Says under the field what kind of address it is, and whose.</summary>
    private string CheckAddress(OpenWallet w, WalletService service)
    {
        var text = To.Text.Trim();
        if (AddressKind.Of(text) is { } kind && kind != _coin.Kind)
            throw new WalletException($"This is {AddressKind.Name(kind)} address. {_coin.Symbol} on {_coin.NetworkName} cannot be sent there.");
        if (_coin.IsGem)
        {
            text = text.ToLowerInvariant();
            var closed = Bech32m.Read(text, Session.Net).Vault;
            Say(service.Wallets.FirstOrDefault(o => o.Watches(text)), closed ? "Bitgem vault address, checked and valid" : "Bitgem address, checked and valid");
            return text;
        }
        if (_coin.IsBitcoin)
        {
            text = BtcAddress.Parse(text, BitcoinService.Net).Address;
            Say(service.Wallets.FirstOrDefault(o => o.BtcOwn.ContainsKey(text)), "Bitcoin address, checked and valid");
            return text;
        }
        var hint = $"{_coin.NetworkName} address, checked and valid";
        if (_coin.Kind == AddressKind.Tron) text = TronAddress.Parse(text);
        else if (_coin.Kind == AddressKind.Solana) (text, hint) = (SolAddress.Parse(text), "Solana addresses have no check on typing mistakes. Compare it with care.");
        else
        {
            text = EvmAddress.Parse(text, out var hadCheck);
            if (!hadCheck) hint = "Written without capital letters, so typing mistakes cannot be found. Compare it with care.";
        }
        Say(service.Wallets.FirstOrDefault(o => o.AddressOn(_coin.Kind) == text), hint);
        return text;

        void Say(OpenWallet? own, string other) => ToHint.Text = own is null ? other : own == w ? w.NameOf(text) is { } name ? $"This is your account {name}" : "This is an address of the same wallet" : $"This is your wallet {own.Info.Name}";
    }

    /// <summary>How many of the wallet's addresses a payment takes coins from. More than one shows everyone that they have one owner (whitepaper section 11).</summary>
    private static int Combined(Payment p) => p.Inputs.Select(i => Convert.ToHexString(i.KeyHash)).Distinct().Count();

    private void ShowCombined(Payment p)
    {
        var n = Combined(p);
        CombineBox.Visibility = n > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (n <= 1) return;
        CombineText.Inlines.Clear();
        CombineText.Inlines.Add(new System.Windows.Documents.Run("This payment combines coins from "));
        CombineText.Inlines.Add(new System.Windows.Documents.Run($"{n} of your addresses") { FontWeight = FontWeights.SemiBold });
        CombineText.Inlines.Add(new System.Windows.Documents.Run(". Anyone who reads the chain can then see that they belong to one owner."));
    }

    private void Review(object sender, RoutedEventArgs e)
    {
        var s = App.Session;
        if (s.Current is not { } w || s.Service is not { } service || s.Btc is not { } btc) return;
        var (gem, other, coin) = (_gem, _other, _btc);
        if (gem is null && other is null && coin is null) return;
        var note = Note.Text;
        var ask = s.Settings.AskBeforeSending;
        var box = new PasswordBox();
        var body = new StackPanel { Children = { new TextBox { Style = (Style)FindResource("Copyable"), Text = gem?.Address ?? coin?.Address ?? other!.To, FontSize = 13 } } };
        // Who pays is fixed when the payment is made, whatever is chosen meanwhile.
        var payers = gem?.Inputs.Select(i => i.AddressOn(Session.Net)).Distinct().ToList() ?? [];
        s.OpenAccount = payers.Count == 1 ? payers[0] : null;
        if (payers.Count == 1) body.Children.Add(Line("From", $"{w.NameOf(payers[0]) ?? w.Info.Name} · {ActivityRow.Brief(payers[0])}", 14));
        else if (payers.Count > 1) body.Children.Add(Line("From", $"{payers.Count} of your accounts", 14));
        body.Children.Add(Line("Network", _coin.NetworkName, payers.Count > 0 ? 6 : 14));
        body.Children.Add(Line(FeeName.Text, gem is not null ? Amount.Format(gem.Fee) + " GEM" : SumFee.Text, 6));
        if (!_coin.IsToken) body.Children.Add(Line("Total with fee", SumTotal.Text, 6));
        if (ask)
        {
            body.Children.Add(new TextBlock { Text = "App password", Style = (Style)FindResource("Label"), Margin = new Thickness(0, 16, 0, 6) });
            body.Children.Add(box);
        }
        if (gem is not null && Combined(gem) is var n and > 1)
            body.Children.Add(new Border { Background = (Brush)FindResource("WarnBg"), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 12, 0, 0), Child = new TextBlock { Text = $"Combines {n} of your addresses: they will be seen as one owner.", Foreground = (Brush)FindResource("Warn"), TextWrapping = TextWrapping.Wrap } });
        body.Children.Add(new TextBlock { Text = "A sent payment cannot be taken back.", Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 12, 0, 0) });
        // The exact amount, without zeros at the end.
        var value = (gem is not null ? Amount.Format(gem.Value) : Units.Format(coin?.Value ?? other!.Value, _coin.Decimals)).TrimEnd('0').TrimEnd('.') + " " + _coin.Symbol;
        App.Shell.ShowDialog($"Send {value}?", body, value.Length > 12 ? "Send" : $"Send {value}", async () =>
        {
            if (ask) await MainWindow.CheckPasswordAsync(box.Password);
            try
            {
                if (gem is not null) await service.SendAsync(w, gem, note);
                else if (coin is not null) await btc.SendAsync(w, coin, note);
                else await s.For(_coin.Net!)!.SendAsync(w, other!, note);
            }
            catch (Exception x) when (x is RpcException or HttpRequestException or IOException) { throw new WalletException(x.Message); }
            if (gem is not null) _ = s.RefreshAsync(); else if (other is not null) _ = s.RefreshCoinsAsync(true);
            var wait = coin is not null ? "The first confirmation usually takes about 10 minutes." : gem is null ? "It is usually confirmed within a minute." : Session.Net.Practice ? "On the practice network the next block follows after a few seconds." : "The first confirmation usually takes about 5 minutes.";
            App.Shell.ShowDialog($"{value} sent", new TextBlock { Text = wait, TextWrapping = TextWrapping.Wrap },
                "Done", () => { App.Shell.Go("Coin"); return Task.FromResult(false); },
                "Send another", () => App.Shell.Go("Send"));
            return false;
        });
    }

    private static DockPanel Line(string name, string value, double top)
    {
        var n = new TextBlock { Text = name };
        n.SetResourceReference(TextBlock.ForegroundProperty, "Mute");
        return new DockPanel { Margin = new Thickness(0, top, 0, 0), Children = { n, new TextBlock { Text = value, TextAlignment = TextAlignment.Right } } };
    }
}

public partial class ReceivePage : UserControl, IRefresh
{
    private const string Everyday = "Each account has its own address and balance. The address keeps working and never changes. Others can see that payments to one address belong together, so make a new address for what should stay apart.";
    private readonly Asset _coin = App.Session.Coin;

    public ReceivePage()
    {
        InitializeComponent();
        MainWindow.Label(CopyButton, "Copy", "Copy address");
        Heading.Text = $"Receive {_coin.Symbol}";
        Coins.Field(Pick, "Receive");
        Qr.Symbol = CoinMark.SymbolOf(_coin);
        var key = App.Session.Current!.Info.SingleKey;
        if (_coin.Net is { } n)
        {
            Title.Text = $"Your {n.Name} address";
            NewAddress.Visibility = Visibility.Collapsed;
            WarningText.Text = $"Send only {_coin.Symbol} {(_coin.IsToken ? "over" : "on")} {n.Name} here. {(n.TestName.Length > 0 ? $"This is the test network {n.TestName}: do not send real coins." : "Coins sent over another network can be lost.")}";
            Advice.Text = (n.Kind == AddressKind.Evm ? "Ethereum, BNB Chain, Polygon and Base use this same address. It does not change" : $"All your coins on {n.Name} use this same address. It does not change") + ", so others can see that payments to it belong together."
                + (n.Kind == AddressKind.Tron ? " The first payment to a new address costs the sender about 1.1 TRX more." : "");
        }
        else
        {
            if (_coin.IsBitcoin) Title.Text = "Your new Bitcoin address";
            WarningText.Text = _coin.IsBitcoin ? $"Send only BTC on Bitcoin here. {(_coin.TestName.Length > 0 ? $"This is the test network {_coin.TestName}: do not send real coins." : "Coins sent over another network can be lost.")}" : "Only GEM can be sent to this address.";
            if (_coin.IsGem)
            {
                Title.Text = "Your Bitgem address";
                Advice.Text = Everyday;
            }
            if (!key) return;
            Title.Text = "Your address";
            NewAddress.Visibility = Visibility.Collapsed;
            Advice.Text = "This wallet has one private key, so it always uses this address. Others can see that payments to it belong together.";
        }
    }

    public void Refresh()
    {
        if (App.Session.Current is not { } w) return;
        if (_coin.IsGem && !w.Info.SingleKey)
        {
            OnArea.Visibility = Visibility.Visible;
            Accounts.Field(OnPick, w, false);
        }
        var address = _coin.IsGem ? App.Session.OnAccount?.Address ?? w.FirstAddress : _coin.IsBitcoin ? w.BtcReceiveAddress : w.AddressOn(_coin.Kind);
        if (Address.Text != address) Address.Text = Qr.Text = address;
        if (_coin.IsGem && w.VaultAddress.Length > 0)
        {
            var closed = App.Session.OnAccount?.Vault == true;
            Title.Text = closed ? "Your vault address" : "Your Bitgem address";
            Advice.Text = closed ? Accounts.AboutVault + " Older wallet programs cannot send to it yet." : Everyday;
        }
    }

    private async void Copy(object sender, RoutedEventArgs e)
    {
        Error.Text = "";
        try { Clipboard.SetDataObject(Address.Text, true); }
        catch (COMException) { Error.Text = "Another program is using the clipboard. Try again."; return; }
        MainWindow.Label(CopyButton, "Copy", "Address copied");
        await Task.Delay(1500);
        MainWindow.Label(CopyButton, "Copy", "Copy address");
    }

    private void ChooseOn(object sender, RoutedEventArgs e)
    {
        if (App.Session.Current is { } w) Accounts.Choose(w, false, Refresh);
    }

    private void Next(object sender, RoutedEventArgs e)
    {
        Error.Text = "";
        var s = App.Session;
        if (_coin.IsGem) { Accounts.New(Refresh); return; }
        try
        {
            s.Btc!.NextAddress(s.Current!);
            Refresh();
        }
        catch (WalletException x) { Error.Text = x.Message; }
    }
}
