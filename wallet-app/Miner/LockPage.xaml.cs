// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// MinerLinux/LockPage.axaml.cs is the same page for Avalonia: change both.

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Bitgem.Wallet;

namespace Bitgem.Miner;

/// <summary>The app password, as in Bitgem Wallet. Mining and signing go on behind it.</summary>
public partial class LockPage : UserControl
{
    private static MainWindow Host => (MainWindow)Application.Current.MainWindow;
    private bool _change;
    private Step _step;
    public LockPage() { InitializeComponent(); AppName.Text = App.Title; }

    private enum Step { NoVps, Waiting, First, Password }
    /// <summary>The password of Bitgem Miner VPS is on the VPS, so that has to be connected and answer first.</summary>
    private static Step Now => App.Far && !App.Vps.Known ? Step.NoVps : App.Far && !App.Vps.Connected ? Step.Waiting : App.Lock.Exists ? Step.Password : Step.First;

    /// <summary>Asks for the password, or for a new one when there is none yet.</summary>
    public void Open(bool change = false)
    {
        _step = Now;
        bool first = _step == Step.First;
        _change = change && _step == Step.Password;
        ServerForm.Visibility = _step == Step.NoVps ? Visibility.Visible : Visibility.Collapsed;
        Form.Visibility = _step != Step.NoVps ? Visibility.Visible : Visibility.Collapsed;
        if (_step == Step.NoVps)
        {
            DeleteButton.Visibility = Visibility.Collapsed;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Server.Focus());
            if (App.Vps.Data.OwnKey) User.Text = App.Vps.KeyUser;
            ShowKey();
            return;
        }
        Title.Text = _step switch { Step.Waiting => $"Connecting to {App.Vps.Name}", Step.First => "Choose an app password", _ => _change ? "Change the password" : "Unlock" };
        Explain.Text = _step switch
        {
            Step.Waiting => "",
            _ => App.Far ? "It is kept on your VPS and checked there. You type it each time the app opens." : "It locks Bitgem Miner on this computer. You type it each time the app opens. Nobody can reset it for you.",
        };
        Explain.Visibility = _step != Step.Password ? Visibility.Visible : Visibility.Collapsed;
        OldPart.Visibility = _step == Step.Password ? Visibility.Visible : Visibility.Collapsed;
        NewPart.Visibility = (first || _change) ? Visibility.Visible : Visibility.Collapsed;
        NewLabel.Text = first ? "Password" : "New password";
        Ok.Content = _step == Step.Waiting ? "Change address" : first ? "Continue" : _change ? "Change password" : "Unlock";
        Ok.Visibility = _step != Step.Waiting || App.Vps.Problem is not null ? Visibility.Visible : Visibility.Collapsed;
        Links.Visibility = _step == Step.Password && !_change ? Visibility.Visible : Visibility.Collapsed;
        BackLink.Visibility = _change ? Visibility.Visible : Visibility.Collapsed;
        DeleteButton.Visibility = !_change && (!App.Far || _step is Step.Password or Step.Waiting) ? Visibility.Visible : Visibility.Collapsed;
        DeleteButton.Content = _step == Step.Waiting ? "Forget this VPS" : first ? "Delete app data" : "Forgot password? Delete app data";
        Clear();
        Error.Text = "";
        Tell();
        if (_step == Step.Waiting) return;
        var field = first ? First : Password;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => field.Focus());
    }

    /// <summary>Says what goes on behind the lock.</summary>
    public void Tell()
    {
        if (_connecting is not null) return;
        if (_step != Now) { Open(); return; }
        if (_step == Step.Waiting)
        {
            Explain.Text = App.Vps.Problem ?? "One moment";
            // The provider may have given the VPS another address.
            if (App.Vps.Problem is not null) Ok.Visibility = Visibility.Visible;
        }
        var (mines, signs) = (App.Mining.Wanted, App.Validator.Works);
        GoesOn.Text = mines && signs ? "Mining and signing go on while the app is locked." : mines ? "Mining goes on while the app is locked." : signs ? "Signing goes on while the app is locked." : "";
    }

    private void Clear() { Password.Clear(); First.Clear(); Second.Clear(); }

    // ---- The first page of Bitgem Miner VPS ----

    private CancellationTokenSource? _connecting;

    private async void Connect(object sender, RoutedEventArgs e) => await ConnectAsync();

    /// <summary>Signs in to the server and installs the engine there. The button says what goes on.</summary>
    internal async Task ConnectAsync()
    {
        if (_connecting is not null) return;
        using var stop = _connecting = new CancellationTokenSource();
        ServerError.Text = "";
        (ServerFields.IsEnabled, ConnectButton.IsEnabled) = (false, false);
        try
        {
            await App.Vps.ConnectAsync(Server.Text ?? "", User.Text ?? "", ServerPassword.Password, KeyFile.Text ?? "", t => Dispatcher.BeginInvoke(() => { if (_connecting is not null) ConnectButton.Content = t; }), stop.Token);
            (Server.Text, User.Text, KeyFile.Text) = ("", App.Vps.Data.OwnKey ? App.Vps.KeyUser : "root", "");
            ShowKey();
            ServerPassword.Clear();
        }
        catch (OperationCanceledException) { }
        catch (Exception x) when (x is WalletException or System.Net.Http.HttpRequestException or IOException or UnauthorizedAccessException) { ServerError.Text = x.Message; }
        finally
        {
            _connecting = null;
            (ServerFields.IsEnabled, ConnectButton.IsEnabled, ConnectButton.Content) = (true, true, "Connect and install");
            Tell();
        }
    }

    // ---- The key that the app makes ----

    private void ShowKey()
    {
        var key = App.Vps.KeyFor(User.Text ?? "");
        PasswordPart.Visibility = key is null ? Visibility.Visible : Visibility.Collapsed;
        KeyPart.Visibility = key is not null ? Visibility.Visible : Visibility.Collapsed;
        FilePart.Visibility = KeyFile.Text?.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        OwnKeyText.Text = key ?? "";
        KeyPlace.Text = $"The key file is {App.Vps.KeyPath}";
    }

    private void UserChanged(object sender, TextChangedEventArgs e) { if (KeyPart is { IsVisible: true }) OwnKeyText.Text = App.Vps.KeyFor(User.Text ?? "") ?? ""; }
    private async void CreateKey(object sender, RoutedEventArgs e) => await MakeKeyAsync(false);
    private async void NewKey(object sender, RoutedEventArgs e)
    {
        if (await Host.AskAsync("Make a new SSH key?", "The key that is shown now is replaced and cannot be brought back. A server that has it refuses this app until you paste the new key there.", "Make a new key")) await MakeKeyAsync(true);
    }

    internal async Task MakeKeyAsync(bool another)
    {
        ServerError.Text = "";
        ServerFields.IsEnabled = false;
        try
        {
            await App.Vps.CreateKeyAsync(User.Text ?? "", another);
            User.Text = App.Vps.KeyUser;
            KeyFile.Text = "";
            ServerPassword.Clear();
        }
        catch (Exception x) when (x is WalletException or IOException or UnauthorizedAccessException) { ServerError.Text = x.Message; }
        finally { ServerFields.IsEnabled = true; }
        ShowKey();
    }

    private void OpenKeyFolder(object sender, RoutedEventArgs e) => MainWindow.OpenKeyFolder();

    private async void CopyKey(object sender, RoutedEventArgs e)
    {
        ServerError.Text = "";
        try { Clipboard.SetText(OwnKeyText.Text); }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // Another program holds the clipboard.
            OwnKeyText.Focus();
            OwnKeyText.SelectAll();
            ServerError.Text = "Windows did not let the app copy the key. Press Copy again, or press Ctrl+C now: the key is selected.";
            ServerError.BringIntoView();
            return;
        }
        try { App.Vps.KeepUser(User.Text ?? ""); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        CopyKeyButton.Content = "Copied";
        await Task.Delay(1500);
        CopyKeyButton.Content = "Copy";
    }

    private void LeaveKey(object sender, RoutedEventArgs e)
    {
        try { App.Vps.LeaveKey(); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        User.Text = "root";
        ServerError.Text = "";
        ShowKey();
    }

    private void ClearKey(object sender, RoutedEventArgs e) { KeyFile.Text = ""; ShowKey(); }

    /// <summary>Stops connecting. Before that it empties the fields.</summary>
    private void CancelConnect(object sender, RoutedEventArgs e)
    {
        if (_connecting is { } c) { c.Cancel(); return; }
        (Server.Text, User.Text, KeyFile.Text) = ("", App.Vps.Data.OwnKey ? App.Vps.KeyUser : "root", "");
        ShowKey();
        ServerPassword.Clear();
        ServerError.Text = "";
    }

    private void ChooseKey(object sender, RoutedEventArgs e)
    {
        var d = new Microsoft.Win32.OpenFileDialog { Title = "SSH key file" };
        if (d.ShowDialog(Host) == true) KeyFile.Text = d.FileName;
        ShowKey();
    }

    private async void Continue(object sender, RoutedEventArgs e) => await ContinueAsync();

    private async Task ContinueAsync()
    {
        if (_step == Step.Waiting) { await new VpsPopup(Host, App.Vps).ChangeAddressAsync(); Open(); return; }
        Error.Text = "";
        var (old, first, second) = (Password.Password, First.Password, Second.Password);
        bool set = !App.Lock.Exists, change = _change;
        Form.IsEnabled = false;
        try
        {
            if ((set || change) && first != second) throw new WalletException("The two passwords are not the same.");
            await (set || change ? App.Lock.SetAsync(old, first) : App.Lock.OpenAsync(old));
            Clear();
            Host.Unlocked();
        }
        catch (Exception x) when (x is WalletException or System.Net.Http.HttpRequestException or IOException or UnauthorizedAccessException)
        {
            Error.Text = x.Message;
            Form.IsEnabled = true;
            if (!set && !change) { Password.Clear(); Password.Focus(); }
        }
        finally { Form.IsEnabled = true; }
    }

    private void Change(object sender, RoutedEventArgs e) => Open(change: true);
    private void Back(object sender, RoutedEventArgs e) => Open();

    /// <summary>The way back in for somebody who forgot the password: everything starts again, as after the installation. With a VPS, signing in to that is enough.</summary>
    private async void DeleteData(object sender, RoutedEventArgs e)
    {
        if (App.Far) { var ask = new VpsPopup(Host, App.Vps); await (_step == Step.Waiting ? ask.LeaveAsync() : ask.ForgotAsync()); Tell(); return; }
        if (!await Host.AskAsync("Delete app data?", "This deletes the app password, your GEM address, the settings, the list of blocks and the log. Mining stops. Your coins are in your wallet and stay there. The Tor choice and a validator key on this PC are kept.", "Delete")) return;
        try { DeleteNow(); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { Error.Text = x.Message; }
    }

    private void DeleteNow()
    {
        // The password goes last: nobody gets to an address that is still there.
        Host.ResetApp();
        App.Lock.Forget();
        Open();
    }
}
