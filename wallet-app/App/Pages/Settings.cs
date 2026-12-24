// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Bitgem.Wallet.App.Pages;

public partial class SettingsPage : UserControl
{
    private static Session S => App.Session;

    public SettingsPage()
    {
        InitializeComponent();
        Add("Network servers", "Bitgem uses your own node. Other networks ask a server, which sees your address there.", Press("Servers", () => App.Shell.Go("Servers")));
        Add("App password", "Opens the app and encrypts every wallet on this computer", Press("Change password", ChangePassword));
        Add("Lock automatically", "When you do not use the app. It also locks when Windows locks.",
            Choose([("After 5 minutes", "5"), ("After 15 minutes", "15"), ("After 1 hour", "60"), ("Only with Windows", "0")], S.Settings.LockAfter.ToString(), v => S.Settings.LockAfter = double.Parse(v)));
        Add("Ask for the password before sending", "Also when the app is already open", AskSwitch());
        Add("Received GEM is final after", "Somebody with most of the mining could take a payment back while it is new. A payment waits until taking it back would cost this many times its value, so larger payments wait longer. You can spend coins after one block either way.", FinalSlider());
        Add("Hide balances", "Shows dots until you turn this off", Flip(S.Settings.HideBalances, v => { S.Settings.HideBalances = v; App.Shell.Refresh(); }));
        if (!Session.Net.Practice) Add("Connect through Tor", "Hides your internet address from other nodes. Slower. Tor must run on this computer.", TorSwitch());
        Add("Theme", "Light or dark", Choose([("Same as Windows", "system"), ("Light", "light"), ("Dark", "dark")], S.Settings.Theme, v => { S.Settings.Theme = v; App.ApplyTheme(); }));
        if (S.Current is { } w)
        {
            if (!w.Info.SingleKey) Add("Recovery words", $"Show the {w.Info.WordCount} words of {w.Info.Name} again", Press("Show words", () => App.Shell.AskPassword($"Show the {w.Info.WordCount} words?", "Make sure that nobody can see your screen.", "Show words", () => ShowWords(w))));
            Add("Private keys", w.Info.SingleKey ? "Show the key of this wallet" : "For one address at a time. Not a backup of the wallet.", Press("Show keys", () => App.Shell.AskPassword("Show private keys?", "Make sure that nobody can see your screen.", "Show keys", () => App.Shell.Go("Keys"))));
            Add("Wallet name", w.Info.Name, Press("Rename", () => Rename(w)));
        }
        Add("Disk space for the blockchain", "On this computer", new TextBlock { Text = S.Service?.Status is { } s ? s.DiskBytes < 1e6 ? "Less than 1 MB" : s.DiskBytes < 1e9 ? $"{s.DiskBytes / 1e6:0} MB used" : $"{s.DiskBytes / 1e9:0.0} GB used" : "-", FontWeight = FontWeights.SemiBold });
    }

    private void Add(string name, string text, FrameworkElement control)
    {
        var small = new TextBlock { Text = text, FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
        small.SetResourceReference(TextBlock.ForegroundProperty, "Mute");
        if (control is not Button) AutomationProperties.SetName(control, name);
        control.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(control, Dock.Right);
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 20, 6), Children = { new TextBlock { Text = name, FontWeight = FontWeights.SemiBold }, small } };
        var row = new Border { MinHeight = 62, BorderThickness = new Thickness(0, 0, 0, 1), Child = new DockPanel { Children = { control, words } } };
        row.SetResourceReference(Border.BorderBrushProperty, "Line");
        Rows.Children.Add(row);
    }

    /// <summary>1 to 100 times the value; the line above it says what that means in time.</summary>
    private FrameworkElement FinalSlider()
    {
        var times = Finality.Clamp(S.Settings.FinalTimes);
        var said = new TextBlock { FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, 4) };
        var slider = new Slider { Minimum = Finality.Fewest, Maximum = Finality.Highest, Value = times, SmallChange = 1, LargeChange = 10, IsSnapToTickEnabled = true, TickFrequency = 1, IsMoveToPointEnabled = true };
        AutomationProperties.SetName(slider, "Times its value");
        void Say(int t) => said.Text = $"{t}× its value · {Finality.Time(Finality.Least(t), Session.Net)} to {Finality.Time(Finality.Most(t), Session.Net)}";
        Say(times);
        slider.ValueChanged += (_, e) =>
        {
            var t = (int)Math.Round(e.NewValue);
            if (t == S.Settings.FinalTimes) return;
            S.Settings.FinalTimes = t; Say(t); S.SaveSettings();
        };
        return new StackPanel { Width = 292, Children = { said, slider } };
    }

    private static Button Press(string text, Action a) { var b = new Button { Content = text }; b.Click += (_, _) => a(); return b; }

    private ToggleButton Flip(bool on, Action<bool> set)
    {
        var t = new Switch { IsChecked = on };
        t.Flipped += () => { set(t.IsChecked == true); S.SaveSettings(); };
        return t;
    }

    private static ComboBox Choose((string Text, string Value)[] options, string now, Action<string> set)
    {
        var c = new ComboBox();
        foreach (var (text, value) in options) c.Items.Add(new ComboBoxItem { Content = text, Tag = value, IsSelected = value == now });
        c.SelectionChanged += (_, _) => { set((string)((ComboBoxItem)c.SelectedItem).Tag); S.SaveSettings(); };
        return c;
    }

    /// <summary>Turning this protection off needs the password, or anyone at the open app could do it.</summary>
    private ToggleButton AskSwitch()
    {
        ToggleButton t = null!;
        t = Flip(S.Settings.AskBeforeSending, on =>
        {
            if (on) { S.Settings.AskBeforeSending = true; return; }
            t.IsChecked = true;
            App.Shell.AskPassword("Send without the password?", "Anyone who finds the app open can then send your coins.", "Turn off", () =>
            {
                S.Settings.AskBeforeSending = false;
                S.SaveSettings();
                t.IsChecked = false;
            });
        });
        return t;
    }

    private ToggleButton TorSwitch()
    {
        var t = new Switch { IsChecked = S.Settings.Tor };
        t.Flipped += async () =>
        {
            t.IsEnabled = false;
            try { await S.SetTorAsync(t.IsChecked == true); }
            catch (WalletException e) { t.IsChecked = !t.IsChecked; App.Shell.Tell("Tor is not available", e.Message); }
            finally { t.IsEnabled = true; }
        };
        return t;
    }

    private void ChangePassword()
    {
        PasswordBox a = new() { Margin = new Thickness(0, 0, 0, 14) }, b = new() { Margin = new Thickness(0, 0, 0, 14) }, c = new();
        TextBlock L(string t) => new() { Text = t, Style = (Style)FindResource("Label") };
        App.Shell.ShowDialog("Change the app password", new StackPanel { Children = { L("Current password"), a, L("New password"), b, L("New password again"), c } }, "Change password", async () =>
        {
            if (b.Password != c.Password) throw new WalletException("The two new passwords are not the same.");
            var (old, next, vault) = (a.Password, b.Password, S.Vault!);
            await Task.Run(() => vault.ChangePassword(old, next));
            App.Shell.Tell("Password changed", "Use the new password from now on. Your recovery words and private keys stay the same.");
            return false;
        });
    }

    private static void Rename(OpenWallet w)
    {
        var box = new TextBox { Text = w.Info.Name, MaxLength = 24 };
        App.Shell.ShowDialog("Rename wallet", new StackPanel { Children = { box } }, "Rename", async () =>
        {
            if (box.Text.Trim() != w.Info.Name) await S.Service!.RenameAsync(w, box.Text);
            App.Shell.Go("Settings");
            return false;
        });
        box.SelectAll();
    }

    private void ShowWords(OpenWallet w)
    {
        if (S.Vault is not { } vault) return;
        var entropy = vault.Entropy(w.Info);
        var grid = new WordGrid();
        grid.Show(RecoveryWords.FromEntropy(entropy));
        CryptographicOperations.ZeroMemory(entropy);
        var close = Press("Hide words", () => App.Shell.Go("Settings"));
        close.Style = (Style)FindResource("Primary");
        close.HorizontalAlignment = HorizontalAlignment.Left;
        close.Margin = new Thickness(0, 12, 0, 0);
        Content = new StackPanel { Margin = new Thickness(34, 26, 26, 20), Children = { new TextBlock { Text = $"{w.Info.WordCount} words of {w.Info.Name}", Style = (Style)FindResource("H1") }, grid, close } };
    }
}
