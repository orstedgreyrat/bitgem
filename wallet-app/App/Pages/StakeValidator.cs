// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Bitgem.Wallet.App.Pages;

/// <summary>The wallet's own validator (docs/FINALITY.md 12): the wallet locks the bond and makes the key, Bitgem Miner signs with it.</summary>
public partial class StakePage
{
    private WalletService.OwnValidator? _own;
    private ValidatorLook _terms = new();
    private bool _filling, _ordering;
    /// <summary>An order that is not in a block yet: the id, and whether the lock renews, or null for redeeming.</summary>
    private static (string Id, bool? Renew, DateTime At)? _ordered;

    /// <summary>The bond whose payment back waits for a block.</summary>
    private static (string Id, DateTime At)? _taken;

    private void ShowOwn(WalletService.OwnValidator? own, bool waits, int tip, bool hide)
    {
        _own = own;
        NoValidator.Visibility = own is null ? Visibility.Visible : Visibility.Collapsed;
        OwnValidator.Visibility = own is null ? Visibility.Collapsed : Visibility.Visible;
        NoValidatorText.Text = waits ? "The 10,000 GEM are sent and wait for a block." : "Locks 10,000 GEM of yours and signs the final blocks with Bitgem Miner, on a computer that stays on and mines.";
        BecomeButton.Visibility = waits ? Visibility.Collapsed : Visibility.Visible;
        if (own is null) return;
        var look = _terms = ValidatorLook.Terms(own.Info, tip, Session.Net.BlockSeconds);
        var name = own.Info.GetProperty("name").GetString()!;
        OwnName.Text = name.Length > 0 ? name : $"Validator {own.Id[..8]}";
        OwnName.ToolTip = own.Id;
        OwnReward.Text = hide ? "••••" : "+ " + Amount.Format(look.Reward) + " GEM";
        OwnLine.Text = look.Locked;
        OwnPaid.Text = hide ? "" : look.PayLine;
        var pays = own.Info.TryGetProperty("rewardaddress", out var to) ? to.GetString()! : own.Owner;
        (OwnPays.Text, OwnPays.ToolTip) = (Short(pays), pays);
        (OwnRedeem.Text, OwnRedeem.ToolTip) = (Short(own.Owner), own.Owner);
        // Until the order is in a block, the page shows what was ordered.
        bool leaving = own.Info.GetProperty("exit").GetInt32() > 0;
        if (_ordered is { } o && (o.Id != own.Id || DateTime.UtcNow - o.At > TimeSpan.FromMinutes(20) || (o.Renew is { } r ? r == look.Renews : leaving))) _ordered = null;
        var renew = _ordered?.Renew ?? look.Renews;
        _filling = true;
        RenewSwitch.IsChecked = renew;
        _filling = false;
        RenewSwitch.IsEnabled = look.CanRenew && _ordered is null && !_ordering;
        RenewHint.Text = _ordered?.Renew is null ? look.RenewHint : "Sent. It holds after the next block.";
        RedeemButton.Content = leaving ? "Take back" : "Redeem";
        RedeemButton.IsEnabled = (leaving ? look.Free : look.CanRedeem) && _ordered is null && !_ordering;
        RedeemHint.Text = _ordered is { Renew: null } ? "Sent. The 7 days begin with the next block." : look.RedeemHint;
        if (_taken is { } t && t.Id == own.Id && DateTime.UtcNow - t.At < TimeSpan.FromMinutes(20)) (RedeemButton.IsEnabled, RedeemHint.Text) = (false, "Sent. The GEM reach your balance with the next block.");
        KeyRow.Visibility = leaving ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string Short(string address) => $"{address[..12]}…{address[^8..]}";
    private static bool Expected(Exception x) => x is WalletException or RpcException or HttpRequestException or IOException or UnauthorizedAccessException;
    /// <summary>What the node says is as good an answer as the wallet's own.</summary>
    private static async Task Do(Func<Task> what) { try { await what(); } catch (Exception x) when (Expected(x)) { throw new WalletException(x.Message); } }

    private static TextBlock Hint(string text) => new() { Text = text, Style = (Style)App.Current.FindResource("Hint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };

    /// <summary>The app password at the end of a question, when the person wants to be asked.</summary>
    private static Func<Task> Password(StackPanel body)
    {
        if (!App.Session.Settings.AskBeforeSending) return () => Task.CompletedTask;
        var box = new PasswordBox();
        body.Children.Add(new TextBlock { Text = "App password", Style = (Style)App.Current.FindResource("Label"), Margin = new Thickness(0, 16, 0, 6) });
        body.Children.Add(box);
        return () => MainWindow.CheckPasswordAsync(box.Password);
    }

    // ---- Become a validator ----

    /// <summary>Without Bitgem Miner on this computer: the same choices as its Validator page.</summary>
    private void BecomeHere(object sender, RoutedEventArgs e)
    {
        if (App.Session.Current is not { } w) return;
        var (days, fee, name) = (new ComboBox { Height = 40 }, new ComboBox { Height = 40 }, new TextBox { Height = 40, MaxLength = 24, Tag = "Optional" });
        foreach (var d in ValidatorService.LockTimes) days.Items.Add(new ComboBoxItem { Content = $"{ValidatorLook.LockName(d)} · {ValidatorLook.LockWeight(d)}", Tag = d });
        foreach (var c in Enumerable.Range(0, 11)) fee.Items.Add(new ComboBoxItem { Content = $"{c}%", Tag = c });
        (days.SelectedIndex, fee.SelectedIndex) = (0, 5);
        var renew = new Switch { IsChecked = true };
        var body = new StackPanel();
        void Row(string title, FrameworkElement field, double top) { System.Windows.Automation.AutomationProperties.SetName(field, title); body.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("Label"), Margin = new Thickness(0, top, 0, 6) }); body.Children.Add(field); }
        Row("Lock time", days, 0);
        Row("Commission, your part of ticket rewards", fee, 14);
        Row("Validator name", name, 14);
        var redeem = new TextBox { Height = 40, Text = WalletService.StakeOwner(w), FontFamily = (System.Windows.Media.FontFamily)FindResource("Mono"), FontSize = 12.5 };
        Row("Validator address, where the bond comes back", redeem, 14);
        var reward = new TextBox { Height = 40, Tag = "The same address", FontFamily = (System.Windows.Media.FontFamily)FindResource("Mono"), FontSize = 12.5 };
        Row("Reward address, for the daily reward", reward, 14);
        var line = new DockPanel { Margin = new Thickness(0, 16, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(renew, "Renew by itself");
        DockPanel.SetDock(renew, Dock.Right);
        line.Children.Add(renew);
        line.Children.Add(new StackPanel { Children = { new TextBlock { Text = "Renew by itself", Style = (Style)FindResource("H2") }, new TextBlock { Text = "Locks again at the end, until you stop it.", Style = (Style)FindResource("Hint") } } });
        body.Children.Add(line);
        App.Shell.ShowDialog("Become a validator", body, "Continue", async () =>
        {
            if (ValidatorService.NameProblem(name.Text.Trim()) is { } wrong) throw new WalletException(wrong);
            await AskAsync(w, new(redeem.Text.Trim().ToLowerInvariant(), (int)((ComboBoxItem)days.SelectedItem).Tag, (int)((ComboBoxItem)fee.SelectedItem).Tag, renew.IsChecked == true, name.Text.Trim(), DateTime.UtcNow, reward.Text.Trim().ToLowerInvariant()));
            return false; // the next question took its place
        });
    }

    private async Task AskAsync(OpenWallet w, ValidatorRequest r)
    {
        var s = App.Session;
        var service = s.Service!;
        Payment plan = null!;
        uint number = 0;
        await Do(async () =>
        {
            (plan, number) = await service.PlanBondAsync(w, r);
        });
        var body = new StackPanel();
        body.Children.Add(Line($"Lock from {w.Info.Name}", $"10,000 GEM · {ValidatorLook.LockName(r.Days)}", 0));
        body.Children.Add(Line("For signing fees", $"{Amount.Short(ValidatorService.FeeMoney)} GEM", 6));
        body.Children.Add(Line("Network fee", (service.Signs(plan, r.Address) ? "" : "about ") + Amount.Format(plan.Fee) + " GEM", 6));
        body.Children.Add(Line("Validator key", "Made from this wallet", 6));
        body.Children.Add(Line("Validator address", Short(r.Address), 6));
        body.Children.Add(Line("Reward address", Short(r.RewardTo), 6));
        body.Children.Add(Hint("The reward goes to the reward address by itself every day, each part 7 days after its block. " + (r.Renew ? "Locks again at the end, until you stop it here. " : "") + "You can redeem at any time: it takes 7 days, and before the end of the lock it costs 5%."));
        var password = Password(body);
        App.Shell.ShowDialog("Become a validator?", body, "Lock 10,000 GEM", async () =>
        {
            await password();
            await Do(async () => number = await service.BondAsync(w, r, "Stake: validator bond"));
            _ = s.RefreshAsync();
            App.Shell.Tell("10,000 GEM locked", $"It holds after the next block, about {Finality.Time(1, Session.Net)}. Signing begins one day later. Then choose here where Bitgem Miner runs: on this PC or on another one.");
            _ = LoadAsync();
            return false;
        });
    }

    // ---- The key ----

    private void UseKeyHere(object sender, RoutedEventArgs e)
    {
        if (_own is not { } own || App.Session.Current is not { } w) return;
        var s = App.Session;
        var body = new StackPanel { Children = { new TextBlock { Text = "This wallet has a validator already. Bitgem Miner on this PC gets its key and signs with it.", TextWrapping = TextWrapping.Wrap }, Hint("Only if no other PC uses the key, or that PC is off for good. Two PCs that sign with one key lose the validator. To be safe, the miner watches for about 2 hours first.") } };
        var password = Password(body);
        App.Shell.ShowDialog("Use your validator on this PC?", body, "Use on this PC", async () =>
        {
            await password();
            await Do(() => { s.Service!.GiveValidatorKey(w, own.Number, own.Owner, ValidatorHandover.KeyFile(s.Folder), false); return Task.CompletedTask; });
            App.Shell.Tell("The key is ready", "Open Bitgem Miner on this PC, under Validator. It takes the key by itself.");
            return false;
        });
    }

    private void SaveKey(object sender, RoutedEventArgs e)
    {
        if (_own is not { } own || App.Session.Current is not { } w) return;
        var s = App.Session;
        var body = new StackPanel { Children = { new TextBlock { Text = "A file for Bitgem Miner on another PC. Open it there under Validator, with \"Open key file\".", TextWrapping = TextWrapping.Wrap }, Hint("Keep it secret, and use it on one PC only. It cannot move your 10,000 GEM, but whoever has it can sign for you, lose your validator, and take the signing fees.") } };
        var password = Password(body);
        App.Shell.ShowDialog("Save the validator key?", body, "Save", async () =>
        {
            await password();
            var d = new SaveFileDialog { FileName = $"bitgem-validator-{own.Id[..8]}.json", Filter = "Validator key|*.json", Title = "Save the validator key" };
            if (d.ShowDialog(App.Shell) != true) return false;
            await Do(() => { s.Service!.GiveValidatorKey(w, own.Number, own.Owner, d.FileName, false); return Task.CompletedTask; });
            return true;
        });
    }

    // ---- What only the owner can do ----

    private async void FlipRenew()
    {
        if (_filling || _own is not { } own || App.Session.Current is not { } w || App.Session.Service is not { } service) return;
        bool on = RenewSwitch.IsChecked == true;
        void Ask()
        {
            var body = new StackPanel { Children = { new TextBlock { Text = on ? "At the end of the lock the 10,000 GEM are locked again for the same time." : "At the end of the lock the 10,000 GEM stay where they are, and redeeming them is free.", TextWrapping = TextWrapping.Wrap } } };
            var password = Password(body);
            App.Shell.ShowDialog(on ? "Renew the lock by itself?" : "Stop renewing?", body, on ? "Renew by itself" : "Stop renewing", async () =>
            {
                await password();
                await OrderAsync(service, w, own, on ? "renew" : "stoprenewing", on ? "Stake: bond renews" : "Stake: bond does not renew", on);
                return true;
            }, onNo: () => { _filling = true; RenewSwitch.IsChecked = !on; _filling = false; });
        }
        await Dispatcher.BeginInvoke(Ask); // after the switch has moved
    }

    private void RedeemOrTake(object sender, RoutedEventArgs e)
    {
        if (_own is not { } own || App.Session.Current is not { } w || App.Session.Service is not { } service) return;
        if (own.Info.GetProperty("exit").GetInt32() > 0) { TakeBackBond(service, w, own); return; }
        var body = new StackPanel();
        body.Children.Add(Line("It costs", _terms.Penalty > 0 ? $"5% · {Amount.Short(_terms.Penalty)} GEM" : "Nothing, the lock has ended", 0));
        body.Children.Add(Line("You can take it back", $"in {Finality.Time(2016, Session.Net)}", 6));
        body.Children.Add(Hint((_terms.Penalty > 0 ? "The 5% go to the other validators and ticket owners. " : "") + "The validator stops signing at once. This cannot be undone."));
        var password = Password(body);
        App.Shell.ShowDialog("Redeem the bond?", body, "Redeem", async () =>
        {
            await password();
            await OrderAsync(service, w, own, "redeem", "Stake: bond redeemed", null);
            return true;
        });
    }

    private async Task OrderAsync(WalletService service, OpenWallet w, WalletService.OwnValidator own, string order, string note, bool? renew)
    {
        if (_ordering) throw new WalletException("One moment, the last order is still being sent.");
        _ordering = true;
        try { await Do(() => service.OrderBondAsync(w, own, order, note)); _ordered = (own.Id, renew, DateTime.UtcNow); }
        finally { _ordering = false; }
        _ = App.Session.RefreshAsync();
        _ = LoadAsync();
    }

    private async void TakeBackBond(WalletService service, OpenWallet w, WalletService.OwnValidator own)
    {
        Payment plan;
        try { plan = await service.PlanBondBackAsync(w, own); }
        catch (Exception x) when (Expected(x)) { App.Shell.Tell("The bond was not taken back", x.Message); return; }
        long penalty = Ors(own.Info, "penalty"), bond = Ors(own.Info, "bond"), reward = Ors(own.Info, "reward");
        var body = new StackPanel();
        body.Children.Add(Line("Bond", Amount.Format(bond) + " GEM", 0));
        if (penalty > 0) body.Children.Add(Line("Redeemed early, 5%", "- " + Amount.Format(penalty) + " GEM", 6));
        body.Children.Add(Line("Reward not paid yet", "+ " + Amount.Format(reward) + " GEM", 6));
        body.Children.Add(Line("Left of the signing fees", "+ " + Amount.Format(plan.Inputs.Skip(1).Sum(i => i.Value)) + " GEM", 6));
        body.Children.Add(Line("Network fee", Amount.Format(plan.Fee) + " GEM", 6));
        body.Children.Add(Line("You get", Amount.Format(plan.Value) + " GEM", 6));
        var password = Password(body);
        App.Shell.ShowDialog("Take back the bond?", body, "Take back", async () =>
        {
            await password();
            await Do(() => service.SendAsync(w, plan, "Stake: bond back with reward"));
            _taken = (own.Id, DateTime.UtcNow);
            _ = App.Session.RefreshAsync();
            App.Shell.Tell("Bond taken back", $"The GEM reach your balance with the next block, about {Finality.Time(1, Session.Net)}.");
            _ = LoadAsync();
            return false;
        });
    }
}
