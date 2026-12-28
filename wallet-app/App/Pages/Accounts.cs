// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace Bitgem.Wallet.App.Pages;

/// <summary>The Bitgem addresses of a wallet as accounts, each with its own balance: on Home, Send and Receive.</summary>
public static class Accounts
{
    private static Session S => App.Session;
    public const string All = "All accounts together";
    public const string AboutVault = "For savings and staking. Every payment from a vault needs two signatures of different kinds, so its coins stay safe even if one kind is broken one day. Its payments cost about three times the fee.";

    /// <summary>What would look different in a list of accounts.</summary>
    public static string Print(OpenWallet w) => string.Join("\n", w.Accounts) + S.Settings.HideBalances + w.Info.Id;

    private static string Under(Account a) => a.Maturing > 0 ? $"{S.Show(a.Maturing)} maturing" : a.Pending > 0 ? $"{S.Show(a.Pending)} on the way" : "";

    private static Grid Line(string name, string address, string value, string state, UIElement? end = null)
    {
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis }, Coins.Muted(address) } };
        var amount = new TextBlock { Text = value, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };
        amount.Typography.NumeralAlignment = FontNumeralAlignment.Tabular;
        var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 4, 0), Children = { amount } };
        if (state.Length > 0) { var t = Coins.Muted(state); t.HorizontalAlignment = HorizontalAlignment.Right; right.Children.Add(t); }
        var g = new Grid { ColumnDefinitions = { new(), new() { Width = GridLength.Auto }, new() { Width = GridLength.Auto } }, Children = { words, right } };
        Grid.SetColumn(right, 1);
        if (end is not null) { Grid.SetColumn(end, 2); g.Children.Add(end); }
        return g;
    }

    private static Button Row(string name, string address, string value, string state, Action press)
    {
        var b = new Button { Style = (Style)Application.Current.FindResource("CoinRow"), Content = Line(name, address, value, state) };
        AutomationProperties.SetName(b, name);
        AutomationProperties.SetHelpText(b, value);
        b.Click += (_, _) => press();
        return b;
    }

    public static Button Row(Account a, Action press) => Row(a.Name, ActivityRow.Brief(a.Address), S.Show(a.Total), Under(a), press);

    /// <summary>The field on Send and Receive that shows the chosen account and opens the list.</summary>
    /// <param name="spend">For Send: what can be sent now, and all accounts together as a choice.</param>
    public static void Field(Button b, OpenWallet w, bool spend) => Field(b, w, spend, !spend ? S.OnAccount : S.AllAccounts ? null : S.FromAccount, spend && S.AllAccounts, spend ? "From account" : "Account");

    /// <summary>The same on Stake: the account that locks GEM.</summary>
    public static void StakeField(Button b, OpenWallet w) => Field(b, w, true, S.StakeAccount, S.StakeAll, "Stake from account");

    private static void Field(Button b, OpenWallet w, bool spend, Account? a, bool together, string called)
    {
        var down = new System.Windows.Shapes.Path { Style = (Style)Application.Current.FindResource("Icon"), Data = (Geometry)Application.Current.FindResource("IconDown"), Margin = new Thickness(8, 0, 0, 0) };
        var name = a?.Name ?? (together ? All : "Loading...");
        b.Content = Line(name, a is null ? "" : ActivityRow.Brief(a.Address), a is null ? together ? S.Show(w.Together) : "" : S.Show(spend ? a.Available : a.Total), "", down);
        AutomationProperties.SetName(b, called);
        AutomationProperties.SetHelpText(b, name);
    }

    public static void Choose(OpenWallet w, bool spend, Action done) => Choose(w, w.Accounts, spend, spend ? "Send from" : "Receive on", "For a payment that is larger than one account", a => { if (spend) S.PayFrom(a); else S.ReceiveOn(a!); done(); });
    public static void ChooseStake(OpenWallet w, Action done) => Choose(w, w.Accounts, true, "Stake from", "For tickets that are larger than one account", a => { S.StakeFrom(a); done(); });

    private static void Choose(OpenWallet w, IReadOnlyList<Account> accounts, bool spend, string title, string together, Action<string?> chosen)
    {
        var rows = new StackPanel();
        void Pick(string? address) { App.Shell.CloseDialog(); chosen(address); }
        // For Send the accounts that can pay come first.
        foreach (var a in spend ? accounts.OrderByDescending(a => a.Available > 0) : accounts.AsEnumerable())
            rows.Children.Add(Row(a.Name, ActivityRow.Brief(a.Address), S.Show(spend ? a.Available : a.Total), spend ? Under(a) : "", () => Pick(a.Address)));
        if (spend && accounts.Count(a => a.Available > 0 && !a.Vault) > 1) rows.Children.Add(Row(All, together, S.Show(w.Together), "", () => Pick(null)));
        App.Shell.ShowList(title, new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, MaxHeight = 400, Margin = new Thickness(0, 0, -12, 0), Padding = new Thickness(0, 0, 12, 0), Content = rows });
    }

    /// <summary>Asks for a name and makes a new address.</summary>
    public static void New(Action done)
    {
        if (S.Current is not { } w || S.Service is not { } service) return;
        var box = new TextBox { MaxLength = 24, Tag = "Optional, such as Savings" };
        AutomationProperties.SetName(box, "Account name");
        var text = new TextBlock { Text = "It gets its own balance. Your recovery words bring back its coins too.", Style = (Style)Application.Current.FindResource("Hint"), Margin = new Thickness(0, 10, 0, 0) };
        var body = new StackPanel();
        RadioButton? closed = null;
        if (service.CanAddVault(w))
        {
            RadioButton Kind(string name, string about, bool on)
            {
                var words = new StackPanel { Margin = new Thickness(4, 0, 0, 0), Children = { new TextBlock { Text = name, FontWeight = FontWeights.SemiBold }, new TextBlock { Text = about, Style = (Style)Application.Current.FindResource("Hint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) } } };
                var b = new RadioButton { Content = words, GroupName = "Kind", IsChecked = on, Margin = new Thickness(0, 0, 0, 12), VerticalContentAlignment = VerticalAlignment.Top };
                b.SetResourceReference(Control.ForegroundProperty, "Ink");
                AutomationProperties.SetName(b, name);
                return b;
            }
            body.Children.Add(Kind($"Everyday, {Session.Net.Hrp}1z...", "For mining, contracts and payments.", true));
            body.Children.Add(closed = Kind($"Vault, {Session.Net.Hrp}2z...", AboutVault, false));
        }
        body.Children.Add(new TextBlock { Text = "Name", Style = (Style)Application.Current.FindResource("Label") });
        body.Children.Add(box);
        body.Children.Add(text);
        App.Shell.ShowDialog("New address", body, "Make address", () =>
        {
            try { S.ReceiveOn((closed?.IsChecked == true ? service.AddVault(w, box.Text) : service.NewAccount(w, box.Text)).Address); }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { throw new WalletException(x.Message); }
            App.Shell.CloseDialog();
            done();
            return Task.FromResult(false);
        });
        // After the window has put the focus on its button.
        _ = box.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, () => box.Focus());
    }

    /// <summary>One account: its whole address, what is on it, and its name.</summary>
    public static void Open(Account a)
    {
        if (S.Current is not { } w || S.Service is not { } service) return;
        var body = new StackPanel();
        var address = new TextBox { Style = (Style)Application.Current.FindResource("Copyable"), Text = a.Address, FontSize = 13 };
        AutomationProperties.SetName(address, "Address");
        body.Children.Add(address);
        void Fact(string name, string value)
        {
            var n = new TextBlock { Text = name };
            n.SetResourceReference(TextBlock.ForegroundProperty, "Mute");
            body.Children.Add(new DockPanel { Margin = new Thickness(0, 8, 0, 0), Children = { n, new TextBlock { Text = value, TextAlignment = TextAlignment.Right } } });
        }
        Fact("Available now", S.Show(a.Available));
        if (a.Maturing > 0) Fact("Maturing", S.Show(a.Maturing));
        if (a.Pending > 0) Fact("On the way", S.Show(a.Pending));
        Button Act(string icon, string text, Func<bool> press, double gap)
        {
            var b = new Button { Margin = new Thickness(0, 0, gap, 0) };
            MainWindow.Label(b, icon, text);
            b.Click += (_, _) => press();
            return b;
        }
        var copy = new Button { Margin = new Thickness(0, 0, 8, 0) };
        MainWindow.Label(copy, "Copy", "Copy");
        copy.Click += (_, _) => { try { Clipboard.SetDataObject(a.Address, true); MainWindow.Label(copy, "Copy", "Copied"); } catch (COMException) { } };
        bool Go(string page) { S.CoinId = Asset.Gem.Id; S.PayFrom(a.Address); S.ReceiveOn(a.Address); App.Shell.Go(page); return true; }
        var send = Act("Send", "Send", () => Go("Send"), 8);
        send.IsEnabled = a.Available > 0;
        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0), Children = { send, Act("Receive", "Receive", () => Go("Receive"), 8), copy } });
        var name = new TextBox { Text = a.Name, MaxLength = 24 };
        AutomationProperties.SetName(name, "Account name");
        body.Children.Add(new TextBlock { Text = "Name", Style = (Style)Application.Current.FindResource("Label"), Margin = new Thickness(0, 18, 0, 6) });
        body.Children.Add(name);
        App.Shell.ShowDialog(a.Name, body, "Save name", () =>
        {
            try { if (name.Text.Trim() != a.Name) service.RenameAccount(w, a.Address, name.Text); }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { throw new WalletException(x.Message); }
            App.Shell.CloseDialog();
            App.Shell.Refresh();
            return Task.FromResult(false);
        }, "Close");
    }

    /// <summary>All accounts, when Home has no room for them.</summary>
    public static void ShowAll(OpenWallet w)
    {
        var rows = new StackPanel();
        foreach (var a in w.Accounts) rows.Children.Add(Row(a, () => Open(a)));
        App.Shell.ShowList("Your addresses", new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, MaxHeight = 440, Margin = new Thickness(0, 0, -12, 0), Padding = new Thickness(0, 0, 12, 0), Content = rows });
    }
}
