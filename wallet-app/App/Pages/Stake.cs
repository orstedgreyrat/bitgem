// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Bitgem.Wallet.App.Pages;

/// <summary>Staking (docs/FINALITY.md): lock GEM in tickets for a validator, and the wallet's tickets.</summary>
public partial class StakePage : UserControl, IRefresh
{
    private static readonly (string Name, string Text, int Days, double Weight)[] Locks =
        [("7d", "7 days · x1", 7, 1), ("30d", "30 days · x1.5", 30, 1.5), ("3m", "3 months · x2", 90, 2), ("6m", "6 months · x3", 180, 3)];
    private int _block = -1;
    private DateTime _loaded;
    private bool _loading;
    private long _price = 100;

    public StakePage()
    {
        InitializeComponent();
        foreach (var l in Locks) LockTime.Items.Add(new ComboBoxItem { Content = l.Text, Tag = l.Name });
        LockTime.SelectedIndex = 1;
        RenewSwitch.Flipped += FlipRenew;
        Loaded += (_, _) => _ = LoadAsync();
    }

    public void Refresh()
    {
        Check();
        var block = App.Session.Service?.Status?.Blocks ?? 0;
        if (block != _block || DateTime.UtcNow - _loaded > TimeSpan.FromSeconds(30)) { _block = block; _ = LoadAsync(); }
    }

    private async Task LoadAsync()
    {
        var s = App.Session;
        if (_loading || s.Current is not { } w || !s.NodeReady || !w.Ready) return;
        _loading = true;
        try
        {
            var info = await s.Node.CallAsync("getstakeinfo");
            _price = info.GetProperty("ticketprice").GetInt64();
            NetState.Text = info.GetProperty("started").GetBoolean() ? "Final blocks on"
                : info.GetProperty("tickets").GetInt64() < info.GetProperty("starttickets").GetInt64() ? $"{info.GetProperty("tickets").GetInt64():N0} of {info.GetProperty("starttickets").GetInt64():N0} tickets to start"
                : $"{Ors(info, "locked") / Amount.Coin:N0} of {Ors(info, "startlocked") / Amount.Coin:N0} GEM to start";
            NetState.ToolTip = info.GetProperty("started").GetBoolean() ? "Every hour a checkpoint becomes final when validators with two thirds of the support sign it."
                : $"Final blocks start when {info.GetProperty("starttickets").GetInt64():N0} tickets and {Amount.Format(Ors(info, "startlocked"))} GEM (5% of the mined GEM) are locked.";

            var picked = (Validators.SelectedItem as ListBoxItem)?.Tag as string;
            Validators.Items.Clear();
            int i = 0;
            foreach (var v in (await s.Node.CallAsync("listvalidators")).EnumerateArray())
            {
                var id = v.GetProperty("id").GetString()!;
                long signedN = v.GetProperty("signed").GetInt64(), missed = v.GetProperty("missed").GetInt64();
                var signedText = signedN + missed == 0 ? "new" : $"{100.0 * signedN / (signedN + missed):0}%";
                var row = new DockPanel { Margin = new Thickness(4, 4, 4, 4) };
                var right = new TextBlock { Text = $"{v.GetProperty("share").GetDouble():0.0}% · {v.GetProperty("commission").GetDouble():0.#}% · {signedText}", Typography = { NumeralAlignment = FontNumeralAlignment.Tabular } };
                DockPanel.SetDock(right, Dock.Right);
                row.Children.Add(right);
                // Its own name, in bold, with the id under it: names are free to choose, the id is what counts.
                var name = v.TryGetProperty("name", out var chosen) ? chosen.GetString()! : "";
                if (name.Length > 0) _names[id] = name; else _names.Remove(id);
                right.VerticalAlignment = VerticalAlignment.Center;
                var left = new StackPanel { ToolTip = id };
                left.Children.Add(new TextBlock { Text = name.Length > 0 ? name : $"Validator {id[..8]}", FontWeight = name.Length > 0 ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis });
                left.Children.Add(new TextBlock { Text = name.Length > 0 ? id[..8] : "No name", FontFamily = name.Length > 0 ? (FontFamily)FindResource("Mono") : FontFamily, FontSize = 12, Foreground = (Brush)FindResource("Mute") });
                row.Children.Add(left);
                var item = new ListBoxItem { Content = row, Tag = id };
                if (v.GetProperty("full").GetBoolean()) { item.IsEnabled = false; item.ToolTip = "This validator has 5% of all support: more tickets would not count. Choose another."; }
                System.Windows.Automation.AutomationProperties.SetName(item, NameOf(id));
                Validators.Items.Add(item);
                if (id == picked || picked is null && i == 0 && item.IsEnabled) Validators.SelectedItem = item;
                i++;
            }
            NoValidators.Visibility = Validators.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Validators.Visibility = Validators.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

            long locked = 0, reward = 0, tickets = 0;
            Tickets.Children.Clear();
            var tip = info.GetProperty("height").GetInt32();
            foreach (var t in await s.Service!.TicketsAsync(w))
            {
                locked += t.Amount; reward += t.Reward; tickets += t.Tickets;
                var left = t.End - tip;
                var lockName = Locks.First(l => l.Name == t.Lock).Text;
                var state = !t.Counting && left > 0 && tip - t.Height < 288 ? "counts after its first day"
                    : left > 0 ? $"unlocks in {Finality.Time(left, Session.Net)}" : "unlocked";
                var row = new Border { BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 8, 0, 8) };
                var d = new DockPanel();
                if (left <= 0)
                {
                    var take = new Button { Content = "Take back", Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(14, 0, 14, 0), MinHeight = 32 };
                    System.Windows.Automation.AutomationProperties.SetName(take, $"Take back ticket {t.Id[..8]}");
                    var ticket = t;
                    take.Click += (_, _) => TakeBack(ticket, tip);
                    DockPanel.SetDock(take, Dock.Right);
                    d.Children.Add(take);
                }
                d.Children.Add(new StackPanel { Children = {
                    new TextBlock { Text = $"{t.Tickets:N0} tickets · {Amount.Format(t.Amount).TrimEnd('0').TrimEnd('.')} GEM · {lockName}", TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = $"{(w.NameOf(t.Owner) ?? ActivityRow.Brief(t.Owner))} · {NameOf(t.Validator)} · {state}", Style = (Style)FindResource("Hint"), TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = "+ " + Amount.Format(t.Reward) + " GEM", Foreground = (Brush)FindResource("In"), Margin = new Thickness(0, 2, 0, 0) } } });
                row.Child = d;
                Tickets.Children.Add(row);
            }
            if (Tickets.Children.Count == 0) Tickets.Children.Add(new TextBlock { Text = "No tickets yet.", Style = (Style)FindResource("Hint") });
            bool hide = s.Settings.HideBalances;
            var own = await s.Service.ValidatorAsync(w);
            var waits = own is null && w.Activity.Any(a => a is { Confirmations: 0, Failed: false }) && await s.Service.BondWaitsAsync(w);
            if (w != s.Current) return; // the person chose another wallet meanwhile
            ShowOwn(own, waits, tip, hide);
            Locked.Text = hide ? "••••" : $"{Amount.Format(locked).TrimEnd('0').TrimEnd('.')} GEM · {tickets:N0} ticket{(tickets == 1 ? "" : "s")}";
            Reward.Text = hide ? "••••" : "+ " + Amount.Format(reward) + " GEM";
            Error.Text = "";
            _loaded = DateTime.UtcNow;
        }
        catch (Exception e) when (e is RpcException or HttpRequestException or IOException or JsonException or KeyNotFoundException)
        {
            Error.Text = "The node does not answer about staking yet. " + e.Message;
        }
        finally { _loading = false; }
        Check();
    }

    /// <summary>The names that validators chose, by id.</summary>
    private readonly Dictionary<string, string> _names = [];
    private string NameOf(string id) => _names.TryGetValue(id, out var n) ? n : $"Validator {id[..8]}";

    private static long Ors(JsonElement e, string name) => (long)Math.Round(e.GetProperty(name).GetDecimal() * Amount.Coin);

    private void Changed(object sender, RoutedEventArgs e) => Check();

    /// <summary>The amount as whole GEM, or null.</summary>
    private long? Gem() => long.TryParse(Value.Text.Replace(",", "").Trim(), out var v) && v > 0 ? v : null;

    private void ChooseFrom(object sender, RoutedEventArgs e)
    {
        if (App.Session.Current is { } w) Accounts.ChooseStake(w, Check);
    }

    private void Check()
    {
        if (Ok is null || App.Session.Current is not { } w) return;
        var s = App.Session;
        Accounts.StakeField(FromPick, w);
        var (has, where) = s.StakeAll ? (w.Together, "in all accounts") : (s.StakeAccount?.Available ?? 0, $"in {s.StakeAccount?.Name ?? "this account"}");
        var enough = has > (Gem() ?? 0) * (decimal)Amount.Coin;
        var gem = Gem();
        var l = Locks[Math.Max(0, LockTime.SelectedIndex)];
        if (Value.Text.Trim().Length == 0) ValueHint.Text = $"{s.Show(has)} available {where}. Tickets of {_price} GEM. Counts after one day; paid back with its reward when the lock ends.";
        else if (gem is null) ValueHint.Text = "Whole GEM, for example 500.";
        else if (gem % _price != 0) ValueHint.Text = $"Tickets are whole {_price} GEM: {gem / _price * _price:N0} or {(gem / _price + 1) * _price:N0}.";
        else if (!enough) ValueHint.Text = $"Not enough GEM {where}: {s.Show(has)} available, and the network fee comes on top.";
        else ValueHint.Text = $"{gem / _price:N0} ticket{(gem / _price == 1 ? "" : "s")} for {l.Days} days, weight x{l.Weight}. Counts after one day; paid back with its reward when the lock ends.";
        bool ok = gem is { } g && g % _price == 0 && enough && Validators.SelectedItem is ListBoxItem { IsEnabled: true };
        Ok.IsEnabled = ok;
        Ok.Content = ok ? $"Lock {gem:N0} GEM in {gem / _price:N0} ticket{(gem / _price == 1 ? "" : "s")}" : "Lock GEM in tickets";
    }

    private async void Review(object sender, RoutedEventArgs e)
    {
        var s = App.Session;
        if (s.Current is not { } w || s.Service is not { } service || Gem() is not { } gem || Validators.SelectedItem is not ListBoxItem { Tag: string validator }) return;
        var l = Locks[LockTime.SelectedIndex];
        var account = s.StakeAccount;
        if (account is null && !s.StakeAll) return;
        Payment plan;
        try { plan = await service.PlanTicketAsync(w, gem * Amount.Coin, l.Name, validator, account?.Address); }
        catch (Exception x) when (x is WalletException or RpcException or HttpRequestException or IOException) { Error.Text = x.Message; return; }
        Error.Text = "";
        var ask = s.Settings.AskBeforeSending;
        var box = new PasswordBox();
        var body = new StackPanel();
        body.Children.Add(Line("Account", account is null ? Accounts.All : $"{account.Name} · {ActivityRow.Brief(account.Address)}", 0));
        body.Children.Add(Line("Tickets", $"{gem / _price:N0} · {l.Text}", 6));
        body.Children.Add(Line("Validator", _names.TryGetValue(validator, out var called) ? $"{called} · {validator[..8]}" : validator[..8], 6));
        body.Children.Add(Line("Network fee", Amount.Format(plan.Fee) + " GEM", 6));
        body.Children.Add(Line("Unlocks", $"in about {Finality.Time(l.Days * 288, Session.Net)}", 6));
        if (ask)
        {
            body.Children.Add(new TextBlock { Text = "App password", Style = (Style)FindResource("Label"), Margin = new Thickness(0, 16, 0, 6) });
            body.Children.Add(box);
        }
        body.Children.Add(new TextBlock { Text = $"The GEM stay at the address of {(account?.Name ?? w.NameOf(plan.Address) ?? "your first account")} but cannot be spent before the lock ends.", Style = (Style)FindResource("Hint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) });
        App.Shell.ShowDialog($"Lock {gem:N0} GEM?", body, $"Lock {gem:N0} GEM", async () =>
        {
            if (ask) await MainWindow.CheckPasswordAsync(box.Password);
            try { await service.SendAsync(w, plan, $"Stake: {gem / _price:N0} tickets, {l.Text}"); }
            catch (Exception x) when (x is RpcException or HttpRequestException or IOException) { throw new WalletException(x.Message); }
            _ = s.RefreshAsync();
            Value.Text = "";
            App.Shell.Tell($"{gem:N0} GEM locked", $"The tickets appear here after the next block, about {Finality.Time(1, Session.Net)}. They count {Finality.Time(288, Session.Net)} later.");
            _ = LoadAsync();
            return false;
        });
    }

    /// <summary>Spends an unlocked ticket back to the wallet's address, with its reward.</summary>
    private async void TakeBack(WalletService.StakeTicket t, int tip)
    {
        var s = App.Session;
        if (s.Current is not { } w || s.Service is not { } service) return;
        Payment plan;
        try { plan = await service.PlanUnlockAsync(w, t, tip); }
        catch (Exception x) when (x is WalletException or RpcException or HttpRequestException or IOException) { Error.Text = x.Message; return; }
        Error.Text = "";
        var ask = s.Settings.AskBeforeSending;
        var box = new PasswordBox();
        var body = new StackPanel();
        body.Children.Add(Line("Account", $"{(w.NameOf(t.Owner) is { } called ? called + " · " : "")}{ActivityRow.Brief(t.Owner)}", 0));
        body.Children.Add(Line("Ticket GEM", Amount.Format(t.Amount) + " GEM", 6));
        body.Children.Add(Line("Reward", "+ " + Amount.Format(t.Reward) + " GEM", 6));
        body.Children.Add(Line("Network fee", Amount.Format(plan.Fee) + " GEM", 6));
        body.Children.Add(Line("You get", Amount.Format(plan.Value) + " GEM", 6));
        if (ask)
        {
            body.Children.Add(new TextBlock { Text = "App password", Style = (Style)FindResource("Label"), Margin = new Thickness(0, 16, 0, 6) });
            body.Children.Add(box);
        }
        body.Children.Add(new TextBlock { Text = "The GEM go back to this account and can be spent as usual.", Style = (Style)FindResource("Hint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) });
        App.Shell.ShowDialog("Take back this ticket?", body, "Take back", async () =>
        {
            if (ask) await MainWindow.CheckPasswordAsync(box.Password);
            try { await service.SendAsync(w, plan, $"Stake: {t.Tickets:N0} tickets back with reward"); }
            catch (Exception x) when (x is RpcException or HttpRequestException or IOException) { throw new WalletException(x.Message); }
            _ = s.RefreshAsync();
            App.Shell.Tell("Ticket taken back", $"The GEM and the reward reach your balance with the next block, about {Finality.Time(1, Session.Net)}.");
            _ = LoadAsync();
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
