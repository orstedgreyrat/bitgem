// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Bitgem.Wallet;

namespace Bitgem.Wallet.App.Pages;

/// <summary>The window over the page that shows one payment in full, with a way to its page on an explorer (mockup rancangan-detail.html, approved 22 Dec 2026).</summary>
public static class PaymentDetails
{
    private static Session S => App.Session;

    private sealed record Facts(Asset Coin, string Title, BigInteger Value, int Decimals, bool Income, string State, DateTimeOffset Time, long Block,
        List<(string Label, string Text, bool Copy)> Lines, string NoteKey, string? Explorer, BtcTx? Slow = null, Activity? GemSlow = null);

    public static void Open(ActivityRow row)
    {
        if (S.Current is not { } w || Read(w, row) is not { } f) return;
        var hide = S.Settings.HideBalances;
        var body = new StackPanel();

        // Heading: the coin, what happened, the amount and its worth now.
        var head = new DockPanel();
        var mark = new CoinMark { Width = 44, Height = 44, Margin = new Thickness(0, 2, 14, 0), VerticalAlignment = VerticalAlignment.Top, Symbol = CoinMark.SymbolOf(f.Coin), Badge = CoinMark.BadgeOf(f.Coin) };
        head.Children.Add(mark);
        var words = new StackPanel();
        words.Children.Add(Mute($"{f.Title} · {f.Coin.Name}", 14));
        var amount = new TextBlock { Text = hide ? "••••••" : $"{(f.Income ? "+" : "−")} {Units.Format(f.Value, f.Decimals)} {f.Coin.Symbol}", FontFamily = (FontFamily)Application.Current.FindResource("Display"), FontSize = 24, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        amount.SetResourceReference(TextBlock.ForegroundProperty, f.Income ? "In" : "Ink");
        words.Children.Add(amount);
        if (S.WorthOf(f.Coin, f.Value) is { Length: > 0 } worth) words.Children.Add(Mute($"{worth} now", 13));
        head.Children.Add(words);
        body.Children.Add(head);

        // The state, in the colour of how far it is.
        var bad = f.State.StartsWith("Not");
        var done = !bad && f.State.StartsWith("Confirmed");
        var pill = new Border { CornerRadius = new CornerRadius(11), Padding = new Thickness(10, 3, 10, 4), Margin = new Thickness(0, 14, 0, 6), HorizontalAlignment = HorizontalAlignment.Left };
        pill.SetResourceReference(Border.BackgroundProperty, done ? "Soft" : "WarnBg");
        var state = new TextBlock { Text = f.State, FontSize = 13 };
        state.SetResourceReference(TextBlock.ForegroundProperty, done ? "In" : bad ? "Bad" : "Warn");
        pill.Child = state;
        body.Children.Add(pill);

        // The facts, one per line.
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var lines = new List<(string, UIElement)> { ("Time", Plain($"{f.Time:d MMMM yyyy, HH:mm}{(f.Block > 0 ? $" · block {f.Block:N0}" : "")}")) };
        TextBlock? feeText = null;
        foreach (var (label, text, copy) in f.Lines)
        {
            var element = copy ? Copyable(text) : Plain(text);
            if (label == "Network fee") feeText = element as TextBlock;
            lines.Add((label, element));
        }
        var note = new TextBox { Text = w.Info.Notes.GetValueOrDefault(f.NoteKey) ?? "", MaxLength = 100, Tag = "Add a note", ToolTip = "Only kept on this computer" };
        if (f.NoteKey.Length > 0) lines.Add(("Note", note));
        for (int i = 0; i < lines.Count; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var cell = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 8, 0, 8) };
            cell.SetResourceReference(Border.BorderBrushProperty, "Line");
            var label = Mute(lines[i].Item1, 13.5);
            label.VerticalAlignment = VerticalAlignment.Top;
            label.Margin = new Thickness(0, lines[i].Item2 is TextBox ? 5 : 0, 0, 0);
            var left = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 8, 0, 8), Child = label };
            left.SetResourceReference(Border.BorderBrushProperty, "Line");
            cell.Child = lines[i].Item2;
            Grid.SetRow(left, i);
            Grid.SetRow(cell, i);
            Grid.SetColumn(cell, 1);
            grid.Children.Add(left);
            grid.Children.Add(cell);
        }
        body.Children.Add(grid);

        // An own Bitcoin payment that waits can be sent again with a higher fee.
        Button? speed = null;
        if (f.Slow is { } slow && S.Btc is { } btc)
        {
            var warn = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed };
            warn.SetResourceReference(Border.BackgroundProperty, "WarnBg");
            var said = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13.5 };
            said.SetResourceReference(TextBlock.ForegroundProperty, "Warn");
            warn.Child = said;
            body.Children.Add(warn);
            speed = new Button { Content = "Speed up", Style = (Style)Application.Current.FindResource("Primary"), Margin = new Thickness(0, 10, 0, 0) };
            speed.Click += (_, _) => SpeedUp(w, slow);
            _ = Compare();
            async Task Compare()
            {
                try
                {
                    var now = await btc.RatesAsync();
                    var paid = btc.RateOf(slow);
                    if (paid >= now.Fast) return;
                    said.Text = $"Its fee is lower than what payments pay now ({now.Fast:0.#} sat/vB for the next block), so it may wait longer.";
                    warn.Visibility = Visibility.Visible;
                }
                catch (Exception e) when (e is WalletException or System.Net.Http.HttpRequestException) { }
            }
        }
        // The same for an own GEM payment, once the node says that it still waits and can be sent again (mockup rancangan-fee-gem.html, 2).
        else if (f.GemSlow is { } gem && S.Service is { } service && S.NodeReady)
        {
            var warn = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed };
            warn.SetResourceReference(Border.BackgroundProperty, "WarnBg");
            var said = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13.5 };
            said.SetResourceReference(TextBlock.ForegroundProperty, "Warn");
            warn.Child = said;
            body.Children.Add(warn);
            var button = speed = new Button { Content = "Speed up", Style = (Style)Application.Current.FindResource("Primary"), Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
            _ = Look();
            async Task Look()
            {
                try
                {
                    if (await service.WaitingAsync(w, gem.TxId) is not { } waiting) return;
                    if (feeText is not null) feeText.Text += $" · {waiting.Rate:0.#} ors/vB";
                    button.Click += (_, _) => SpeedUpGem(w, service, waiting);
                    button.Visibility = Visibility.Visible;
                    var (now, quiet) = await service.RatesAsync();
                    if (quiet || waiting.Rate >= now.Fast) return; // on a quiet network it should be in the next block anyway
                    said.Text = $"Its fee is lower than what payments pay now ({now.Fast:0.#} ors/vB for the next block), so it may wait longer.";
                    warn.Visibility = Visibility.Visible;
                }
                catch (Exception e) when (e is WalletException or RpcException or System.Net.Http.HttpRequestException or System.IO.IOException) { }
            }
        }

        void Keep()
        {
            if (f.NoteKey.Length == 0) return;
            var old = w.Info.Notes.GetValueOrDefault(f.NoteKey) ?? "";
            var text = note.Text.Trim();
            if (text == old) return;
            if (text.Length > 0) w.Info.Notes[f.NoteKey] = text; else w.Info.Notes.Remove(f.NoteKey);
            S.Vault?.Save();
            App.Shell.Refresh();
        }
        if (f.Explorer is { } url)
            App.Shell.ShowDialog("", body, "View in explorer ↗", () => { OpenBrowser(url); return Task.FromResult(false); }, "Close", Keep, 540, speed, speed is null);
        else
            App.Shell.ShowDialog("", body, "Close", () => { Keep(); return Task.FromResult(true); }, null, null, 540, speed, speed is null);
    }

    private static Facts? Read(OpenWallet w, ActivityRow row)
    {
        var state = row.State[(row.State.IndexOf(" · ", StringComparison.Ordinal) is var i and >= 0 ? i + 3 : 0)..];
        var title = row.Title;
        switch (row.Source)
        {
            case Activity a:
            {
                var lines = new List<(string, string, bool)>();
                if (a.Kind == ActivityKind.Sent) lines.Add(("To", a.Address, true));
                else lines.Add(("To (yours)", a.Address, true));
                lines.Add(("Network fee", a.Kind == ActivityKind.Sent ? $"{Amount.Format(a.Fee)} GEM" : a.Kind == ActivityKind.Mined ? "None, a mining reward" : "Paid by the sender", false));
                lines.Add(("Transaction", a.TxId, true));
                var explorer = GemExplorer is { } site ? $"{site}/#/tx/{a.TxId}" : null;
                return new(Asset.Gem, title, a.Value, 8, a.Kind != ActivityKind.Sent, state, a.Time, a.Block, lines, a.TxId, explorer, null, a is { Kind: ActivityKind.Sent, Confirmations: 0, Failed: false } ? a : null);
            }
            case EvmEntry e:
            {
                var coin = EvmService.AssetsOf(w.Info).FirstOrDefault(x => x.Id == e.Coin);
                if (coin?.Net is not { } net) return null;
                var mine = w.AddressOn(net.Kind);
                var income = e.Kind is EvmKind.Received or EvmKind.Found;
                var lines = new List<(string, string, bool)>();
                if (income) lines.Add(("To (yours)", mine, true));
                else { if (e.To.Length > 0) lines.Add(("To", e.To, true)); lines.Add(("From (yours)", mine, true)); }
                lines.Add(("Network fee", income ? "Paid by the sender" : e.Fee.IsZero ? "-" : $"{(e.State == EvmState.Waiting ? "At most " : "")}{Units.Format(e.Fee, net.Decimals)} {coin.FeeSymbol}", false));
                if (e.Hash.Length > 0) lines.Add(("Transaction", e.Hash, true));
                var explorer = net.TestName.Length > 0 ? null : e.Hash.Length > 0 ? EvmExplorer(net.Id, e.Hash, false) : EvmExplorer(net.Id, mine, true);
                return new(coin, title, e.Value, coin.Decimals, income, state, e.Time.ToLocalTime(), 0, lines, e.Hash, explorer);
            }
            case BtcTx t:
            {
                var lines = new List<(string, string, bool)>();
                if (t.Outgoing)
                {
                    if (t.Other.Length > 0) lines.Add(("To", t.Other, true));
                    lines.Add(("Network fee", $"{Units.Format(t.Fee, 8)} BTC{(BitcoinService.CanSpeedUp(w, t) && S.Btc is { } b ? $" · {b.RateOf(t):0.#} sat/vB" : "")}", false));
                }
                else
                {
                    if (t.Other.Length > 0) lines.Add(("From", t.Other, true));
                    foreach (var mine in t.Out.Select(c => c.Address).Where(x => x.Length > 0).Distinct()) lines.Add(("To (yours)", mine, true));
                    lines.Add(("Network fee", t.Mined ? "None, a mining reward" : "Paid by the sender", false));
                }
                lines.Add(("Transaction", t.Id, true));
                var deep = t.Height == 0 ? 0 : Math.Max(1, w.Info.Btc.Tip - t.Height + 1);
                if (state == "Confirmed" && deep > 0) state = $"Confirmed · {deep:N0} confirmations";
                var explorer = BtcNetwork.Current.TestName.Length > 0 ? null : $"https://mempool.space/tx/{t.Id}";
                return new(Asset.Bitcoin, title, t.Value, 8, !t.Outgoing, state, t.Time.LocalDateTime, t.Height, lines, t.Id, explorer, BitcoinService.CanSpeedUp(w, t) ? t : null);
            }
            default: return null;
        }
    }

    /// <summary>The window to choose the higher fee: the same payment, same amount to the same address (mockup 3).</summary>
    private static void SpeedUp(OpenWallet w, BtcTx slow)
    {
        if (S.Btc is not { } btc) return;
        var paid = btc.RateOf(slow);
        var picker = new FeePicker(FeeKind.Btc, speedUp: true) { Floor = Math.Ceiling((paid + 1) * 10) / 10 };
        var body = new StackPanel();
        var intro = Mute($"{Units.Format(slow.ToOthers, 8)} BTC to {ActivityRow.Brief(slow.Other)}. Now {paid:0.#} sat/vB.", 14);
        intro.TextWrapping = TextWrapping.Wrap;
        intro.Margin = new Thickness(0, 0, 0, 12);
        body.Children.Add(intro);
        body.Children.Add(picker);
        var (newFee, more) = (Plain("-"), Plain("-"));
        var table = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        table.ColumnDefinitions.Add(new ColumnDefinition());
        foreach (var (i, label, value) in new[] { (0, "New fee", newFee), (1, "More than before", more) })
        {
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = Mute(label, 13.5);
            l.Margin = value.Margin = new Thickness(0, 6, 0, 6);
            Grid.SetRow(l, i); Grid.SetRow(value, i); Grid.SetColumn(value, 1);
            table.Children.Add(l); table.Children.Add(value);
        }
        body.Children.Add(table);
        body.Children.Add(new TextBlock { Text = "App password", Style = (Style)Application.Current.FindResource("Label"), Margin = new Thickness(0, 12, 0, 6) });
        var password = new PasswordBox();
        body.Children.Add(password);
        BtcPayment? plan = null;
        void Again()
        {
            plan = null;
            (newFee.Text, more.Text) = ("-", "-");
            if (S.Current != w || picker.Rate is not { } rate) return;
            try
            {
                plan = btc.PlanSpeedUp(w, slow, rate);
                newFee.Text = $"{Units.Format(plan.Fee, 8)} BTC";
                var extra = plan.Fee - slow.Fee;
                more.Text = $"+ {Units.Format(extra, 8)} BTC{(S.WorthOf(Asset.Bitcoin, extra) is { Length: > 0 } worth ? $" · {worth}" : "")}";
                picker.SizeIs(plan.Fee / rate);
            }
            catch (WalletException e) { newFee.Text = e.Message; }
        }
        picker.Changed += Again;
        App.Shell.ShowDialog("Speed up payment", body, "Speed up", async () =>
        {
            if (plan is null) throw new WalletException(picker.Rate is null ? picker.Problem : newFee.Text);
            await MainWindow.CheckPasswordAsync(password.Password);
            await btc.SpeedUpAsync(w, slow, plan);
            App.Shell.Refresh();
            return true;
        }, "Cancel", null, 500);
        _ = Load();
        async Task Load()
        {
            try { picker.Show(await btc.RatesAsync()); }
            catch (Exception e) when (e is WalletException or System.Net.Http.HttpRequestException) { newFee.Text = e.Message; }
        }
    }

    /// <summary>The window to choose the higher fee of a GEM payment: the same payment, same amount to the same address (mockup rancangan-fee-gem.html, 3).</summary>
    private static void SpeedUpGem(OpenWallet w, WalletService service, GemWaiting slow)
    {
        var paid = slow.Rate;
        var picker = new FeePicker(FeeKind.Gem, speedUp: true) { Floor = Math.Ceiling((paid + WalletService.MinRate) * 10) / 10 };
        var body = new StackPanel();
        var intro = Mute($"{Units.Format(slow.Value, 8)} GEM to {ActivityRow.Brief(slow.Address)}. Now {paid:0.#} ors/vB.", 14);
        intro.TextWrapping = TextWrapping.Wrap;
        intro.Margin = new Thickness(0, 0, 0, 12);
        body.Children.Add(intro);
        body.Children.Add(picker);
        var (newFee, more) = (Plain("-"), Plain("-"));
        var table = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        table.ColumnDefinitions.Add(new ColumnDefinition());
        foreach (var (i, label, value) in new[] { (0, "New fee", newFee), (1, "More than before", more) })
        {
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = Mute(label, 13.5);
            l.Margin = value.Margin = new Thickness(0, 6, 0, 6);
            Grid.SetRow(l, i); Grid.SetRow(value, i); Grid.SetColumn(value, 1);
            table.Children.Add(l); table.Children.Add(value);
        }
        body.Children.Add(table);
        body.Children.Add(new TextBlock { Text = "App password", Style = (Style)Application.Current.FindResource("Label"), Margin = new Thickness(0, 12, 0, 6) });
        var password = new PasswordBox();
        body.Children.Add(password);
        Payment? plan = null;
        var round = 0;
        async void Again()
        {
            var mine = ++round;
            plan = null;
            (newFee.Text, more.Text) = ("-", "-");
            if (S.Current != w || picker.Rate is not { } rate) return;
            try
            {
                var p = await service.PlanSpeedUpAsync(slow, rate);
                if (mine != round) return;
                plan = p;
                newFee.Text = $"{Units.Format(p.Fee, 8)} GEM";
                more.Text = $"+ {Units.Format(p.Fee - slow.Fee, 8)} GEM";
                picker.SizeIs(Transaction.VirtualSize(p.Inputs.Count, p.Outputs.Count));
            }
            catch (Exception e) when (e is WalletException or RpcException or System.Net.Http.HttpRequestException or System.IO.IOException) { if (mine == round) newFee.Text = e.Message; }
        }
        picker.Changed += Again;
        App.Shell.ShowDialog("Speed up payment", body, "Speed up", async () =>
        {
            if (plan is null) throw new WalletException(picker.Rate is null ? picker.Problem : newFee.Text);
            await MainWindow.CheckPasswordAsync(password.Password);
            await service.SpeedUpAsync(w, slow, plan);
            await S.RefreshAsync();
            App.Shell.Refresh();
            return true;
        }, "Cancel", null, 500);
        _ = Load();
        async Task Load()
        {
            try { var (rates, quiet) = await service.RatesAsync(); picker.Show(rates, quiet); }
            catch (Exception e) when (e is WalletException or RpcException or System.Net.Http.HttpRequestException or System.IO.IOException) { newFee.Text = e.Message; }
        }
    }

    /// <summary>The public explorer of this network. The practice network has none.</summary>
    public static string? GemExplorer => Session.Net.MeetingPoint is { } host ? Session.Net == Network.Main ? "https://bitgem.org/explorer" : $"http://{host}:34480" : null;

    /// <summary>The page of a payment (or of an address when the payment has no hash) on the usual explorer of each network.</summary>
    public static string? EvmExplorer(string net, string id, bool address) => net switch
    {
        "eth" => $"https://etherscan.io/{(address ? "address" : "tx")}/{id}",
        "bsc" => $"https://bscscan.com/{(address ? "address" : "tx")}/{id}",
        "pol" => $"https://polygonscan.com/{(address ? "address" : "tx")}/{id}",
        "base" => $"https://basescan.org/{(address ? "address" : "tx")}/{id}",
        "trx" => $"https://tronscan.org/#/{(address ? "address" : "transaction")}/{id}",
        "sol" => $"https://solscan.io/{(address ? "account" : "tx")}/{id}",
        _ => null,
    };

    private static void OpenBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { throw new WalletException("The browser could not be opened."); }
    }

    private static TextBlock Mute(string text, double size)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Mute");
        return t;
    }

    private static TextBlock Plain(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13.5 };

    /// <summary>A long text in the font of addresses, with a Copy button after it.</summary>
    private static UIElement Copyable(string text)
    {
        var box = new TextBox { Style = (Style)Application.Current.FindResource("Copyable"), Text = text, FontSize = 12.5, Padding = new Thickness(0), Margin = new Thickness(-2, 0, 0, 0) };
        var copy = new Button { Content = "Copy", Style = (Style)Application.Current.FindResource("Link"), FontSize = 12.5, Padding = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top, Height = 20 };
        copy.Click += async (_, _) =>
        {
            try { Clipboard.SetDataObject(text, true); } catch (COMException) { return; }
            copy.Content = "Copied";
            await Task.Delay(1500);
            copy.Content = "Copy";
        };
        var line = new DockPanel();
        DockPanel.SetDock(copy, Dock.Right);
        line.Children.Add(copy);
        line.Children.Add(box);
        return line;
    }
}
