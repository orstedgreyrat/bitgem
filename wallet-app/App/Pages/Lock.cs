// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Bitgem.Wallet.App.Pages;

public partial class UnlockPage : UserControl
{
    public UnlockPage()
    {
        InitializeComponent();
        Loaded += (_, _) => FocusPassword();
    }

    private void FocusPassword() => Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Password.Focus());

    private async void Unlock(object sender, RoutedEventArgs e)
    {
        Error.Text = "";
        IsEnabled = false;
        try
        {
            await App.Session.UnlockAsync(Password.Password);
            App.Shell.Go("Home");
            // The balance follows by itself; do not wait for the node here.
            await App.Session.RefreshAsync();
        }
        catch (Exception x) when (x is WalletException or IOException or UnauthorizedAccessException)
        {
            Error.Text = x.Message;
            IsEnabled = true;
            FocusPassword();
        }
        finally { Password.Clear(); }
    }

    private void Forgot(object sender, RoutedEventArgs e) => App.Shell.ShowDialog("Start with a new password?",
        new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "You choose a new password, and then restore each wallet with its recovery words or private key. A wallet without them cannot be opened again without the old password.\n\nThe locked file stays on this computer, in case you remember the password." },
        "Start again", () => { App.Session.SetVaultAside(); App.Shell.Go("Lock"); return Task.FromResult(false); });
}

public partial class SetupPage : UserControl
{
    public SetupPage()
    {
        InitializeComponent();
        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () => First.Focus());
    }

    private async void Continue(object sender, RoutedEventArgs e)
    {
        Error.Text = "";
        try
        {
            if (First.Password != Second.Password) throw new WalletException("The two passwords are not the same.");
            IsEnabled = false;
            await App.Session.CreateVaultAsync(First.Password);
            App.Shell.Go("Wallets");
        }
        catch (Exception x) when (x is WalletException or IOException or UnauthorizedAccessException)
        {
            Error.Text = x.Message;
            IsEnabled = true;
        }
    }
}
