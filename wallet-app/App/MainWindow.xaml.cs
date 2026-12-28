// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Bitgem.Wallet.App.Pages;
using Microsoft.Win32;

namespace Bitgem.Wallet.App;

/// <summary>A page that shows live data.</summary>
public interface IRefresh { void Refresh(); }

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly Dictionary<string, Button> _nav = [];
    private DateTime _lastInput = DateTime.UtcNow;
    private Point _lastMouse;
    private bool _closed, _refreshing;
    private Action? _cancel;
    private static Session S => App.Session;

    public MainWindow()
    {
        InitializeComponent();
        var pages = new[] { ("Home", NavTop), ("Send", NavTop), ("Receive", NavTop), ("Activity", NavTop), ("Contracts", NavTop), ("Stake", NavTop), ("Wallets", NavTop), ("Settings", NavBottom), ("Lock", NavBottom) };
        foreach (var (p, where) in pages)
        {
            var b = new Button { Style = (Style)FindResource("Nav") };
            Label(b, p, p, 12);
            b.Click += (_, _) => Go(p);
            where.Children.Add(b);
            _nav[p] = b;
        }
        S.Changed += Refresh;
        InputManager.Current.PreProcessInput += (_, e) =>
        {
            // WPF also reports a mouse that does not move, whenever the page changes under it.
            if (e.StagingItem.Input is MouseEventArgs and not (MouseButtonEventArgs or MouseWheelEventArgs))
            {
                var at = Mouse.GetPosition(this);
                if (at == _lastMouse) return;
                _lastMouse = at;
            }
            else if (e.StagingItem.Input is not (KeyEventArgs or MouseEventArgs)) return;
            _lastInput = DateTime.UtcNow;
        };
        SystemEvents.SessionSwitch += (_, e) => { if (e.Reason == SessionSwitchReason.SessionLock) Dispatcher.BeginInvoke(() => Go("Lock")); };
        StateChanged += (_, _) => Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : default;
        _timer.Tick += async (_, _) =>
        {
            if (S.Vault is not null && S.Settings.LockAfter > 0 && DateTime.UtcNow - _lastInput > TimeSpan.FromMinutes(S.Settings.LockAfter)) { Go("Lock"); return; }
            _ = S.RefreshCoinsAsync();
            if (_refreshing) return;
            _refreshing = true;
            try { await S.RefreshAsync(); } finally { _refreshing = false; }
        };
        _timer.Start();
        Go("Lock");
    }

    /// <summary>Give a button an icon and a text, which screen readers can read too.</summary>
    public static void Label(Button b, string icon, string text, double gap = 8)
    {
        b.Content = IconText(icon, text, gap);
        System.Windows.Automation.AutomationProperties.SetName(b, text);
    }

    /// <summary>The Refresh button of a page: "Refreshing..." and not clickable while it runs.</summary>
    public static void ShowRefresh(Button b)
    {
        var text = S.Refreshing ? "Refreshing..." : "Refresh";
        if (b.IsEnabled == !S.Refreshing && b.Content is not null) return;
        Label(b, "Refresh", text, 6);
        b.IsEnabled = !S.Refreshing;
        b.ToolTip = "Ask the network for new balances now (F5)";
    }

    public static StackPanel IconText(string icon, string text, double gap = 8)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        p.Children.Add(new Path { Style = (Style)Application.Current.FindResource("Icon"), Data = (Geometry)Application.Current.FindResource("Icon" + icon), Margin = new Thickness(0, 0, gap, 0) });
        p.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        return p;
    }

    public void Go(string page)
    {
        CloseDialog();
        if (page == "Lock") S.Lock();
        else if (S.Service is not null && S.Current is null && page is not ("New" or "Restore" or "Wallets")) page = "Wallets";
        UserControl p = page switch
        {
            "Lock" => S.HasVault ? new UnlockPage() : new SetupPage(),
            "Home" => new HomePage(),
            "Send" => new SendPage(),
            "Receive" => new ReceivePage(),
            "Activity" => new ActivityPage(),
            "Contracts" => new ContractsPage(),
            "Stake" => new StakePage(),
            "Call" => new CallPage(),
            "Coin" => new CoinPage(),
            "Manage" => new ManagePage(),
            "Servers" => new ServersPage(),
            "Wallets" => new WalletsPage(),
            "New" => new NewWalletPage(),
            "Restore" => new RestorePage(),
            "Settings" => new SettingsPage(),
            "Keys" => new KeysPage(), // only after the password
            _ => throw new ArgumentException(page),
        };
        Side.Visibility = page == "Lock" ? Visibility.Collapsed : Visibility.Visible;
        const string Coins = "Home";
        foreach (var (name, b) in _nav) b.Tag = name == page || name == "Wallets" && (page is "New" or "Restore") || name == "Settings" && (page is "Keys" or "Servers") || name == Coins && (page is "Coin" or "Manage") || name == "Contracts" && page == "Call" ? "on" : null;
        Page.Content = p;
        Refresh();
    }

    public void Refresh()
    {
        Switch.Visibility = S.Current is null ? Visibility.Collapsed : Visibility.Visible;
        if (S.Current is { } w)
        {
            SwitchGem.Color = w.Info.Color;
            SwitchName.Text = w.Info.Name;
            SwitchBalance.Text = S.Balance(w);
        }
        foreach (var p in new[] { "Home", "Accounts", "Send", "Receive", "Activity" }) if (_nav.ContainsKey(p)) _nav[p].IsEnabled = S.Current is not null;
        _nav["Contracts"].Visibility = S.Current is { Info.HasGem: true } ? Visibility.Visible : Visibility.Collapsed;
        _nav["Stake"].Visibility = _nav["Contracts"].Visibility;
        StatusTitle.Text = S.StatusTitle;
        StatusDetail.Text = S.StatusDetail;
        (Page.Content as IRefresh)?.Refresh();
    }

    /// <summary>Show a question over the page. Escape and Cancel both close it.</summary>
    /// <param name="title">Empty when the body has its own heading.</param>
    /// <param name="footer">Something under the buttons, such as a third button.</param>
    /// <param name="primary">False when the yes button is not the main action of the window.</param>
    public void ShowDialog(string title, UIElement body, string yes, Func<Task<bool>> onYes, string? no = "Cancel", Action? onNo = null, double width = 430, UIElement? footer = null, bool primary = true)
    {
        DialogBox.Width = width;
        var error = new TextBlock { Style = (Style)FindResource("Error"), Margin = new Thickness(0, 12, 0, 0), Text = "" };
        var buttons = new Grid { Margin = new Thickness(0, 20, 0, 0) };
        var ok = new Button { Content = yes, IsDefault = primary };
        if (primary) ok.Style = (Style)FindResource("Primary");
        buttons.ColumnDefinitions.Add(new());
        buttons.ColumnDefinitions.Add(new());
        void Cancel() { CloseDialog(); onNo?.Invoke(); }
        if (no is not null)
        {
            var cancel = new Button { Content = no, Margin = new Thickness(0, 0, 5, 0) };
            cancel.Click += (_, _) => Cancel();
            buttons.Children.Add(cancel);
            ok.Margin = new Thickness(5, 0, 0, 0);
            Grid.SetColumn(ok, 1);
        }
        else Grid.SetColumnSpan(ok, 2);
        buttons.Children.Add(ok);
        ok.Click += async (_, _) =>
        {
            error.Text = "";
            buttons.IsEnabled = false;
            try { if (await onYes()) CloseDialog(); }
            catch (WalletException e) { error.Text = e.Message; }
            finally { buttons.IsEnabled = true; }
        };
        var all = new StackPanel { Children = { body, error, buttons } };
        if (footer is not null) all.Children.Add(footer);
        if (title.Length > 0) all.Children.Insert(0, new TextBlock { Text = title, Style = (Style)FindResource("H1"), FontSize = 22, Margin = new Thickness(0, 0, 0, 12) });
        Dialog.Content = all;
        _cancel = Cancel;
        Body.IsEnabled = false;
        Overlay.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (body is Panel p && p.Children.OfType<PasswordBox>().FirstOrDefault() is { } box) box.Focus(); else ok.Focus(); });
    }

    /// <summary>Show a list to choose from. The rows close it themselves.</summary>
    public void ShowList(string title, UIElement body)
    {
        DialogBox.Width = 430;
        var cancel = new Button { Content = "Cancel", Margin = new Thickness(0, 16, 0, 0) };
        cancel.Click += (_, _) => CloseDialog();
        Dialog.Content = new StackPanel { Children = { new TextBlock { Text = title, Style = (Style)FindResource("H1"), FontSize = 22, Margin = new Thickness(0, 0, 0, 12) }, body, cancel } };
        _cancel = CloseDialog;
        Body.IsEnabled = false;
        Overlay.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => cancel.Focus());
    }

    public void CloseDialog()
    {
        Overlay.Visibility = Visibility.Collapsed;
        Dialog.Content = null;
        _cancel = null;
        Body.IsEnabled = true;
    }

    public void Tell(string title, string text) => ShowDialog(title, new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, "OK", () => Task.FromResult(true), null);

    /// <summary>Ask for the app password and go on only when it is right.</summary>
    public void AskPassword(string title, string text, string yes, Action then)
    {
        var box = new PasswordBox();
        ShowDialog(title, new StackPanel { Children = { new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) }, new TextBlock { Text = "App password", Style = (Style)FindResource("Label") }, box } }, yes, async () =>
        {
            await CheckPasswordAsync(box.Password);
            _ = Dispatcher.BeginInvoke(then);
            return true;
        });
    }

    public static async Task CheckPasswordAsync(string password)
    {
        var v = S.Vault!;
        if (!await Task.Run(() => v.IsPassword(password))) throw new WalletException("The password is not correct.");
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _cancel is { } c && Dialog.Content is StackPanel p && p.Children[^1].IsEnabled) { e.Handled = true; c(); }
        if (e.Key == Key.F5 && S.Current is not null) { e.Handled = true; _ = S.RefreshAllAsync(); }
        base.OnPreviewKeyDown(e);
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closed) return;
        e.Cancel = true;
        if (!_timer.IsEnabled) return; // already closing
        _timer.Stop();
        // The node needs a moment to write its files. Do not keep the person waiting for it.
        Hide();
        try { await S.CloseAsync(); }
        finally { _closed = true; _ = Dispatcher.BeginInvoke(Close); }
    }

    private void Minimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
    private void ToWallets(object sender, RoutedEventArgs e) => Go("Wallets");
}
