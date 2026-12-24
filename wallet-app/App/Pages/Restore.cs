// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Bitgem.Wallet.App.Pages;

/// <summary>Bring a wallet back from its recovery words, or make one from a private key.</summary>
public partial class RestorePage : UserControl
{
    public RestorePage()
    {
        InitializeComponent();
        Kind.Add("Recovery words", "12 or 24 words, every network").Add("Private key", "One key, one address");
        Kind.Changed += () => { Secret.Clear(); ShowKind(); Secret.Focus(); };
        Kind2.Add(AddressKind.Gem, "Bitgem", "GEM").Add(AddressKind.Bitcoin, "Bitcoin", "BTC").Add(AddressKind.Evm, "Ethereum type", "ETH").Add(AddressKind.Solana, "Solana", "SOL").Add(AddressKind.Tron, "Tron", "TRX");
        Kind2.Changed += ShowKind;
        Color.SelectFree();
        WalletName.Text = App.Session.Vault!.Wallets.Count == 0 ? "Main wallet" : "";
        ShowKind();
        Unloaded += (_, _) => Secret.Clear();
        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Secret.Focus());
    }

    private bool IsKey => Kind.Selected == 1;
    private string KeyNetwork => Kind2.Selected;
    private byte[] ParseKey() => KeyNetwork switch { AddressKind.Bitcoin => BtcPrivateKey.Parse(Secret.Text, BitcoinService.Net), AddressKind.Solana => SolPrivateKey.Parse(Secret.Text), _ => PrivateKey.Parse(Secret.Text) };

    private void ShowKind()
    {
        SecretLabel.Text = IsKey ? "Private key" : "Recovery words";
        System.Windows.Automation.AutomationProperties.SetName(Secret, SecretLabel.Text);
        Secret.Height = IsKey ? KeyNetwork == AddressKind.Solana ? 62 : 44 : 82; // most keys are one line
        Secret.Tag = IsKey ? KeyNetwork == AddressKind.Solana ? "Paste the private key" : $"Paste the {(KeyNetwork == AddressKind.Bitcoin ? 52 : 64)} characters of the key" : "Type the words in order, with a space between them";
        Secret.FontFamily = (System.Windows.Media.FontFamily)FindResource(IsKey ? "Mono" : "Body");
        KeyNet.Visibility = OneAddress.Visibility = IsKey ? Visibility.Visible : Visibility.Collapsed;
        Ok.Content = IsKey ? "Import key" : "Restore wallet";
        Check();
    }

    private void Changed(object sender, TextChangedEventArgs e) => Check();

    private void Check()
    {
        Error.Text = "";
        if (IsKey) CheckKey(); else CountWords();
    }

    /// <summary>A mistyped key is a different key, not an error. The address shows whether it is the right one.</summary>
    private void CheckKey()
    {
        if (string.IsNullOrWhiteSpace(Secret.Text)) { Hint.Text = "The address of the key is shown here, so that you can check it."; return; }
        var key = Array.Empty<byte>();
        try
        {
            key = ParseKey();
            using var tree = new KeyTree(key, true);
            Hint.Text = $"Address of this key: {(KeyNetwork switch { AddressKind.Gem => tree.Address(0, 0, Session.Net), AddressKind.Bitcoin => BtcAddress.FromKey(key, BitcoinService.Net), var kind => WalletService.AddressOf(kind, key) })}";
        }
        catch (WalletException x) { Hint.Text = x.Message; }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private void CountWords()
    {
        var typed = Secret.Text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // The last word can still be half typed.
        var half = Secret.Text.Length > 0 && !char.IsWhiteSpace(Secret.Text[^1]);
        var wrong = typed.Take(half ? typed.Length - 1 : typed.Length).FirstOrDefault(w => !RecoveryWords.List.Contains(w));
        Hint.Text = wrong is not null ? $"\"{wrong}\" is not in the word list. Check the spelling." : typed.Length == 0 ? "12 or 24 words" : typed.Length <= 12 ? $"{typed.Length} of 12 or 24 words" : $"{typed.Length} of 24 words";
    }

    private async void Restore(object sender, RoutedEventArgs e)
    {
        Error.Text = "";
        var secret = Array.Empty<byte>();
        try
        {
            secret = IsKey ? ParseKey() : RecoveryWords.ToEntropy(Secret.Text);
            if (IsKey) App.Session.ImportKey(WalletName.Text, Color.Selected, secret, KeyNetwork);
            else App.Session.AddWallet(WalletName.Text, Color.Selected, secret, true);
        }
        catch (Exception x) when (x is WalletException or IOException or UnauthorizedAccessException) { Error.Text = x.Message; return; }
        finally { CryptographicOperations.ZeroMemory(secret); }
        App.Shell.Go("Home");
        await App.Session.RefreshAsync();
    }

    private void Cancel(object sender, RoutedEventArgs e) => App.Shell.Go("Wallets");
}
