// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Bitgem.Wallet.App.Pages;

public partial class NewWalletPage : UserControl
{
    private byte[] _entropy = [];
    private string[] _words = [];
    private readonly List<(int Number, TextBox Box)> _checks = [];

    public NewWalletPage()
    {
        InitializeComponent();
        WalletName.Text = App.Session.Vault!.Wallets.Count == 0 ? "Main wallet" : "";
        Color.SelectFree();
        Length.Add("24 words", "Strongest, recommended").Add("12 words", "Shorter, less strong");
        Length.Changed += () =>
        {
            Create.Content = $"Create {WordCount} words";
            CryptographicOperations.ZeroMemory(_entropy);
            _entropy = [];
        };
        Unloaded += (_, _) => { CryptographicOperations.ZeroMemory(_entropy); _words = []; };
        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { WalletName.Focus(); WalletName.SelectAll(); });
    }

    private int WordCount => Length.Selected == 0 ? 24 : 12;

    private void Step(int n)
    {
        Step1.Visibility = n == 1 ? Visibility.Visible : Visibility.Collapsed;
        Step2.Visibility = n == 2 ? Visibility.Visible : Visibility.Collapsed;
        Step3.Visibility = n == 3 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToWords(object sender, RoutedEventArgs e)
    {
        try { WalletName.Text = App.Session.Vault!.CheckName(WalletName.Text); }
        catch (WalletException x) { Error1.Text = x.Message; return; }
        Error1.Text = "";
        if (_entropy.Length == 0)
        {
            _entropy = RandomNumberGenerator.GetBytes(WordCount * 4 / 3);
            _words = RecoveryWords.FromEntropy(_entropy);
            Words.Show(_words);
            WriteDown.Text = $"Write down these {WordCount} words";
        }
        Step(2);
    }

    private void ToCheck(object sender, RoutedEventArgs e)
    {
        Checks.Children.Clear();
        _checks.Clear();
        Error3.Text = "";
        // One word from each part of the list, different every time.
        for (int part = 0; part < 3; part++)
        {
            int n = part * WordCount / 3 + RandomNumberGenerator.GetInt32(WordCount / 3) + 1;
            var box = new TextBox { Margin = new Thickness(0, 0, 0, 16), MaxLength = 12 };
            AutomationProperties.SetName(box, $"Word {n}");
            Checks.Children.Add(new TextBlock { Text = $"Word {n}", Style = (Style)FindResource("Label") });
            Checks.Children.Add(box);
            _checks.Add((n, box));
        }
        Step(3);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => _checks[0].Box.Focus());
    }

    private async void Finish(object sender, RoutedEventArgs e)
    {
        foreach (var (n, box) in _checks)
        {
            if (box.Text.Trim().Equals(_words[n - 1], StringComparison.OrdinalIgnoreCase)) continue;
            Error3.Text = $"Word {n} is not right. Look at your paper, or show the words again.";
            box.Focus();
            return;
        }
        try { App.Session.AddWallet(WalletName.Text, Color.Selected, _entropy, false); }
        catch (Exception x) when (x is WalletException or IOException or UnauthorizedAccessException) { Error3.Text = x.Message; return; }
        App.Shell.Go("Home");
        await App.Session.RefreshAsync();
    }

    private void ToName(object sender, RoutedEventArgs e) => Step(1);
    private void ToWordsAgain(object sender, RoutedEventArgs e) => Step(2);
    private void Cancel(object sender, RoutedEventArgs e) => App.Shell.Go("Wallets");
}
