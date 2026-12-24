// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// Miner/LockPage.xaml.cs is the same page for Windows: change both.

using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Bitgem.Wallet;

namespace Bitgem.Miner;

/// <summary>The app password, as in Bitgem Wallet. Mining and signing go on behind it.</summary>
public partial class LockPage : UserControl
{
    private static MainWindow Host => App.Window!;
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
        ServerForm.IsVisible = _step == Step.NoVps;
        Form.IsVisible = _step != Step.NoVps;
        if (_step == Step.NoVps)
        {
            DeleteButton.IsVisible = false;
            ServerError.IsVisible = false;
            Dispatcher.UIThread.Post(() => Server.Focus(), DispatcherPriority.Input);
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
        Explain.IsVisible = _step != Step.Password;
        OldPart.IsVisible = _step == Step.Password;
        NewPart.IsVisible = (first || _change);
        NewLabel.Text = first ? "Password" : "New password";
        Ok.Content = _step == Step.Waiting ? "Change address" : first ? "Continue" : _change ? "Change password" : "Unlock";
        Ok.IsVisible = _step != Step.Waiting || App.Vps.Problem is not null;
        Links.IsVisible = _step == Step.Password && !_change;
        BackLink.IsVisible = _change;
        DeleteButton.IsVisible = !_change && (!App.Far || _step is Step.Password or Step.Waiting);
        DeleteButton.Content = _step == Step.Waiting ? "Forget this VPS" : first ? "Delete app data" : "Forgot password? Delete app data";
        Clear();
        Error.Text = "";
        Error.IsVisible = false;
        Tell();
        if (_step == Step.Waiting) return;
        var field = first ? First : Password;
        Dispatcher.UIThread.Post(() => field.Focus(), DispatcherPriority.Input);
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
            if (App.Vps.Problem is not null) Ok.IsVisible = true;
        }
        var (mines, signs) = (App.Mining.Wanted, App.Validator.Works);
        GoesOn.Text = mines && signs ? "Mining and signing go on while the app is locked." : mines ? "Mining goes on while the app is locked." : signs ? "Signing goes on while the app is locked." : "";
    }

    private void Clear() { Password.Text = ""; First.Text = ""; Second.Text = ""; }

    // ---- The first page of Bitgem Miner VPS ----

    private CancellationTokenSource? _connecting;

    private async void Connect(object? sender, RoutedEventArgs e) => await ConnectAsync();

    /// <summary>Signs in to the server and installs the engine there. The button says what goes on.</summary>
    internal async Task ConnectAsync()
    {
        if (_connecting is not null) return;
        using var stop = _connecting = new CancellationTokenSource();
        ServerError.Text = ""; ServerError.IsVisible = ServerError.Text?.Length > 0;
        (ServerFields.IsEnabled, ConnectButton.IsEnabled) = (false, false);
        try
        {
            await App.Vps.ConnectAsync(Server.Text ?? "", User.Text ?? "", ServerPassword.Text ?? "", KeyFile.Text ?? "", t => Dispatcher.UIThread.Post(() => { if (_connecting is not null) ConnectButton.Content = t; }), stop.Token);
            (Server.Text, User.Text, KeyFile.Text) = ("", App.Vps.Data.OwnKey ? App.Vps.KeyUser : "root", "");
        ShowKey();
            ServerPassword.Text = "";
        }
        catch (OperationCanceledException) { }
        catch (Exception x) when (x is WalletException or System.Net.Http.HttpRequestException or IOException or UnauthorizedAccessException) { ServerError.Text = x.Message; ServerError.IsVisible = ServerError.Text?.Length > 0; }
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
        PasswordPart.IsVisible = key is null;
        KeyPart.IsVisible = key is not null;
        FilePart.IsVisible = KeyFile.Text?.Length > 0;
        OwnKeyText.Text = key ?? "";
        KeyPlace.Text = $"The key file is {App.Vps.KeyPath}";
    }

    private void UserChanged(object? sender, TextChangedEventArgs e) { if (KeyPart is { IsVisible: true }) OwnKeyText.Text = App.Vps.KeyFor(User.Text ?? "") ?? ""; }
    private async void CreateKey(object? sender, RoutedEventArgs e) => await MakeKeyAsync(false);
    private async void NewKey(object? sender, RoutedEventArgs e)
    {
        if (await Host.AskAsync("Make a new SSH key?", "The key that is shown now is replaced and cannot be brought back. A server that has it refuses this app until you paste the new key there.", "Make a new key")) await MakeKeyAsync(true);
    }

    internal async Task MakeKeyAsync(bool another)
    {
        ServerError.Text = ""; ServerError.IsVisible = ServerError.Text?.Length > 0;
        ServerFields.IsEnabled = false;
        try
        {
            await App.Vps.CreateKeyAsync(User.Text ?? "", another);
            User.Text = App.Vps.KeyUser;
            KeyFile.Text = "";
            ServerPassword.Text = "";
        }
        catch (Exception x) when (x is WalletException or IOException or UnauthorizedAccessException) { ServerError.Text = x.Message; ServerError.IsVisible = ServerError.Text?.Length > 0; }
        finally { ServerFields.IsEnabled = true; }
        ShowKey();
    }

    private void OpenKeyFolder(object? sender, RoutedEventArgs e) => MainWindow.OpenKeyFolder();

    private async void CopyKey(object? sender, RoutedEventArgs e)
    {
        if (Host.Clipboard is not { } c) return;
        await c.SetTextAsync(OwnKeyText.Text ?? "");
        try { App.Vps.KeepUser(User.Text ?? ""); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        CopyKeyButton.Content = "Copied";
        await Task.Delay(1500);
        CopyKeyButton.Content = "Copy";
    }

    internal void LeaveKey(object? sender, RoutedEventArgs e)
    {
        try { App.Vps.LeaveKey(); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        User.Text = "root";
        ServerError.Text = ""; ServerError.IsVisible = ServerError.Text?.Length > 0;
        ShowKey();
    }

    private void ClearKey(object? sender, RoutedEventArgs e) { KeyFile.Text = ""; ShowKey(); }

    /// <summary>Stops connecting. Before that it empties the fields.</summary>
    private void CancelConnect(object? sender, RoutedEventArgs e)
    {
        if (_connecting is { } c) { c.Cancel(); return; }
        (Server.Text, User.Text, KeyFile.Text) = ("", App.Vps.Data.OwnKey ? App.Vps.KeyUser : "root", "");
        ShowKey();
        ServerPassword.Text = "";
        ServerError.Text = ""; ServerError.IsVisible = ServerError.Text?.Length > 0;
    }

    private async void ChooseKey(object? sender, RoutedEventArgs e)
    {
        var found = await Host.StorageProvider.OpenFilePickerAsync(new() { Title = "SSH key file" });
        if (found.Count > 0 && Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(found[0]) is { } path) KeyFile.Text = path;
        ShowKey();
    }

    /// <summary>For the test of the window.</summary>
    internal async Task<string?> ConnectAsync(string server, string user, string password)
    {
        (Server.Text, User.Text, ServerPassword.Text) = (server, user, password);
        await ConnectAsync();
        return ServerError.Text;
    }

    private async void Continue(object? sender, RoutedEventArgs e) => await ContinueAsync();

    private async Task ContinueAsync()
    {
        if (_step == Step.Waiting) { await new VpsPopup(Host, App.Vps).ChangeAddressAsync(); Open(); return; }
        Error.Text = "";
        Error.IsVisible = false;
        var (old, first, second) = (Password.Text ?? "", First.Text ?? "", Second.Text ?? "");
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
            Error.IsVisible = true;
            Form.IsEnabled = true;
            if (!set && !change) { Password.Text = ""; Password.Focus(); }
        }
        finally { Form.IsEnabled = true; }
    }

    private void Change(object? sender, RoutedEventArgs e) => Open(change: true);
    private void Back(object? sender, RoutedEventArgs e) => Open();

    /// <summary>The way back in for somebody who forgot the password: everything starts again, as after the installation. With a VPS, signing in to that is enough.</summary>
    private async void DeleteData(object? sender, RoutedEventArgs e)
    {
        if (App.Far) { var ask = new VpsPopup(Host, App.Vps); await (_step == Step.Waiting ? ask.LeaveAsync() : ask.ForgotAsync()); Tell(); return; }
        if (!await Host.AskAsync("Delete app data?", "This deletes the app password, your GEM address, the settings, the list of blocks and the log. Mining stops. Your coins are in your wallet and stay there. The Tor choice and a validator key on this PC are kept.", "Delete")) return;
        try { DeleteNow(); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { Error.Text = x.Message; Error.IsVisible = true; }
    }

    internal void DeleteNow()
    {
        // The password goes last: nobody gets to an address that is still there.
        Host.ResetApp();
        App.Lock.Forget();
        Open();
    }

    /// <summary>For the test of the window: goes through the page as a person does.</summary>
    internal Task FillAsync(string password)
    {
        Password.Text = First.Text = Second.Text = password;
        return ContinueAsync();
    }
}
