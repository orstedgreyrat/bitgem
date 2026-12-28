// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Bitgem.Wallet;
using Microsoft.Win32;

namespace Bitgem.Miner;

/// <summary>One line in the list of blocks.</summary>
public sealed record BlockRow(string Title, string Detail, string Value, bool Counts);

/// <summary>One line in the mining log.</summary>
public sealed record LogRow(string Time, string Text, bool Good);

public partial class MainWindow : Window, IPopup
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(400) }, _shine = new() { Interval = TimeSpan.FromSeconds(1) };
    private LogLine? _logTop;
    private int _found = -1;
    private List<PoolRow> _pools = [];
    private List<BlockRow> _rows = [], _shareRows = [];
    private bool _filling, _closing, _closed, _awake;
    /// <summary>The last measured speed, for the average while nothing is mined.</summary>
    private (double Speed, int Threads) _known;
    private static MiningService M => App.Mining;

    public MainWindow()
    {
        _filling = true;
        InitializeComponent();
        // Smaller screens get a smaller window, the log takes what is left.
        var room = SystemParameters.WorkArea.Height;
        if (Height > room) (MinHeight, Height) = (Math.Min(MinHeight, room), room);
        _shine.Tick += (_, _) => Shine();
        Threads.Maximum = M.Cores;
        Title = App.Title;
        TitleText.Text = App.Title;
        VpsCard.Visibility = App.Far ? Visibility.Visible : Visibility.Collapsed;
        HereRows.Visibility = !App.Far ? Visibility.Visible : Visibility.Collapsed;
        if (App.Far)
        {
            App.Vps.Arrived += () => Dispatcher.BeginInvoke(ShowEngine);
            App.Vps.MustUnlock += () => Dispatcher.BeginInvoke(Lock);
        }
        Threads.Value = M.ThreadsOf(Page);
        Battery.IsChecked = M.Data.PauseOnBattery;
        Autostart.IsChecked = Bitgem.Miner.Autostart.On;
        HalfSlot.Child = ValidatorPart.TakeHalf();
        _filling = false;
        Autostart.Flipped += () => SetAutostart(Autostart.IsChecked == true);
        Battery.Flipped += () => { M.Data.PauseOnBattery = Battery.IsChecked == true; M.Save(); };
        // The practice network stays on this computer, so it has no use for Tor.
        TorRow.Visibility = App.Net.Practice ? Visibility.Collapsed : Visibility.Visible;
        TorSwitch.IsChecked = M.Tor;
        TorSwitch.Flipped += FlipTor;
        // Tor stays wanted: without it nothing connects, rather than connecting without it.
        TorHint.Text = TorText;
        App.Tor.Country = M.Data.TorCountry;
        FillCountries([]);
        Country.SelectionChanged += CountryChanged;
        foreach (var (minutes, text) in new[] { (0, "Off"), (10, "Every 10 minutes"), (30, "Every 30 minutes"), (60, "Every hour") })
            NewExit.Items.Add(new ComboBoxItem { Content = text, Tag = minutes });
        NewExit.SelectedItem = NewExit.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (int)i.Tag == M.Data.TorNewExitMinutes) ?? NewExit.Items[0];
        NewExit.SelectionChanged += (_, _) => { if (NewExit.SelectedItem is ComboBoxItem { Tag: int m }) { M.Data.TorNewExitMinutes = m; M.Save(); _newExitAt = DateTime.UtcNow; } };
        _exitTimer.Tick += async (_, _) => await ShowExitAsync();
        _exitTimer.Start();
        if (M.Tor && !App.Net.Practice) Loaded += async (_, _) => { if (await EnsureTorAsync(ask: false)) { await CheckTorUpdateAsync(); await LoadCountriesAsync(); } else TorHint.Text = "Tor is not running, so nothing connects. Turn this off and on again to set Tor up."; };
        ShowTorParts();
        StateChanged += (_, _) => Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : default;
        Warning.Visibility = App.Net.Practice ? Visibility.Visible : Visibility.Collapsed;
        NetName.Text = App.Net.Practice ? "Practice network" : "Bitgem network";
        if (M.Mode == MineMode.Pool) Open(Tab.Pool);
        ShowThreads();
        ShowAddress();
        _timer.Tick += (_, _) => { Refresh(); LockWhenIdle(); };
        // As in Bitgem Wallet: a mouse that does not move is no use of the app.
        Point lastMouse = default;
        InputManager.Current.PostProcessInput += (_, e) =>
        {
            if (e.StagingItem.Input is MouseEventArgs and not (MouseButtonEventArgs or MouseWheelEventArgs))
            {
                var at = Mouse.GetPosition(this);
                if (at == lastMouse) return;
                lastMouse = at;
            }
            else if (e.StagingItem.Input is not (KeyEventArgs or MouseEventArgs)) return;
            _lastInput = DateTime.UtcNow;
        };
        SystemEvents.SessionSwitch += (_, e) => { if (e.Reason == SessionSwitchReason.SessionLock) Dispatcher.BeginInvoke(Lock); };
        Lock();
        _timer.Start();
        Refresh();
    }

    private void Refresh()
    {
        var state = M.State;
        var page = Page;
        // The validator page shows whatever this computer mines in; the other pages only show their own.
        var together = page == MineMode.Validator ? M.InPool : page is MineMode.Together or MineMode.Pool;
        var pool = page == MineMode.Validator || M.Mode == page ? M.View : null;
        var choose = page == MineMode.Pool && M.Data.Pool is null;
        AloneButton.Tag = _tab == Tab.Mine && !together ? "on" : null;
        TogetherButton.Tag = _tab == Tab.Mine && together ? "on" : null;
        PoolButton.Tag = _tab == Tab.Pool ? "on" : null;
        ValidatorButton.Tag = _tab == Tab.Validator ? "on" : null;
        LogButton.Tag = _tab == Tab.Log ? "on" : null;
        SettingsButton.Tag = _tab == Tab.Settings ? "on" : null;
        var window = Span(M.PoolRules.Window * M.PoolRules.ShareSeconds);
        PageTitle.Text = _tab == Tab.Validator ? "Validator" : _tab == Tab.Pool ? "Mine pool" : together ? "Mine together" : "Mine alone";
        ModeHint.Text = _tab == Tab.Validator ? $"Lock GEM and sign blocks on {M.Place} while it mines." : _tab == Tab.Pool ? PoolLook.PoolHint(M) : together ? "No server, no fee. Rewards go straight from each block to every member." : "The whole reward of a block is yours, but when it comes is luck.";
        if (_tab == Tab.Validator) ValidatorPart.Refresh();
        M.Browsing = _tab == Tab.Pool;
        if (_tab == Tab.Pool)
        {
            var pools = PoolLook.Rows(M);
            if (!pools.SequenceEqual(_pools)) Pools.ItemsSource = _pools = pools;
            PoolsNone.Text = PoolLook.NoPools;
            PoolsNone.Visibility = pools.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        var ready = M.Data.Address.Length > 0;
        var speed = state == MiningState.Mining ? M.Speed : 0;
        if (speed > 0) _known = (speed, M.Threads);
        (StateText.Text, Big.Text, Unit.Text) = state switch
        {
            MiningState.Preparing => ("Getting ready", M.Percent.ToString(), "%"),
            MiningState.Mining => ($"Mining {(together ? "together " : "")}for {(int)M.Elapsed.TotalHours:00}:{M.Elapsed:mm\\:ss}" + (pool is null ? "" : OtherMembers(pool.Others)), speed.ToString("N0"), "H/s"),
            MiningState.Battery => ("Paused, because the computer runs on battery", "0", "H/s"),
            MiningState.Waiting => (M.Problem ?? "Waiting for the Bitgem node", "0", "H/s"),
            MiningState.Resting => ($"Resting, back in {(M.RestLeft > 60 ? $"{Math.Ceiling(M.RestLeft / 60):0} min" : $"{Math.Ceiling(M.RestLeft):0} s")}", "0", "H/s"),
            _ => (M.Problem ?? (!ready ? "Add your GEM address to start" : choose ? "Join a pool below to start" : "Not mining"), "0", "H/s"),
        };
        if (choose && state == MiningState.Mining) StateText.Text = "Mining, but not in a pool. Join one below";
        SideSpeed.Text = $"{speed:N0} H/s";
        var signs = App.Validator.State == ValidatorState.Active;
        MinePage.IsEnabled = M.Linked;
        Cpu.Show(M);
        if (_tab == Tab.Settings) ShowPlace();
        SideState.Text = state switch
        {
            MiningState.Preparing => $"Getting ready · {M.Percent}%",
            MiningState.Mining => signs ? "Mining and signing" : M.Mode == MineMode.Pool ? "Mining in a pool" : M.InPool ? "Mining together" : "Mining",
            MiningState.Battery => "Paused on battery",
            MiningState.Waiting => "Waiting for the node",
            MiningState.Resting => "Resting",
            _ => signs ? "Signing, not mining" : "Not mining",
        };
        if (M.Remote) SideState.Text = !M.Linked ? "VPS not connected" : state is MiningState.Mining or MiningState.Off ? $"{SideState.Text} on VPS" : SideState.Text;
        SideDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, state == MiningState.Mining ? "Brand" : "Mute");
        Shade.Visibility = state is MiningState.Battery or MiningState.Waiting or MiningState.Resting || !ready ? Visibility.Visible : Visibility.Collapsed;
        Dot.Opacity = state == MiningState.Mining && DateTime.Now.Millisecond >= 500 ? 0.4 : 1;
        StartStop.Content = state == MiningState.Off ? "Start mining" : "Stop mining";
        StartStop.IsEnabled = ready && (!choose || state != MiningState.Off);
        Bar.Visibility = state == MiningState.Preparing ? Visibility.Visible : Visibility.Collapsed;
        BarFill.Width = Bar.Width * M.Percent / 100;
        var sample = M.Sample;
        Sample.Text = sample is { } s ? $"Trying nonce {s.Nonce:N0} · 0x{s.Result[..4]}…{s.Result[^4..]}" : "";
        Sample.Visibility = sample is null ? Visibility.Collapsed : Visibility.Visible;
        if (state == MiningState.Mining != _shine.IsEnabled)
        {
            _shine.IsEnabled = state == MiningState.Mining;
            if (!_shine.IsEnabled) { Glint.BeginAnimation(OpacityProperty, null); Glint.Opacity = 0; }
        }

        var blocks = M.BlocksOf(page == MineMode.Validator && M.Mode is MineMode.Together or MineMode.Pool ? M.Mode : page);
        var earned = blocks.Where(b => b.Counts).Sum(b => b.Reward);
        var showEarned = state == MiningState.Mining || state == MiningState.Off && earned > 0;
        SideText.Text = showEarned ? (together ? "Earned together" : "Earned here") : state switch
        {
            MiningState.Battery => "Goes on when it is plugged in",
            MiningState.Preparing => "Fills 2.3 GB of memory",
            MiningState.Waiting or MiningState.Resting => "Goes on by itself",
            _ => "Needs 2.5 GB of free memory",
        };
        Earned.Text = $"{Gem(earned)} GEM";
        Earned.Visibility = showEarned ? Visibility.Visible : Visibility.Collapsed;

        var mine = M.Work > 0 && _known.Speed > 0 ? M.Work / (_known.Speed * M.Threads / _known.Threads) : 0;
        var shares = pool?.Newest ?? [];
        if (together)
        {
            (AverageLabel.Text, RewardLabel.Text, PartLabel.Text) = ($"Your shares, last {window}", "Pool speed, last 10 min", "Your part of each pool block");
            Average.Text = pool is null ? "Measured while mining" : $"{pool.Count}" + (mine > 0 ? $" · next in about {Span(mine)}" : "");
            var all = pool?.Speed ?? 0;
            Reward.Text = all <= 0 ? "-" : Hashes(all) + (App.Net.Practice ? $" · {(M.Remote ? M.Place : "this computer")}" : $" · {Percent(all / Math.Max(all, M.NetworkSpeed))} of network");
            var part = pool?.Part ?? 0;
            Part.Text = pool is null ? "0%" : $"{Percent(part)} · ≈ {Gem((long)(M.Reward * part))} GEM";
        }
        else
        {
            (AverageLabel.Text, RewardLabel.Text, PartLabel.Text) = ("A block takes you, on average", "Reward per block", "Your part of the network");
            Average.Text = mine > 0 ? Span(mine) : "Measured while mining";
            Reward.Text = M.Reward > 0 ? $"{Amount.Short(M.Reward)} GEM" : "-";
            Part.Text = speed == 0 || M.NetworkSpeed == 0 ? "0%" : App.Net.Practice ? "100%, only you" : Percent(speed / Math.Max(speed, M.NetworkSpeed));
        }
        SharesPart.Visibility = together ? Visibility.Visible : Visibility.Collapsed;
        // The newest two; how many there are in all is in the figures above.
        var shareRows = shares.Select(s => new BlockRow($"Share {s.Height:N0}", (s.Uncle ? "Uncle, counts" : "Counts") + $" until about {DateTimeOffset.FromUnixTimeSeconds(s.Time + M.PoolRules.Window * M.PoolRules.ShareSeconds).ToLocalTime():HH:mm}", s.Uncle ? "80%" : "100%", true)).ToList();
        if (!shareRows.SequenceEqual(_shareRows)) Shares.ItemsSource = _shareRows = shareRows;
        SharesNone.Text = mine > 0 ? $"None yet. At your speed a share takes about {Span(mine)}." : "None yet. Each share counts for " + window + ".";
        SharesNone.Visibility = shareRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BlocksTitle.Text = together ? "Pool blocks that paid you" : "Blocks you found";
        None.Text = together ? $"None yet. A pool block pays every member with a share in the last {window}." : "None yet. Finding a block is luck: it can come much sooner or much later than the average.";
        NetName.Text = M.Remote ? $"VPS {App.Vps.Name}" : App.Net.Practice ? "Practice network" : "Bitgem network";
        NetState.Text = !M.Linked ? "Not connected" : M.Connected ? $"Block {M.Height:N0} · Connected" : "Starting the node";

        var rows = blocks.Select(b => new BlockRow($"Block {b.Height:N0}", b.Confirmations switch
        {
            < 0 => "Another block won",
            0 => "Not known to the node any more",
            var c when c > App.Net.Maturity => "Can be spent",
            _ => $"Can be spent in {App.Net.Maturity + 1 - b.Confirmations} block{(b.Confirmations == App.Net.Maturity ? "" : "s")}" + (App.Net.Practice ? "" : $", about {Span((App.Net.Maturity + 1 - b.Confirmations) * App.Net.BlockSeconds)}"),
        }, $"+ {Gem(b.Reward)} GEM", b.Counts)).ToList();
        if (!rows.SequenceEqual(_rows)) Blocks.ItemsSource = _rows = rows;
        var found = blocks.Count;
        if (_found >= 0 && found > _found) Flash.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 0, TimeSpan.FromSeconds(0.9)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
        _found = found;

        var log = M.Log;
        if (log.FirstOrDefault() != _logTop) { _logTop = log.FirstOrDefault(); LogLines.ItemsSource = log.Select(l => new LogRow(l.At.ToString("HH:mm:ss"), l.Text, l.Good)).ToList(); }
        None.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var works = !M.Remote && (M.Wanted || App.Validator.Works);
        if (_awake != works) App.KeepAwake(_awake = works);
    }

    /// <summary>One facet of the card lights up and fades, a new one every second.</summary>
    private void Shine()
    {
        Glint.Face = (Glint.Face + 1) % Glint.Faces;
        Glint.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 0.16, TimeSpan.FromSeconds(0.5)) { AutoReverse = true });
    }

    /// <summary>The log shows whole lines only, none cut in half at the bottom.</summary>
    private void FitLog(object sender, SizeChangedEventArgs e)
    {
        const double line = 22;
        LogNote.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var room = LogArea.ActualHeight - LogNote.DesiredSize.Height - 12 - 2;
        LogView.Height = Math.Max(1, Math.Floor(room / line)) * line;
    }

    private void CopyLog(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(string.Join(Environment.NewLine, M.Log.AsEnumerable().Reverse().Select(MiningService.Format))); } catch (ExternalException) { }
    }

    private void OpenLog(object sender, RoutedEventArgs e)
    {
        var file = M.LogToOpen();
        if (File.Exists(file)) Process.Start(new ProcessStartInfo(file) { UseShellExecute = true })?.Dispose();
    }

    /// <summary>Small parts of a pool block need more digits.</summary>
    private static string Gem(long v) => v > 0 && v < Amount.Coin ? (Math.Truncate(v / (decimal)Amount.Coin * 10000) / 10000).ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture) : Amount.Short(v);
    private static string Hashes(double h) => h >= 1e6 ? $"{h / 1e6:0.0} MH/s" : h >= 1e4 ? $"{h / 1e3:0.0} kH/s" : $"{h:N0} H/s";

    // The list of blocks changes with the mode; that is no new block, so no flash.
    private void ChooseAlone(object sender, RoutedEventArgs e) { M.SetMode(MineMode.Alone); _found = -1; Open(Tab.Mine); }
    /// <summary>With a pool that was joined, it mines there at once, as the other pages do. Without one it goes on as it is.</summary>
    private void ChoosePool(object sender, RoutedEventArgs e) { M.SetMode(MineMode.Pool); _found = -1; Open(Tab.Pool); }
    private void JoinPool(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PoolRow r }) return;
        M.Join(r.Offer, r.Title);
        _found = -1;
        ShowThreads();
        Refresh();
    }
    private void ChooseTogether(object sender, RoutedEventArgs e) { M.SetMode(MineMode.Together); _found = -1; Open(Tab.Mine); }

    private static string Span(double s) => s < 90 ? $"{Math.Max(1, s):0} s" : s < 5400 ? $"{s / 60:0} min" : s < 172800 ? $"{s / 3600:0.#} h" : $"{s / 86400:N0} days";
    private static string Percent(double p) => p < 0.0001 ? "< 0.01%" : p < 0.1 ? $"{p * 100:0.##}%" : $"{p * 100:0}%";

    private void StartOrStop(object sender, RoutedEventArgs e)
    {
        if (M.State != MiningState.Off) M.Stop();
        else { M.SetMode(Page); M.Start(); }
        ShowThreads();
        Refresh();
    }

    private void ThreadsChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_filling) return;
        M.SetThreads(Page, (int)Threads.Value);
        ShowThreads();
        Refresh();
    }

    /// <summary>What the open page mines with: each page has its own threads.</summary>
    private MineMode Page => _tab switch
    {
        Tab.Validator => MineMode.Validator,
        Tab.Pool => MineMode.Pool,
        Tab.Mine => M.Data.Together ? MineMode.Together : MineMode.Alone,
        _ => M.Mode,
    };

    private void ShowThreads()
    {
        int n = M.ThreadsOf(Page), all = M.Cores;
        if (Threads.Value != n) { var was = _filling; _filling = true; Threads.Value = n; _filling = was; }
        ThreadCount.Text = $"{n} of {all}";
        ThreadHint.Text = n <= all * 0.25 ? "Quiet. You will hardly notice it." : n <= all * 0.63 ? "Balanced. The computer stays quick for other work." : "Full. More heat and fan noise, and other programs can feel slow.";
        if (M.Remote) ThreadHint.Text = n < all ? "Cores of your VPS. The others stay free for its other work." : "All cores of your VPS. Some providers do not allow that all the time.";
        // The pool goes on while the validator is looked at.
        if (M.Wanted && M.Mode != Page) ThreadHint.Text = $"Now it mines {M.Mode switch { MineMode.Together => "together", MineMode.Pool => "in the pool", _ => "alone" }} with {M.Threads}. This number counts when you {(Page == MineMode.Pool ? "join a pool" : "start mining here")}.";
    }

    public void ShowAddress()
    {
        var a = M.Data.Address;
        _filling = true;
        Address.Text = a.Length == 0 ? "" : ValidatorPage.Short(a);
        _filling = false;
        Address.Tag = $"{App.Net.Hrp}1z...";
        Address.ToolTip = a.Length == 0 ? null : a;
        Address.IsReadOnly = a.Length > 0;
        AddressButton.Content = a.Length > 0 ? "Change" : "Paste";
        AddressButton.SetResourceReference(StyleProperty, a.Length > 0 ? typeof(Button) : "Primary");
        Hint(a.Length > 0 ? "Address checked. The miner never sees your keys." : "Copy it in Bitgem Wallet, under Receive.", false);
    }

    private void Hint(string text, bool bad)
    {
        AddressHint.Text = text;
        AddressHint.SetResourceReference(ForegroundProperty, bad ? "Bad" : "Mute");
    }

    private async void PasteOrChange(object sender, RoutedEventArgs e)
    {
        if (M.Data.Address.Length > 0)
        {
            if (!await PasswordAsync("Change the GEM address")) return;
            M.SetAddress("");
            ShowAddress();
            Address.Focus();
        }
        else
        {
            string text;
            try { text = Clipboard.GetText().Trim(); } catch (ExternalException) { text = ""; }
            if (text.Length > 200) text = text[..200];
            if (text.Length == 0) Hint("There is no text to paste. Copy the address first.", true);
            else if (Address.Text == text) Take(text); // say again what is wrong
            else Address.Text = text;
        }
        Refresh();
    }

    private void AddressTyped(object sender, TextChangedEventArgs e)
    {
        if (_filling) return;
        if (Address.Text.Trim().Length == 0) Hint("Copy it in Bitgem Wallet, under Receive.", false);
        else Take(Address.Text.Trim());
    }

    private void Take(string text)
    {
        try { M.SetAddress(text); }
        catch (WalletException x) { Hint(x.Message, true); return; }
        ShowAddress();
        Refresh();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closed) return;
        e.Cancel = true;
        if (_closing) return;
        if (!_mayClose && !M.Remote && (M.Wanted || App.Validator.Works))
        {
            (CloseTitle.Text, CloseText.Text) = App.Validator.Works
                ? (M.Wanted ? "Stop mining and signing?" : "Stop signing and close?", "Your validator only signs while Bitgem Miner is open, and missed blocks earn nothing. You can minimize the window, and everything goes on.")
                : ("Stop mining and close?", "Mining only works while Bitgem Miner is open. You can minimize the window, and mining goes on.");
            Body.IsEnabled = false;
            Overlay.Visibility = Visibility.Visible;
            Keep.Focus();
            return;
        }
        _closing = true;
        _timer.Stop();
        _shine.Stop();
        Hide(); // the node needs a moment to write its files
        try { if (App.Far) await App.Vps.CloseAsync(); await App.Validator.CloseAsync(); await M.CloseAsync(); }
        finally { _closed = true; M.Dispose(); _ = Dispatcher.BeginInvoke(Close); }
    }

    /// <summary>The other members that the next pool block pays: those with shares in the window, connected here or not.</summary>
    private static string OtherMembers(int n) => n == 0 ? " · no other members yet" : $" · {n} other member{(n == 1 ? "" : "s")}";

    /// <summary>What the Tor switch does, with the version of the Tor of this app when it is installed.</summary>
    private static string TorText => "Hides your internet address from other members. Slower." + (App.Tor.Version is { } v ? $" Tor {v}." : "");

    private async void FlipTor()
    {
        bool on = TorSwitch.IsChecked == true;
        if (!on) { App.Tor.Stop(); M.SetTor(false); ShowTorParts(); return; }
        if (await EnsureTorAsync(ask: true)) { M.SetTor(true); await CheckTorUpdateAsync(); await LoadCountriesAsync(); }
        else TorSwitch.IsChecked = false;
        ShowTorParts();
    }

    // ---- The country of the Tor exit ----

    private readonly DispatcherTimer _exitTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private bool _fillingCountry;

    private static string CountryName(string code)
    {
        try { return new System.Globalization.RegionInfo(code).EnglishName; } catch (ArgumentException) { return code.ToUpperInvariant(); }
    }

    /// <summary>The picker and the exit line belong to the Tor of this app, which this app can ask and start again.</summary>
    private void ShowTorParts()
    {
        bool on = TorSwitch.IsChecked == true && !App.Net.Practice;
        CountryRow.Visibility = on && App.Tor.Installed ? Visibility.Visible : Visibility.Collapsed;
        NewExitRow.Visibility = CountryRow.Visibility;
        if (!on || !App.Tor.Own) TorExit.Visibility = Visibility.Collapsed;
    }

    /// <summary>"Any" first, then the countries by name; the saved choice stays in the list even before the list of exits is known.</summary>
    private void FillCountries(IEnumerable<string> codes)
    {
        _fillingCountry = true;
        var all = codes.Append(M.Data.TorCountry ?? "").Where(c => c.Length == 2).Distinct().Select(c => (Code: c, Name: CountryName(c))).OrderBy(c => c.Name).ToList();
        Country.Items.Clear();
        Country.Items.Add(new ComboBoxItem { Content = "Any (Tor chooses)", Tag = "" });
        foreach (var (code, name) in all) Country.Items.Add(new ComboBoxItem { Content = name, Tag = code });
        Country.SelectedItem = Country.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == (M.Data.TorCountry ?? "")) ?? Country.Items[0];
        _fillingCountry = false;
    }

    private async Task LoadCountriesAsync()
    {
        if (!App.Tor.Own) return;
        try { FillCountries(await App.Tor.ExitCountriesAsync()); }
        catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or OperationCanceledException or FormatException) { }
    }

    private DateTime _newExitAt = DateTime.UtcNow;

    private async Task ShowExitAsync()
    {
        if (TorSwitch.IsChecked != true || !App.Tor.Own) { TorExit.Visibility = Visibility.Collapsed; return; }
        // Now and then a new exit, if the person asked for it: Tor makes new paths, and the pool connects again over them.
        if (M.Data.TorNewExitMinutes > 0 && DateTime.UtcNow - _newExitAt >= TimeSpan.FromMinutes(M.Data.TorNewExitMinutes) && Country.IsEnabled)
        {
            _newExitAt = DateTime.UtcNow;
            try { await App.Tor.NewExitAsync(); M.SetTor(true); TorExit.Text = "Changing the Tor exit…"; return; }
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or OperationCanceledException) { }
        }
        string? cc = null;
        try { cc = await App.Tor.ExitCountryAsync(PoolRules.PortOf(App.Net)); }
        catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or OperationCanceledException or FormatException) { }
        TorExit.Text = cc is null ? "Looking for the Tor exit that other members see…" : $"Other members see an address in {CountryName(cc)} (Tor exit).";
        TorExit.Visibility = Visibility.Visible;
    }

    private async void CountryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingCountry || Country.SelectedItem is not ComboBoxItem { Tag: string code }) return;
        var wanted = code.Length == 2 ? code : null;
        if (wanted == M.Data.TorCountry) return;
        M.Data.TorCountry = wanted;
        M.Save();
        App.Tor.Country = wanted;
        if (TorSwitch.IsChecked == true && App.Tor.Own && App.Tor.Started != wanted && !await RestartTorAsync())
        {
            MessageBox.Show(this, $"No Tor exit in {CountryName(wanted!)} works right now, so Tor chooses any country again.", "Exit country", MessageBoxButton.OK, MessageBoxImage.Information);
            M.Data.TorCountry = App.Tor.Country = null;
            M.Save();
            FillCountries(Country.Items.Cast<ComboBoxItem>().Select(i => (string)i.Tag));
            await RestartTorAsync();
        }
    }

    /// <summary>Starts the Tor of this app again with the chosen country; false when it cannot reach anything that way.</summary>
    private async Task<bool> RestartTorAsync()
    {
        TorSwitch.IsEnabled = Country.IsEnabled = false;
        TorExit.Visibility = Visibility.Collapsed;
        try
        {
            App.Tor.Stop();
            TorHint.Text = "Starting Tor · 0%";
            await App.Tor.StartAsync(new Progress<double>(p => TorHint.Text = $"Starting Tor · {p:P0}"));
            TorHint.Text = "Testing the Tor exit…";
            bool works = await TorService.WorksAsync();
            // The node of this app and the pool connect again through the new exit.
            M.SetTor(true);
            return works;
        }
        catch (Exception x) when (x is IOException or TimeoutException or System.ComponentModel.Win32Exception) { return false; }
        finally { TorHint.Text = TorText; TorSwitch.IsEnabled = Country.IsEnabled = true; }
    }

    /// <summary>Asks the Tor Project for a newer Tor and offers it. Only for the Tor of this app; a Tor that runs on its own is updated by its owner.</summary>
    private async Task CheckTorUpdateAsync()
    {
        if (!App.Tor.Installed || !App.Tor.Own) return;
        string? newer;
        try { newer = await App.Tor.UpdateAsync(); }
        catch (Exception e) when (e is IOException or System.Net.Http.HttpRequestException or TaskCanceledException) { return; }
        if (newer is null) return;
        var answer = MessageBox.Show(this, $"A newer Tor is available (release {newer}).\n\nUpdate it now? It comes from the Tor Project (torproject.org), about 24 MB, and is checked before it is installed.",
            "Tor update", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        TorSwitch.IsEnabled = false;
        try
        {
            TorHint.Text = "Updating Tor · 0%";
            await App.Tor.InstallAsync(new Progress<double>(p => TorHint.Text = $"Updating Tor · {p:P0}"));
            TorHint.Text = "Starting Tor · 0%";
            await App.Tor.StartAsync(new Progress<double>(p => TorHint.Text = $"Starting Tor · {p:P0}"));
        }
        catch (Exception e) when (e is IOException or System.Net.Http.HttpRequestException or TimeoutException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception or TaskCanceledException)
        {
            MessageBox.Show(this, e.Message, "Tor update failed", MessageBoxButton.OK, MessageBoxImage.Information);
            // The old Tor is gone only once the new one is in place, so start whichever is there.
            if (App.Tor.Installed && !App.Tor.Own) try { await App.Tor.StartAsync(new Progress<double>(_ => { })); } catch (Exception x) when (x is IOException or TimeoutException) { }
        }
        finally { TorHint.Text = TorText; TorSwitch.IsEnabled = true; }
    }

    /// <summary>Makes sure that Tor runs: one that runs already, else the one of this app, which is downloaded first when the person agrees.</summary>
    private async Task<bool> EnsureTorAsync(bool ask)
    {
        if (await TorService.RunningAsync()) return true;
        TorSwitch.IsEnabled = false;
        try
        {
            if (!App.Tor.Installed)
            {
                if (!ask) return false;
                var answer = MessageBox.Show(this, "Tor is not installed on this computer.\n\nDownload and install the newest Tor now? It comes from the Tor Project (torproject.org), about 24 MB, and is checked before it is installed.",
                    "Tor is not installed", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes) return false;
                TorHint.Text = "Downloading Tor · 0%";
                await App.Tor.InstallAsync(new Progress<double>(p => TorHint.Text = $"Downloading Tor · {p:P0}"));
            }
            TorHint.Text = "Starting Tor · 0%";
            await App.Tor.StartAsync(new Progress<double>(p => TorHint.Text = $"Starting Tor · {p:P0}"));
            return true;
        }
        catch (Exception e) when (e is IOException or System.Net.Http.HttpRequestException or TimeoutException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception or TaskCanceledException)
        {
            MessageBox.Show(this, e.Message, "Tor is not available", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        finally { TorHint.Text = TorText; TorSwitch.IsEnabled = true; }
    }

    // ---- The validator page, and questions on top of the window ----

    private enum Tab { Mine, Pool, Validator, Log, Settings }
    private Tab _tab;
    private TaskCompletionSource<bool>? _asked;

    /// <summary>Shows a page. The mining card, the threads and the list of blocks are the same ones on the mining pages and beside the validator.</summary>
    private void Open(Tab tab)
    {
        bool changed = _tab != tab, validator = tab == Tab.Validator;
        _tab = tab;
        MinePage.Visibility = tab is Tab.Mine or Tab.Pool or Tab.Validator ? Visibility.Visible : Visibility.Collapsed;
        MineRow.Visibility = tab is Tab.Mine or Tab.Pool ? Visibility.Visible : Visibility.Collapsed;
        PoolsPart.Visibility = tab == Tab.Pool ? Visibility.Visible : Visibility.Collapsed;
        ValidatorPart.Visibility = validator ? Visibility.Visible : Visibility.Collapsed;
        HalfSlot.Visibility = validator ? Visibility.Visible : Visibility.Collapsed;
        LogPart.Visibility = tab == Tab.Log ? Visibility.Visible : Visibility.Collapsed;
        SettingsPart.Visibility = tab == Tab.Settings ? Visibility.Visible : Visibility.Collapsed;
        CardPart.ColumnDefinitions[1].Width = validator ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Shade.CornerRadius = validator ? new CornerRadius(10, 0, 0, 10) : new CornerRadius(10);
        var slot = validator ? ValidatorPart.BlocksSlot : BlocksHome;
        if (slot.Child is null) { BlocksHome.Child = ValidatorPart.BlocksSlot.Child = null; slot.Child = BlocksPart; }
        var threads = validator ? ValidatorPart.ThreadsSlot : ThreadsHome;
        if (threads.Child is null) { ThreadsHome.Child = ValidatorPart.ThreadsSlot.Child = null; threads.Child = ThreadsPart; }
        // Looking at the validator does not take the computer out of the pool.
        if (validator && !(M.Wanted && M.Mode is MineMode.Together or MineMode.Pool)) M.SetMode(MineMode.Validator);
        ShowThreads();
        Refresh();
        if (!changed) return;
        MinePage.ScrollToHome();
        SettingsPart.ScrollToHome();
    }

    private void ChooseValidator(object sender, RoutedEventArgs e) { Open(Tab.Validator); ValidatorPart.Open(); }
    private void ChooseLog(object sender, RoutedEventArgs e) => Open(Tab.Log);
    private void ChooseSettings(object sender, RoutedEventArgs e) => Open(Tab.Settings);

    private async void SetAutostart(bool on)
    {
        try { Bitgem.Miner.Autostart.On = on; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _filling = true; Autostart.IsChecked = !on; _filling = false;
            await AskAsync("Start with Windows", e.Message, null);
        }
    }

    /// <summary>A list that cannot scroll further gives the wheel to the page.</summary>
    internal static void Wheel(object sender, MouseWheelEventArgs e)
    {
        var s = (ScrollViewer)sender;
        if (e.Delta > 0 ? s.VerticalOffset > 0 : s.VerticalOffset < s.ScrollableHeight) return;
        e.Handled = true;
        (s.Parent as UIElement)?.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent });
    }

    private void PassWheel(object sender, MouseWheelEventArgs e) => Wheel(sender, e);

    /// <summary>Asks on top of the window; without <paramref name="yes"/> it only tells.</summary>
    public async Task<bool> AskAsync(string title, string text, string? yes)
    {
        _asked?.TrySetResult(false);
        var asked = _asked = new();
        (AskTitle.Text, AskText.Text, AskYes.Content) = (title, text, yes ?? "OK");
        AskNo.Visibility = yes is null ? Visibility.Collapsed : Visibility.Visible;
        AskPart.Visibility = Visibility.Visible;
        Body.IsEnabled = false;
        (yes is null ? AskYes : AskNo).Focus();
        return await asked.Task;
    }

    private bool _qrOpen;
    private void CancelQr(object sender, RoutedEventArgs e) => _qrOpen = false;

    /// <summary>The address of the developers, as a code and as text. The Miner cannot send anything itself.</summary>
    private async void Donate(object sender, RoutedEventArgs e)
    {
        var address = Donation.AddressOn(App.Net);
        (QrTitle.Text, QrText.Text, Qr.Text, QrAddress.Text) = ("Donate", "Thank you for helping the developers of Bitgem. Scan this in Bitgem Wallet, or copy the address and send GEM to it.", address, address);
        (QrCopy.Content, QrCancel.Content) = ("Copy address", "Close");
        QrState.Visibility = Visibility.Collapsed;
        QrAddress.Visibility = Visibility.Visible;
        QrCopy.Visibility = Visibility.Visible;
        QrPart.Visibility = Visibility.Visible;
        Body.IsEnabled = false;
        _qrOpen = true;
        QrCancel.Focus();
        while (_qrOpen) await Task.Delay(100);
        QrPart.Visibility = Visibility.Collapsed;
        QrState.Visibility = Visibility.Visible;
        QrAddress.Visibility = Visibility.Collapsed;
        QrCopy.Visibility = Visibility.Collapsed;
        QrCancel.Content = "Cancel";
        // Locked meanwhile: the lock page is in front then.
        Body.IsEnabled = true;
    }

    private void CopyDonation(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(QrAddress.Text); QrCopy.Content = "Copied"; } catch (ExternalException) { }
    }

    /// <summary>Shows the code until the phone did its part. False when the person closed it or its time was over.</summary>
    public async Task<bool> ShowQrAsync(PhoneLink link, string title, string text)
    {
        (QrTitle.Text, QrText.Text, Qr.Text) = (title, text, link.Text);
        QrPart.Visibility = Visibility.Visible;
        Body.IsEnabled = false;
        _qrOpen = true;
        QrCancel.Focus();
        while (_qrOpen && !link.Done && DateTime.UtcNow < link.Until)
        {
            var left = link.Until - DateTime.UtcNow;
            QrState.Text = link.Problem ?? (link.Joined ? "Your phone is here. Confirm there." : $"Good for {(int)left.TotalMinutes}:{left.Seconds:00}");
            QrState.SetResourceReference(ForegroundProperty, link.Problem is null ? "Ink" : "Bad");
            await Task.Delay(250);
        }
        _qrOpen = false;
        QrPart.Visibility = Visibility.Collapsed;
        Body.IsEnabled = true;
        return link.Done;
    }

    private void AskAnswered(object sender, RoutedEventArgs e)
    {
        AskPart.Visibility = Visibility.Collapsed;
        Body.IsEnabled = true;
        _asked?.TrySetResult(sender == AskYes);
    }

    // ---- The small window of the wallet ----

    private TaskCompletionSource<object?>? _pop;

    private Task<string?> OpenPop(string title, string text)
    {
        _pop?.TrySetResult(null);
        (PopTitle.Text, PopText.Text, PopProblem.Text) = (title, text, "");
        PopText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        PopItems.Children.Clear();
        PopNo.IsEnabled = PopItems.IsEnabled = true;
        PopPart.Visibility = Visibility.Visible;
        Body.IsEnabled = false;
        var pop = _pop = new();
        async Task<string?> Wait() { var answer = await pop.Task; if (_pop == pop) ClosePop(); return answer as string; }
        return Wait();
    }

    private void ClosePop()
    {
        _pop?.TrySetResult(null);
        _pop = null;
        // The words and passwords do not stay behind the window.
        PopItems.Children.Clear();
        PopPart.Visibility = Visibility.Collapsed;
        Body.IsEnabled = true;
    }

    public Task<string?> ChooseAsync(string title, string text, IReadOnlyList<(string Key, string Label)> choices)
    {
        var answer = OpenPop(title, text);
        PopYes.Visibility = Visibility.Collapsed;
        PopProblem.Visibility = Visibility.Collapsed;
        foreach (var (key, label) in choices)
        {
            var b = new Button { Content = label, Margin = new Thickness(0, PopItems.Children.Count == 0 ? 0 : 8, 0, 0) };
            if (PopItems.Children.Count == 0 && choices.Count > 1) b.Style = (Style)FindResource("Primary");
            b.Click += (_, _) => _pop?.TrySetResult(key);
            PopItems.Children.Add(b);
        }
        PopNo.Focus();
        return answer;
    }

    private Action? _popGo;

    /// <summary>Asks for the password of this app: somebody else at an open window must not send the coins to another address.</summary>
    public Task<bool> PasswordAsync(string title) =>
        ShowAsync(title, "Type the password of Bitgem Miner first.", [new(PopupKind.Password, "App password")], "Continue", (t, _) => App.Lock.AllowAsync(t[0]));

    public async Task<bool> ShowAsync(string title, string text, IReadOnlyList<PopupItem> items, string yes, Func<IReadOnlyList<string>, CancellationToken, Task> act, bool final = false)
    {
        var answer = OpenPop(title, text);
        var mine = _pop!;
        PopYes.Visibility = Visibility.Visible;
        PopProblem.Visibility = Visibility.Collapsed;
        (PopYes.Content, PopYes.IsEnabled) = (yes, true);
        List<Func<string>> fields = [];
        foreach (var i in items) PopItems.Children.Add(Draw(i));
        using var stop = new CancellationTokenSource();
        bool going = false;
        _popGo = async () =>
        {
            if (going) return;
            going = true;
            PopProblem.Visibility = Visibility.Collapsed;
            (PopYes.IsEnabled, PopItems.IsEnabled, PopNo.IsEnabled, PopYes.Content) = (false, false, !final, "One moment...");
            string? problem = null;
            try { await act([.. fields.Select(f => f())], stop.Token); }
            catch (OperationCanceledException) { return; }
            catch (Exception e) when (e is WalletException or RpcException or System.Net.Http.HttpRequestException or IOException or UnauthorizedAccessException) { problem = e is System.Net.Http.HttpRequestException ? "The Bitgem node does not answer. Try again in a moment." : e.Message; }
            going = false;
            if (_pop != mine) return;
            if (problem is null) { mine.TrySetResult("yes"); return; }
            PopProblem.Text = problem;
            PopProblem.Visibility = Visibility.Visible;
            (PopYes.IsEnabled, PopItems.IsEnabled, PopNo.IsEnabled, PopYes.Content) = (true, true, true, yes);
        };
        if (fields.Count > 0) await Dispatcher.InvokeAsync(() => PopItems.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.First)), System.Windows.Threading.DispatcherPriority.Input); else PopYes.Focus();
        var ok = await answer is not null;
        stop.Cancel();
        return ok;

        UIElement Draw(PopupItem i)
        {
            var part = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            switch (i.Kind)
            {
                case PopupKind.Row:
                    var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
                    var value = new TextBlock { Text = i.Value, FontWeight = FontWeights.SemiBold, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
                    DockPanel.SetDock(value, Dock.Right);
                    row.Children.Add(value);
                    row.Children.Add(new TextBlock { Text = i.Label, Style = (Style)FindResource("Small") });
                    return row;
                case PopupKind.Address:
                    part.Children.Add(new TextBlock { Text = i.Label, Style = (Style)FindResource("Small") });
                    part.Children.Add(new TextBlock { Text = i.Value, FontFamily = (System.Windows.Media.FontFamily)FindResource("Mono"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
                    return part;
                case PopupKind.Hint:
                    return new TextBlock { Text = i.Label, Style = (Style)FindResource("Small"), TextWrapping = TextWrapping.Wrap };
                case PopupKind.Words:
                    var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3 };
                    var words = i.Value.Split(' ');
                    for (int n = 0; n < words.Length; n++) grid.Children.Add(new TextBlock { Text = $"{n + 1,2} {words[n]}", FontFamily = (System.Windows.Media.FontFamily)FindResource("Mono"), FontSize = 12.5, Margin = new Thickness(0, 0, 0, 9) });
                    return grid;
                default:
                    part.Children.Add(new TextBlock { Text = i.Label, Style = (Style)FindResource("Label") });
                    if (i.Kind == PopupKind.Password)
                    {
                        var p = new PasswordBox { Margin = new Thickness(0) };
                        System.Windows.Automation.AutomationProperties.SetName(p, i.Label);
                        fields.Add(() => p.Password);
                        part.Children.Add(p);
                        return part;
                    }
                    var t = new TextBox { Margin = new Thickness(0) };
                    System.Windows.Automation.AutomationProperties.SetName(t, i.Label);
                    if (i.Kind is PopupKind.Line or PopupKind.File)
                    {
                        t.Text = i.Value;
                        fields.Add(() => t.Text);
                        if (i.Kind == PopupKind.Line) { part.Children.Add(t); return part; }
                        var choose = new Button { Content = "Choose", Width = 92, Padding = new Thickness(0), Margin = new Thickness(8, 0, 0, 0) };
                        choose.Click += (_, _) => { var d = new Microsoft.Win32.OpenFileDialog { Title = i.Label }; if (d.ShowDialog(this) == true) t.Text = d.FileName; };
                        DockPanel.SetDock(choose, Dock.Right);
                        part.Children.Add(new DockPanel { Children = { choose, t } });
                        return part;
                    }
                    if (i.Value.Length > 0) (t.TextWrapping, t.Height, t.VerticalContentAlignment) = (TextWrapping.Wrap, 92, VerticalAlignment.Top);
                    fields.Add(() => t.Text);
                    part.Children.Add(t);
                    if (i.Value.Length > 0) part.Children.Add(new TextBlock { Text = i.Value, Style = (Style)FindResource("Small"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) });
                    return part;
            }
        }
    }

    public void Tell(string text) => Dispatcher.BeginInvoke(() => { _lastInput = DateTime.UtcNow; if (_pop is not null && !PopItems.IsEnabled) PopYes.Content = text; });

    private void PopAnswered(object sender, RoutedEventArgs e) { if (sender == PopYes) _popGo?.Invoke(); else _pop?.TrySetResult(null); }

    // ---- Bitgem Miner VPS ----

    private VpsPopup Place => new(this, App.Vps);

    /// <summary>The card at the top of the settings.</summary>
    private void ShowPlace()
    {
        if (!App.Far) return;
        var p = Place;
        bool there = App.Vps.Connected;
        (VpsName.Text, VpsComputer.Text, VpsState.Text, VpsEngine.Text) = (App.Vps.Name, p.Computer, p.State, p.Engine);
        VpsState.SetResourceReference(ForegroundProperty, there ? "In" : "Mute");
        VpsUpdate.IsEnabled = App.Vps.Older;
        VpsKey.IsEnabled = there;
        VpsKeyPlace.Text = App.Vps.KeyPath;
    }

    /// <summary>Another engine: its threads, its address, its page.</summary>
    private void ShowEngine()
    {
        if (_closing) return;
        _filling = true;
        (Threads.Maximum, Threads.Value) = (M.Cores, Math.Min(M.Cores, M.ThreadsOf(Page)));
        _filling = false;
        (_found, _known, _logTop) = (-1, default, null);
        if (_tab == Tab.Mine && M.Mode == MineMode.Pool) Open(Tab.Pool);
        ShowThreads();
        ShowAddress();
        ShowPlace();
        Refresh();
    }

    private async void UpdateVps(object sender, RoutedEventArgs e) { await Place.UpdateAsync(); ShowEngine(); }
    private async void ChangeVpsAddress(object sender, RoutedEventArgs e) { await Place.ChangeAddressAsync(); ShowPlace(); }
    private void OpenVpsKey(object sender, RoutedEventArgs e) => OpenKeyFolder();

    /// <summary>Shows the SSH key in the file manager.</summary>
    internal static void OpenKeyFolder()
    {
        if (Path.GetDirectoryName(App.Vps.KeyPath) is not { } folder || !Directory.Exists(folder)) return;
        Process.Start(new ProcessStartInfo("explorer.exe", File.Exists(App.Vps.KeyPath) ? $"/select,\"{App.Vps.KeyPath}\"" : $"\"{folder}\"") { UseShellExecute = false })?.Dispose();
    }

    private async void ChangeVpsKey(object sender, RoutedEventArgs e) { await Place.ChangeKeyAsync(); ShowPlace(); }
    private async void RemoveVps(object sender, RoutedEventArgs e) { await Place.RemoveAsync(); ShowEngine(); if (!App.Vps.Known) Lock(); }

    // ---- The lock ----

    private DateTime _lastInput = DateTime.UtcNow;
    private bool _locked;

    private void LockClick(object sender, RoutedEventArgs e) => Lock();

    /// <summary>Hides everything behind the password. Mining and signing go on.</summary>
    public void Lock()
    {
        if (_locked) return;
        _locked = true;
        _qrOpen = false;
        ClosePop();
        AskPart.Visibility = Visibility.Collapsed;
        _asked?.TrySetResult(false);
        Body.IsEnabled = true;
        Body.Visibility = Visibility.Collapsed;
        LockPart.Visibility = Visibility.Visible;
        LockPart.Open();
    }

    public void Unlocked()
    {
        _locked = false;
        _lastInput = DateTime.UtcNow;
        LockPart.Visibility = Visibility.Collapsed;
        Body.Visibility = Visibility.Visible;
        Refresh();
    }

    /// <summary>Everything as after the installation, except the validator key: with its list of signed blocks gone, the same
    /// key could sign a block twice.</summary>
    public void ResetApp()
    {
        M.Reset();
        ShowEngine();
        Threads.Value = M.ThreadsOf(Page);
        Battery.IsChecked = M.Data.PauseOnBattery;
        ShowThreads();
        _found = -1;
        ShowAddress();
        ValidatorPart.Refresh();
    }

    /// <summary>Locks by itself when nobody uses the app, after the time chosen in Bitgem Wallet.</summary>
    private void LockWhenIdle()
    {
        if (_locked) { LockPart.Tell(); return; }
        var minutes = App.LockAfter;
        if (minutes > 0 && DateTime.UtcNow - _lastInput > TimeSpan.FromMinutes(minutes)) Lock();
    }

    private bool _mayClose;
    private void KeepMining(object sender, RoutedEventArgs e) { Overlay.Visibility = Visibility.Collapsed; Body.IsEnabled = true; }
    private void StopAndClose(object sender, RoutedEventArgs e) { M.Stop(); _mayClose = true; Close(); }
    private void Minimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
}
