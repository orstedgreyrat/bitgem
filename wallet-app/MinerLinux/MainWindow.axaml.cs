// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// The logic of Miner/MainWindow.xaml.cs, for Avalonia. Texts and figures are the same as in the Windows app.

using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Bitgem.Wallet;

namespace Bitgem.Miner;

/// <summary>One line in the list of blocks.</summary>
public sealed record BlockRow(string Title, string Detail, string Value, bool Counts);

/// <summary>One line in the mining log.</summary>
public sealed record LogRow(string Time, string Text, bool Good);

public partial class MainWindow : Window, IPopup
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(400) }, _frames = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private LogLine? _logTop;
    private int _found = -1;
    private List<PoolRow> _pools = [];
    private List<BlockRow> _rows = [], _shareRows = [];
    private bool _filling, _closing, _closed;
    private (double Speed, int Threads) _known;
    // Fades of the glint (a new facet every second) and of the flash on a new block, drawn frame by frame.
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _shineAt = double.NaN, _flashAt = double.NaN;
    private static MiningService M => App.Mining;

    public MainWindow()
    {
        _filling = true;
        InitializeComponent();
        // Smaller screens get a smaller window, the log takes what is left.
        Opened += (_, _) =>
        {
            if (Screens.ScreenFromWindow(this) is { } s && s.WorkingArea.Height / s.Scaling < Height) (MinHeight, Height) = (Math.Min(MinHeight, s.WorkingArea.Height / s.Scaling), s.WorkingArea.Height / s.Scaling);
            if (App.Shots is { } folder) _ = TestAsync(folder);
        };
        Threads.Maximum = M.Cores;
        Title = App.Title;
        VpsCard.IsVisible = App.Far;
        HereRows.IsVisible = !App.Far;
        TorRow.IsVisible = HasTor;
        TorSwitch.IsChecked = M.Tor;
        // Tor stays wanted: without it nothing connects, rather than connecting without it.
        TorHint.Text = TorText;
        App.Tor.Country = M.Data.TorCountry;
        FillCountries([]);
        Country.SelectionChanged += CountryChanged;
        foreach (var (minutes, text) in new[] { (0, "Off"), (10, "Every 10 minutes"), (30, "Every 30 minutes"), (60, "Every hour") })
            NewExit.Items.Add(new ComboBoxItem { Content = text, Tag = minutes });
        NewExit.SelectedItem = NewExit.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (int)i.Tag! == M.Data.TorNewExitMinutes) ?? NewExit.Items[0];
        NewExit.SelectionChanged += (_, _) => { if (NewExit.SelectedItem is ComboBoxItem { Tag: int m }) { M.Data.TorNewExitMinutes = m; M.Save(); _newExitAt = DateTime.UtcNow; } };
        _exitTimer.Tick += async (_, _) => await ShowExitAsync();
        _exitTimer.Start();
        if (M.Tor && HasTor) Opened += async (_, _) => { if (await EnsureTorAsync(ask: false)) { await CheckTorUpdateAsync(); await LoadCountriesAsync(); } else TorHint.Text = "Tor is not running, so nothing connects. Turn this off and on again to set Tor up."; };
        ShowTorParts();
        if (App.Far)
        {
            App.Vps.Arrived += () => Avalonia.Threading.Dispatcher.UIThread.Post(ShowEngine);
            App.Vps.MustUnlock += () => Avalonia.Threading.Dispatcher.UIThread.Post(Lock);
        }
        Threads.Value = M.ThreadsOf(Page);
        Battery.IsChecked = M.Data.PauseOnBattery;
        Autostart.IsChecked = Bitgem.Miner.Autostart.On;
        HalfSlot.Child = ValidatorPart.TakeHalf();
        _filling = false;
        Autostart.IsCheckedChanged += (_, _) => { if (!_filling) SetAutostart(Autostart.IsChecked == true); };
        Threads.PropertyChanged += (_, e) => { if (e.Property == Slider.ValueProperty) ThreadsChanged(); };
        Battery.IsCheckedChanged += (_, _) => { if (_filling) return; M.Data.PauseOnBattery = Battery.IsChecked == true; M.Save(); };
        Address.TextChanged += (_, _) => AddressTyped();
        Address.GotFocus += (_, _) => Underline.Background = Brush("Brand");
        Address.LostFocus += (_, _) => Underline.Background = Brush("Mute");
        LogArea.SizeChanged += (_, _) => FitLog();
        Warning.IsVisible = App.Net.Practice;
        NetName.Text = App.Net.Practice ? "Practice network" : "Bitgem network";
        if (M.Mode == MineMode.Pool) Open(Tab.Pool);
        ShowThreads();
        ShowAddress();
        _timer.Tick += (_, _) => { Refresh(); LockWhenIdle(); };
        AddHandler(PointerMovedEvent, (_, _) => _lastInput = DateTime.UtcNow, RoutingStrategies.Tunnel, true);
        AddHandler(PointerPressedEvent, (_, _) => _lastInput = DateTime.UtcNow, RoutingStrategies.Tunnel, true);
        AddHandler(KeyDownEvent, (_, _) => _lastInput = DateTime.UtcNow, RoutingStrategies.Tunnel, true);
        Lock();
        _timer.Start();
        _frames.Tick += (_, _) => Frame();
        _frames.Start();
        Refresh();
    }

    private Avalonia.Media.IBrush? Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var v) ? v as Avalonia.Media.IBrush : null;

    private void Refresh()
    {
        var state = M.State;
        var page = Page;
        // The validator page shows whatever this computer mines in; the other pages only show their own.
        var together = page == MineMode.Validator ? M.InPool : page is MineMode.Together or MineMode.Pool;
        var pool = page == MineMode.Validator || M.Mode == page ? M.View : null;
        var choose = page == MineMode.Pool && M.Data.Pool is null;
        AloneButton.Classes.Set("on", _tab == Tab.Mine && !together);
        TogetherButton.Classes.Set("on", _tab == Tab.Mine && together);
        PoolButton.Classes.Set("on", _tab == Tab.Pool);
        ValidatorButton.Classes.Set("on", _tab == Tab.Validator);
        LogButton.Classes.Set("on", _tab == Tab.Log);
        SettingsButton.Classes.Set("on", _tab == Tab.Settings);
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
            PoolsNone.IsVisible = pools.Count == 0;
        }
        var ready = M.Data.Address.Length > 0;
        var speed = state == MiningState.Mining ? M.Speed : 0;
        if (speed > 0) _known = (speed, M.Threads);
        (StateText.Text, Big.Text, Unit.Text) = state switch
        {
            MiningState.Preparing => ("Getting ready", M.Percent.ToString(), "%"),
            MiningState.Mining => ($"Mining {(together ? "together " : "")}for {(int)M.Elapsed.TotalHours:00}:{M.Elapsed:mm\\:ss}" + (pool is null ? "" : (pool.Others == 0 ? " · no other members yet" : $" · {pool.Others} other member{(pool.Others == 1 ? "" : "s")}")), speed.ToString("N0"), "H/s"),
            MiningState.Battery => ("Paused, because the computer runs on battery", "0", "H/s"),
            MiningState.Waiting => (M.Problem ?? "Waiting for the Bitgem node", "0", "H/s"),
            _ => (M.Problem ?? (!ready ? "Add your GEM address to start" : choose ? "Join a pool below to start" : "Not mining"), "0", "H/s"),
        };
        if (choose && state == MiningState.Mining) StateText.Text = "Mining, but not in a pool. Join one below";
        SideSpeed.Text = $"{speed:N0} H/s";
        var signs = App.Validator.State == ValidatorState.Active;
        MinePage.IsEnabled = M.Linked;
        if (_tab == Tab.Settings) ShowPlace();
        SideState.Text = state switch
        {
            MiningState.Preparing => $"Getting ready · {M.Percent}%",
            MiningState.Mining => signs ? "Mining and signing" : M.Mode == MineMode.Pool ? "Mining in a pool" : M.InPool ? "Mining together" : "Mining",
            MiningState.Battery => "Paused on battery",
            MiningState.Waiting => "Waiting for the node",
            _ => signs ? "Signing, not mining" : "Not mining",
        };
        if (M.Remote) SideState.Text = !M.Linked ? "VPS not connected" : state is MiningState.Mining or MiningState.Off ? $"{SideState.Text} on VPS" : SideState.Text;
        SideDot.Fill = Brush(state == MiningState.Mining ? "Brand" : "Mute");
        Shade.IsVisible = state is MiningState.Battery or MiningState.Waiting || !ready;
        Dot.Opacity = state == MiningState.Mining && DateTime.Now.Millisecond >= 500 ? 0.4 : 1;
        StartStop.Content = state == MiningState.Off ? "Start mining" : "Stop mining";
        StartStop.IsEnabled = ready && (!choose || state != MiningState.Off);
        Bar.IsVisible = state == MiningState.Preparing;
        BarFill.Width = Bar.Width * M.Percent / 100;
        var sample = M.Sample;
        Sample.Text = sample is { } s ? $"Trying nonce {s.Nonce:N0} · 0x{s.Result[..4]}…{s.Result[^4..]}" : "";
        Sample.IsVisible = sample is not null;
        var shining = state == MiningState.Mining;
        if (shining && double.IsNaN(_shineAt)) _shineAt = _clock.Elapsed.TotalSeconds;
        if (!shining) { _shineAt = double.NaN; Glint.Opacity = 0; }

        var blocks = M.BlocksOf(page == MineMode.Validator && M.Mode is MineMode.Together or MineMode.Pool ? M.Mode : page);
        var earned = blocks.Where(b => b.Counts).Sum(b => b.Reward);
        var showEarned = state == MiningState.Mining || state == MiningState.Off && earned > 0;
        SideText.Text = showEarned ? (together ? "Earned together" : "Earned here") : state switch
        {
            MiningState.Battery => "Goes on when it is plugged in",
            MiningState.Preparing => "Fills 2.3 GB of memory",
            MiningState.Waiting => "Goes on by itself",
            _ => "Needs 2.5 GB of free memory",
        };
        Earned.Text = $"{Gem(earned)} GEM";
        Earned.IsVisible = showEarned;

        var mine = M.Work > 0 && _known.Speed > 0 ? M.Work / (_known.Speed * M.Threads / _known.Threads) : 0;
        var shares = pool?.Newest ?? [];
        if (together)
        {
            (AverageLabel.Text, RewardLabel.Text, PartLabel.Text) = ($"Your shares, last {window}", "Pool speed", "Your part of each pool block");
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
        SharesPart.IsVisible = together;
        // The newest two; how many there are in all is in the figures above.
        var shareRows = shares.Select(s => new BlockRow($"Share {s.Height:N0}", (s.Uncle ? "Uncle, counts" : "Counts") + $" until about {DateTimeOffset.FromUnixTimeSeconds(s.Time + M.PoolRules.Window * M.PoolRules.ShareSeconds).ToLocalTime():HH:mm}", s.Uncle ? "80%" : "100%", true)).ToList();
        if (!shareRows.SequenceEqual(_shareRows)) Shares.ItemsSource = _shareRows = shareRows;
        SharesNone.Text = mine > 0 ? $"None yet. At your speed a share takes about {Span(mine)}." : "None yet. Each share counts for " + window + ".";
        SharesNone.IsVisible = shareRows.Count == 0;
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
        if (_found >= 0 && found > _found) _flashAt = _clock.Elapsed.TotalSeconds;
        _found = found;

        var log = M.Log;
        if (log.FirstOrDefault() != _logTop) { _logTop = log.FirstOrDefault(); LogLines.ItemsSource = log.Select(l => new LogRow(l.At.ToString("HH:mm:ss"), l.Text, l.Good)).ToList(); }
        None.IsVisible = rows.Count == 0;
    }

    /// <summary>One facet of the card lights up and fades, a new one every second; a new block makes the card flash.</summary>
    private void Frame()
    {
        var now = _clock.Elapsed.TotalSeconds;
        if (!double.IsNaN(_shineAt))
        {
            var t = now - _shineAt;
            var face = (int)Math.Floor(t) % Glint.Faces;
            if (face != Glint.Face) Glint.Face = face;
            var f = t - Math.Floor(t);
            Glint.Opacity = 0.16 * (f < 0.5 ? f / 0.5 : (1 - f) / 0.5);
        }
        if (!double.IsNaN(_flashAt))
        {
            var t = (now - _flashAt) / 0.9;
            Flash.Opacity = t >= 1 ? 0 : 0.55 * (1 - t) * (1 - t);
            if (t >= 1) _flashAt = double.NaN;
        }
    }

    /// <summary>The log shows whole lines only, none cut in half at the bottom.</summary>
    private void FitLog()
    {
        const double line = 22;
        LogNote.Measure(Size.Infinity);
        var room = LogArea.Bounds.Height - LogNote.DesiredSize.Height - 12 - 2;
        LogView.Height = Math.Max(1, Math.Floor(room / line)) * line;
    }

    private async void CopyLog(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is { } c) await c.SetTextAsync(string.Join(Environment.NewLine, M.Log.AsEnumerable().Reverse().Select(MiningService.Format)));
    }

    private void OpenLog(object? sender, RoutedEventArgs e)
    {
        var file = M.LogToOpen();
        if (!File.Exists(file)) return;
        try { Process.Start(new ProcessStartInfo("xdg-open") { ArgumentList = { file }, UseShellExecute = false })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    /// <summary>Small parts of a pool block need more digits.</summary>
    private static string Gem(long v) => v > 0 && v < Amount.Coin ? (Math.Truncate(v / (decimal)Amount.Coin * 10000) / 10000).ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture) : Amount.Short(v);
    private static string Hashes(double h) => h >= 1e6 ? $"{h / 1e6:0.0} MH/s" : h >= 1e4 ? $"{h / 1e3:0.0} kH/s" : $"{h:N0} H/s";

    // The list of blocks changes with the mode; that is no new block, so no flash.
    private void ChooseAlone(object? sender, RoutedEventArgs e) { M.SetMode(MineMode.Alone); _found = -1; Open(Tab.Mine); }
    /// <summary>With a pool that was joined, it mines there at once, as the other pages do. Without one it goes on as it is.</summary>
    private void ChoosePool(object? sender, RoutedEventArgs e) { M.SetMode(MineMode.Pool); _found = -1; Open(Tab.Pool); }
    private void JoinPool(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: PoolRow r }) return;
        M.Join(r.Offer, r.Title);
        _found = -1;
        ShowThreads();
        Refresh();
    }
    private void ChooseTogether(object? sender, RoutedEventArgs e) { M.SetMode(MineMode.Together); _found = -1; Open(Tab.Mine); }

    private static string Span(double s) => s < 90 ? $"{Math.Max(1, s):0} s" : s < 5400 ? $"{s / 60:0} min" : s < 172800 ? $"{s / 3600:0.#} h" : $"{s / 86400:N0} days";
    private static string Percent(double p) => p < 0.0001 ? "< 0.01%" : p < 0.1 ? $"{p * 100:0.##}%" : $"{p * 100:0}%";

    private void StartOrStop(object? sender, RoutedEventArgs e)
    {
        if (M.State != MiningState.Off) M.Stop();
        else { M.SetMode(Page); M.Start(); }
        ShowThreads();
        Refresh();
    }

    private void ThreadsChanged()
    {
        if (_filling) return;
        M.SetThreads(Page, (int)Math.Round(Threads.Value));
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
        Address.PlaceholderText = $"{App.Net.Hrp}1z...";
        ToolTip.SetTip(Address, a.Length == 0 ? null : a);
        Address.IsReadOnly = a.Length > 0;
        AddressButton.Content = a.Length > 0 ? "Change" : "Paste";
        AddressButton.Classes.Set("primary", a.Length == 0);
        Hint(a.Length > 0 ? "Address checked. The miner never sees your keys." : "Copy it in Bitgem Wallet, under Receive.", false);
    }

    private void Hint(string text, bool bad)
    {
        AddressHint.Text = text;
        AddressHint.Foreground = Brush(bad ? "Bad" : "Mute");
    }

    private async void PasteOrChange(object? sender, RoutedEventArgs e)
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
            var text = (Clipboard is { } c ? await c.TryGetTextAsync() : null)?.Trim() ?? "";
            if (text.Length > 200) text = text[..200];
            if (text.Length == 0) Hint("There is no text to paste. Copy the address first.", true);
            else if (Address.Text == text) Take(text); // say again what is wrong
            else Address.Text = text;
        }
        Refresh();
    }

    private void AddressTyped()
    {
        // The shortened address that is shown is not typed by anybody.
        if (_filling || M.Data.Address.Length > 0) return;
        var text = (Address.Text ?? "").Trim();
        if (text.Length == 0) Hint("Copy it in Bitgem Wallet, under Receive.", false);
        else Take(text);
    }

    private void Take(string text)
    {
        try { M.SetAddress(text); }
        catch (WalletException x) { Hint(x.Message, true); return; }
        ShowAddress();
        Refresh();
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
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
            Overlay.IsVisible = true;
            Keep.Focus();
            return;
        }
        _closing = true;
        _timer.Stop();
        _frames.Stop();
        _exitTimer.Stop();
        Hide(); // the node needs a moment to write its files
        try { if (App.Far) await App.Vps.CloseAsync(); await App.Validator.CloseAsync(); await M.CloseAsync(); }
        finally { _closed = true; M.Dispose(); Dispatcher.UIThread.Post(Close); }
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
        MinePage.IsVisible = tab is Tab.Mine or Tab.Pool or Tab.Validator;
        MineRow.IsVisible = tab is Tab.Mine or Tab.Pool;
        PoolsPart.IsVisible = tab == Tab.Pool;
        ValidatorPart.IsVisible = validator;
        HalfSlot.IsVisible = validator;
        LogPart.IsVisible = tab == Tab.Log;
        SettingsPart.IsVisible = tab == Tab.Settings;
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

    private void ChooseValidator(object? sender, RoutedEventArgs e) { Open(Tab.Validator); ValidatorPart.Open(); }
    private void ChooseLog(object? sender, RoutedEventArgs e) => Open(Tab.Log);
    private void ChooseSettings(object? sender, RoutedEventArgs e) => Open(Tab.Settings);

    private async void SetAutostart(bool on)
    {
        try { Bitgem.Miner.Autostart.On = on; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _filling = true; Autostart.IsChecked = !on; _filling = false;
            await AskAsync("Start with the computer", e.Message, null);
        }
    }

    /// <summary>Asks on top of the window; without <paramref name="yes"/> it only tells.</summary>
    public async Task<bool> AskAsync(string title, string text, string? yes)
    {
        _asked?.TrySetResult(false);
        var asked = _asked = new();
        (AskTitle.Text, AskText.Text, AskYes.Content) = (title, text, yes ?? "OK");
        AskNo.IsVisible = yes is not null;
        AskPart.IsVisible = true;
        Body.IsEnabled = false;
        (yes is null ? AskYes : AskNo).Focus();
        return await asked.Task;
    }

    private bool _qrOpen;
    private void CancelQr(object? sender, RoutedEventArgs e) => _qrOpen = false;

    /// <summary>The address of the developers, as a code and as text. The Miner cannot send anything itself.</summary>
    private async void Donate(object? sender, RoutedEventArgs e)
    {
        var address = Donation.AddressOn(App.Net);
        (QrTitle.Text, QrText.Text, Qr.Text, QrAddress.Text) = ("Donate", "Thank you for helping the developers of Bitgem. Scan this in Bitgem Wallet, or copy the address and send GEM to it.", address, address);
        (QrCopy.Content, QrCancel.Content) = ("Copy address", "Close");
        QrState.IsVisible = false;
        QrAddress.IsVisible = true;
        QrCopy.IsVisible = true;
        QrPart.IsVisible = true;
        Body.IsEnabled = false;
        _qrOpen = true;
        QrCancel.Focus();
        while (_qrOpen) await Task.Delay(100);
        QrPart.IsVisible = false;
        QrState.IsVisible = true;
        QrAddress.IsVisible = false;
        QrCopy.IsVisible = false;
        QrCancel.Content = "Cancel";
        // Locked meanwhile: the lock page is in front then.
        Body.IsEnabled = true;
    }

    private async void CopyDonation(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is { } c) { await c.SetTextAsync(QrAddress.Text ?? ""); QrCopy.Content = "Copied"; }
    }

    /// <summary>Shows the code until the phone did its part. False when the person closed it or its time was over.</summary>
    public async Task<bool> ShowQrAsync(PhoneLink link, string title, string text)
    {
        (QrTitle.Text, QrText.Text, Qr.Text) = (title, text, link.Text);
        QrPart.IsVisible = true;
        Body.IsEnabled = false;
        _qrOpen = true;
        QrCancel.Focus();
        while (_qrOpen && !link.Done && DateTime.UtcNow < link.Until)
        {
            var left = link.Until - DateTime.UtcNow;
            QrState.Text = link.Problem ?? (link.Joined ? "Your phone is here. Confirm there." : $"Good for {(int)left.TotalMinutes}:{left.Seconds:00}");
            QrState.Classes.Set("bad", link.Problem is not null);
            await Task.Delay(250);
        }
        _qrOpen = false;
        QrPart.IsVisible = false;
        Body.IsEnabled = true;
        return link.Done;
    }

    private void AskAnswered(object? sender, RoutedEventArgs e)
    {
        AskPart.IsVisible = false;
        Body.IsEnabled = true;
        _asked?.TrySetResult(sender == AskYes);
    }

    // ---- The small window of the wallet ----

    private TaskCompletionSource<object?>? _pop;

    private Task<string?> OpenPop(string title, string text)
    {
        _pop?.TrySetResult(null);
        (PopTitle.Text, PopText.Text, PopProblem.Text) = (title, text, "");
        PopText.IsVisible = text.Length > 0;
        PopItems.Children.Clear();
        PopNo.IsEnabled = PopItems.IsEnabled = true;
        PopPart.IsVisible = true;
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
        PopPart.IsVisible = false;
        Body.IsEnabled = true;
    }

    public Task<string?> ChooseAsync(string title, string text, IReadOnlyList<(string Key, string Label)> choices)
    {
        var answer = OpenPop(title, text);
        PopYes.IsVisible = false;
        PopProblem.IsVisible = false;
        foreach (var (key, label) in choices)
        {
            var b = new Button { Content = label, Margin = new Thickness(0, PopItems.Children.Count == 0 ? 0 : 8, 0, 0), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
            if (PopItems.Children.Count == 0 && choices.Count > 1) b.Classes.Add("primary");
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
        PopYes.IsVisible = true;
        PopProblem.IsVisible = false;
        (PopYes.Content, PopYes.IsEnabled) = (yes, true);
        List<Func<string>> fields = [];
        TextBox? firstField = null;
        foreach (var i in items) PopItems.Children.Add(Draw(i));
        using var stop = new CancellationTokenSource();
        bool going = false;
        _popGo = async () =>
        {
            if (going) return;
            going = true;
            PopProblem.IsVisible = false;
            (PopYes.IsEnabled, PopItems.IsEnabled, PopNo.IsEnabled, PopYes.Content) = (false, false, !final, "One moment...");
            string? problem = null;
            try { await act([.. fields.Select(f => f())], stop.Token); }
            catch (OperationCanceledException) { return; }
            catch (Exception e) when (e is WalletException or RpcException or System.Net.Http.HttpRequestException or IOException or UnauthorizedAccessException) { problem = e is System.Net.Http.HttpRequestException ? "The Bitgem node does not answer. Try again in a moment." : e.Message; }
            going = false;
            if (_pop != mine) return;
            if (problem is null) { mine.TrySetResult("yes"); return; }
            PopProblem.Text = problem;
            PopProblem.IsVisible = true;
            (PopYes.IsEnabled, PopItems.IsEnabled, PopNo.IsEnabled, PopYes.Content) = (true, true, true, yes);
        };
        if (firstField is { } f0) f0.Focus(); else PopYes.Focus();
        var ok = await answer is not null;
        stop.Cancel();
        return ok;

        Control Draw(PopupItem i)
        {
            var part = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            switch (i.Kind)
            {
                case PopupKind.Row:
                    var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
                    var value = new TextBlock { Text = i.Value, FontWeight = Avalonia.Media.FontWeight.SemiBold, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
                    DockPanel.SetDock(value, Dock.Right);
                    row.Children.Add(value);
                    row.Children.Add(new TextBlock { Text = i.Label, Classes = { "small" } });
                    return row;
                case PopupKind.Address:
                    part.Children.Add(new TextBlock { Text = i.Label, Classes = { "small" } });
                    part.Children.Add(new TextBlock { Text = i.Value, FontFamily = (Avalonia.Media.FontFamily)this.FindResource("Mono")!, FontSize = 12.5, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
                    return part;
                case PopupKind.Hint:
                    return new TextBlock { Text = i.Label, Classes = { "small" }, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
                case PopupKind.Words:
                    var grid = new Avalonia.Controls.Primitives.UniformGrid { Columns = 3 };
                    var words = i.Value.Split(' ');
                    for (int n = 0; n < words.Length; n++) grid.Children.Add(new TextBlock { Text = $"{n + 1,2} {words[n]}", FontFamily = (Avalonia.Media.FontFamily)this.FindResource("Mono")!, FontSize = 12.5, Margin = new Thickness(0, 0, 0, 9) });
                    return grid;
                default:
                    part.Children.Add(new TextBlock { Text = i.Label, Classes = { "label" } });
                    var t = new TextBox { Margin = new Thickness(0), Name = "Pop" + fields.Count };
                    if (i.Kind == PopupKind.Password) (t.PasswordChar, t.RevealPassword) = ('\u2022', false);
                    if (i.Kind is PopupKind.Line or PopupKind.File)
                    {
                        t.Text = i.Value;
                        firstField ??= t;
                        fields.Add(() => t.Text ?? "");
                        if (i.Kind == PopupKind.Line) { part.Children.Add(t); return part; }
                        var choose = new Button { Content = "Choose", Width = 92, Padding = new Thickness(0), HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
                        choose.Click += async (_, _) =>
                        {
                            var found = await StorageProvider.OpenFilePickerAsync(new() { Title = i.Label });
                            if (found.Count > 0 && Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(found[0]) is { } path) t.Text = path;
                        };
                        DockPanel.SetDock(choose, Dock.Right);
                        part.Children.Add(new DockPanel { Children = { choose, t } });
                        return part;
                    }
                    if (i.Value.Length > 0) (t.TextWrapping, t.Height, t.VerticalContentAlignment) = (Avalonia.Media.TextWrapping.Wrap, 92, Avalonia.Layout.VerticalAlignment.Top);
                    firstField ??= t;
                    fields.Add(() => t.Text ?? "");
                    part.Children.Add(t);
                    if (i.Value.Length > 0) part.Children.Add(new TextBlock { Text = i.Value, Classes = { "small" }, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) });
                    return part;
            }
        }
    }

    public void Tell(string text) => Avalonia.Threading.Dispatcher.UIThread.Post(() => { _lastInput = DateTime.UtcNow; if (_pop is not null && !PopItems.IsEnabled) PopYes.Content = text; });

    private void PopAnswered(object? sender, RoutedEventArgs e) { if (sender == PopYes) _popGo?.Invoke(); else _pop?.TrySetResult(null); }

    // ---- Tor ----

    /// <summary>The practice network stays on this computer, so it has no use for Tor.</summary>
    private static bool HasTor => !App.Net.Practice || App.TestTor;

    /// <summary>What the Tor switch does, with the version of the Tor of this app when it is installed.</summary>
    private static string TorText => "Hides your internet address from other members. Slower." + (App.Tor.Version is { } v ? $" Tor {v}." : "");

    private async void FlipTor(object? sender, RoutedEventArgs e)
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
        bool on = TorSwitch.IsChecked == true && HasTor;
        CountryRow.IsVisible = on && App.Tor.Installed;
        NewExitRow.IsVisible = CountryRow.IsVisible;
        if (!on || !App.Tor.Own) TorExit.IsVisible = false;
    }

    /// <summary>"Any" first, then the countries by name; the saved choice stays in the list even before the list of exits is known.</summary>
    private void FillCountries(IEnumerable<string> codes)
    {
        _fillingCountry = true;
        var all = codes.Append(M.Data.TorCountry ?? "").Where(c => c.Length == 2).Distinct().Select(c => (Code: c, Name: CountryName(c))).OrderBy(c => c.Name).ToList();
        Country.Items.Clear();
        Country.Items.Add(new ComboBoxItem { Content = "Any (Tor chooses)", Tag = "" });
        foreach (var (code, name) in all) Country.Items.Add(new ComboBoxItem { Content = name, Tag = code });
        Country.SelectedItem = Country.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == (M.Data.TorCountry ?? "")) ?? Country.Items[0];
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
        if (TorSwitch.IsChecked != true || !App.Tor.Own) { TorExit.IsVisible = false; return; }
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
        TorExit.IsVisible = true;
    }

    private async void CountryChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_fillingCountry || Country.SelectedItem is not ComboBoxItem { Tag: string code }) return;
        var wanted = code.Length == 2 ? code : null;
        if (wanted == M.Data.TorCountry) return;
        M.Data.TorCountry = wanted;
        M.Save();
        App.Tor.Country = wanted;
        if (TorSwitch.IsChecked == true && App.Tor.Own && App.Tor.Started != wanted && !await RestartTorAsync())
        {
            await AskAsync("Exit country", $"No Tor exit in {CountryName(wanted!)} works right now, so Tor chooses any country again.", null);
            M.Data.TorCountry = App.Tor.Country = null;
            M.Save();
            FillCountries(Country.Items.Cast<ComboBoxItem>().Select(i => (string)i.Tag!));
            await RestartTorAsync();
        }
    }

    /// <summary>Starts the Tor of this app again with the chosen country; false when it cannot reach anything that way.</summary>
    private async Task<bool> RestartTorAsync()
    {
        TorSwitch.IsEnabled = Country.IsEnabled = false;
        TorExit.IsVisible = false;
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
        // No question on top of the lock page.
        while (_locked) await Task.Delay(1000);
        if (!await AskAsync("Tor update", $"A newer Tor is available (release {newer}).\n\nUpdate it now? It comes from the Tor Project (torproject.org), about 24 MB, and is checked before it is installed.", "Update")) return;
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
            await AskAsync("Tor update failed", e.Message, null);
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
                if (!await AskAsync("Tor is not installed", "Tor is not installed on this computer.\n\nDownload and install the newest Tor now? It comes from the Tor Project (torproject.org), about 24 MB, and is checked before it is installed.", "Download")) return false;
                TorHint.Text = "Downloading Tor · 0%";
                await App.Tor.InstallAsync(new Progress<double>(p => TorHint.Text = $"Downloading Tor · {p:P0}"));
            }
            TorHint.Text = "Starting Tor · 0%";
            await App.Tor.StartAsync(new Progress<double>(p => TorHint.Text = $"Starting Tor · {p:P0}"));
            return true;
        }
        catch (Exception e) when (e is IOException or System.Net.Http.HttpRequestException or TimeoutException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception or TaskCanceledException)
        {
            await AskAsync("Tor is not available", e.Message, null);
            return false;
        }
        finally { TorHint.Text = TorText; TorSwitch.IsEnabled = true; }
    }

    // ---- Bitgem Miner VPS ----

    private VpsPopup Place => new(this, App.Vps);

    /// <summary>The card at the top of the settings.</summary>
    private void ShowPlace()
    {
        if (!App.Far) return;
        var p = Place;
        bool there = App.Vps.Connected;
        (VpsName.Text, VpsComputer.Text, VpsState.Text, VpsEngine.Text) = (App.Vps.Name, p.Computer, p.State, p.Engine);
        VpsState.Foreground = Brush(there ? "In" : "Mute");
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

    private async void UpdateVps(object? sender, RoutedEventArgs e) { await Place.UpdateAsync(); ShowEngine(); }
    private async void ChangeVpsAddress(object? sender, RoutedEventArgs e) { await Place.ChangeAddressAsync(); ShowPlace(); }
    private void OpenVpsKey(object? sender, RoutedEventArgs e) => OpenKeyFolder();

    /// <summary>Shows the SSH key in the file manager.</summary>
    internal static void OpenKeyFolder()
    {
        if (Path.GetDirectoryName(App.Vps.KeyPath) is not { } folder || !Directory.Exists(folder)) return;
        try { Process.Start(new ProcessStartInfo("xdg-open") { ArgumentList = { folder }, UseShellExecute = false })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private async void ChangeVpsKey(object? sender, RoutedEventArgs e) { await Place.ChangeKeyAsync(); ShowPlace(); }
    private async void RemoveVps(object? sender, RoutedEventArgs e) { await Place.RemoveAsync(); ShowEngine(); if (!App.Vps.Known) Lock(); }

    // ---- The lock ----

    private DateTime _lastInput = DateTime.UtcNow;
    private bool _locked;

    private void LockClick(object? sender, RoutedEventArgs e) => Lock();

    /// <summary>Hides everything behind the password. Mining and signing go on.</summary>
    public void Lock()
    {
        if (_locked) return;
        _locked = true;
        _qrOpen = false;
        ClosePop();
        AskPart.IsVisible = false;
        _asked?.TrySetResult(false);
        Body.IsEnabled = true;
        Body.IsVisible = false;
        LockPart.IsVisible = true;
        LockPart.Open();
    }

    public void Unlocked()
    {
        _locked = false;
        _lastInput = DateTime.UtcNow;
        LockPart.IsVisible = false;
        Body.IsVisible = true;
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
        var minutes = 5.0;
        if (minutes > 0 && DateTime.UtcNow - _lastInput > TimeSpan.FromMinutes(minutes)) Lock();
    }

    private bool _mayClose;
    private void KeepMining(object? sender, RoutedEventArgs e) { Overlay.IsVisible = false; Body.IsEnabled = true; }
    private void StopAndClose(object? sender, RoutedEventArgs e) { M.Stop(); _mayClose = true; Close(); }

    // Only for tests (--test-server): the card "Where it runs", from the first connection to Remove, as a person clicks it.
    private async Task TestVpsAsync(string server, string user, string secret, Action<bool, string> say, Func<Func<bool>, int, Task<bool>> until, Action<string> shot)
    {
        void Press(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        List<TextBox> Fields() => [.. PopItems.Children.OfType<StackPanel>().SelectMany(p => p.Children.OfType<TextBox>().Concat(p.Children.OfType<DockPanel>().SelectMany(d => d.Children.OfType<TextBox>())))];
        say(App.Title == "Bitgem Miner VPS" && _locked, "it begins with the VPS");
        shot("v1-first");
        await LockPart.MakeKeyAsync(false);
        var key = LockPart.OwnKeyText.Text ?? "";
        say(LockPart.KeyPart.IsVisible && !LockPart.PasswordPart.IsVisible && key.StartsWith("ssh-ed25519 ") && key.EndsWith(" miner") && LockPart.User.Text == "miner", "Create SSH key shows a key");
        await Task.Delay(300);
        shot("v2-key");
        await LockPart.MakeKeyAsync(true);
        say(LockPart.OwnKeyText.Text != key, "New key shows another one");
        say(await LockPart.ConnectAsync(server, "miner", "") is { Length: > 0 }, "a key that is not at the provider is refused");
        shot("v2b-key-refused");
        LockPart.LeaveKey(null, new RoutedEventArgs());
        say(LockPart.PasswordPart.IsVisible && LockPart.User.Text == "root", "Use a password goes back");
        say(await LockPart.ConnectAsync(server, user, "wrong") is { Length: > 0 }, "a wrong password of the server is refused");
        shot("v3-wrong-password");
        say(await LockPart.ConnectAsync(server, user, secret) is not { Length: > 0 } && App.Vps.Connected, "the page connects and installs");
        await Task.Delay(700);
        shot("v4-choose-password");
        var password = Guid.NewGuid().ToString("N");
        await LockPart.FillAsync(password);
        say(!_locked && await until(() => App.Lock.Exists, 5), "the app password is chosen on the VPS");
        M.SetAddress(Bech32m.Encode(App.Net.Hrp, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
        ChooseAlone(null, new RoutedEventArgs());
        StartOrStop(null, new RoutedEventArgs());
        say(await until(() => M.Linked && M.State == MiningState.Mining && M.Speed > 0, 40), "Start mines on the VPS");
        ShowAddress();
        shot("v5-mining");
        var paid = M.Data.Address;
        PasteOrChange(null, new RoutedEventArgs());
        await until(() => PopPart.IsVisible, 5);
        Fields()[0].Text = "wrong password";
        Press(PopYes);
        say(await until(() => PopProblem.IsVisible, 10) && M.Data.Address == paid, "Change needs the password of the VPS");
        shot("v6-change");
        Press(PopNo);
        await until(() => !PopPart.IsVisible, 5);
        ChooseValidator(null, new RoutedEventArgs());
        say(await until(() => App.Validator.Known, 15), "the validator page knows the network there");
        shot("v7-validator");
        ChooseSettings(null, new RoutedEventArgs());
        shot("v8-settings");
        Press(VpsAddress);
        await until(() => PopPart.IsVisible, 5);
        Fields()[0].Text = "192.0.2.99";
        Press(PopYes);
        say(await until(() => PopProblem.IsVisible, 10) && App.Vps.Name == server, "an address without an answer is not taken");
        shot("v8a-address");
        Fields()[0].Text = "192.0.2.20";
        Press(PopYes);
        say(await until(() => !PopPart.IsVisible, 20) && App.Vps.Name == "192.0.2.20" && M.State == MiningState.Mining, "the address is changed and it mines on");
        Press(VpsKey);
        await until(() => PopPart.IsVisible, 5);
        shot("v8b-change-key");
        Fields()[0].Text = "wrong password";
        Press(PopYes);
        say(await until(() => PopProblem.IsVisible, 10), "Change key needs the app password");
        Fields()[0].Text = password;
        Press(PopYes);
        say(await until(() => !PopPart.IsVisible, 20) && M.State == MiningState.Mining, "the key is changed and it mines on");
        Lock();
        await Task.Delay(300);
        shot("v9-locked");
        await LockPart.FillAsync("wrong password");
        say(_locked, "a wrong password does not open it");
        await LockPart.FillAsync(password);
        say(!_locked, "the right one does");
        Press(VpsRemove);
        await until(() => PopPart.IsVisible, 5);
        shot("v10-remove");
        Fields()[0].Text = password;
        Press(PopYes);
        say(await until(() => !PopPart.IsVisible && !App.Vps.Known && _locked, 40), "removed");
        await Task.Delay(500);
        shot("v11-removed");
        Console.WriteLine("DONE");
        Close();
    }

    // Only for tests (--test-tor): the card of Tor under Settings, with the Tor that lies in the test's folder, or a download of it.
    private async Task TestTorAsync(Action<bool, string> say, Func<Func<bool>, int, Task<bool>> until, Action<string> shot)
    {
        void Press(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Flip() { TorSwitch.IsChecked = TorSwitch.IsChecked != true; FlipTor(null, new RoutedEventArgs()); }
        ChooseSettings(null, new RoutedEventArgs());
        shot("t1-off");
        say(TorSwitch.IsChecked != true && !CountryRow.IsVisible, "Tor is off, without the country");
        bool had = App.Tor.Installed;
        Flip();
        if (!had)
        {
            await until(() => AskPart.IsVisible, 5);
            shot("t2-ask");
            Press(AskNo);
            say(await until(() => TorSwitch.IsChecked == false && !AskPart.IsVisible, 5), "without a yes nothing is installed");
            Flip();
            await until(() => AskPart.IsVisible, 5);
            Press(AskYes);
        }
        say(await until(() => App.Tor.Own && M.Tor && CountryRow.IsVisible, 50), "Tor runs and is used");
        await until(() => Country.Items.Count > 5, 8);
        await until(() => TorExit.IsVisible, 16);
        shot("t3-on");
        say(Country.Items.Count > 0, $"{Country.Items.Count} countries, {TorHint.Text}, {TorExit.Text}");
        Flip();
        say(await until(() => !App.Tor.Own && !M.Tor && !CountryRow.IsVisible, 5), "off again, Tor has stopped");
        shot("t4-off");
        Console.WriteLine("DONE");
        Close();
    }

    // Only for tests (--shots): mine a block alone, then together, take a picture of each, stop and close.
    private async Task TestAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var start = Stopwatch.StartNew();
        void Say(bool ok, string what) => Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {start.Elapsed.TotalSeconds,5:0.0} s  {what}");
        async Task<bool> Until(Func<bool> done, int seconds)
        {
            for (var t = Stopwatch.StartNew(); t.Elapsed.TotalSeconds < seconds; await Task.Delay(200)) if (done()) return true;
            return done();
        }
        void Shot(string name)
        {
            Refresh();
            // The picture must show the new figures and lines, laid out.
            Root.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Root.UpdateLayout();
            var size = new PixelSize((int)Root.Bounds.Width, (int)Root.Bounds.Height);
            using var b = new RenderTargetBitmap(size);
            b.Render(Root);
#pragma warning disable CS0618 // PNG with the default options is all a test needs
            b.Save(Path.Combine(folder, name + ".png"));
#pragma warning restore CS0618
        }
        bool Logged(string text) => M.Log.Any(l => l.Text.Contains(text));
        // A throw-away password for the test's own folder.
        var password = Guid.NewGuid().ToString("N");
        if (App.TestServer?.Split(',') is [var server, var user, var secret]) { await TestVpsAsync(server, user, File.ReadAllText(secret).Trim(), Say, Until, Shot); return; }
        Shot("00-new-password");
        await LockPart.FillAsync(password);
        if (App.TestTor) { await TestTorAsync(Say, Until, Shot); return; }
        Say(!_locked && App.Lock.Exists, "a password is set and the window opens");
        Say(M.Data.Address.Length > 0, "the address is set");
        StartOrStop(null, new RoutedEventArgs());
        Say(await Until(() => M.State == MiningState.Mining, 40), "it mines");
        Say(await Until(() => Logged("Node accepted block"), 60), "a block is found and accepted");
        await Task.Delay(1200);
        Shot("01-mining");
        ChooseTogether(null, new RoutedEventArgs());
        Say(await Until(() => M.Pool is not null && M.Log.Any(l => l.Text.StartsWith("Share ")), 60), "it mines together and finds a share");
        Say(await Until(() => Logged("Pool found block"), 60), "the pool finds a block");
        await Task.Delay(1200);
        Shot("02-together");
        // Two validators that only this test knows, with pools that nobody runs: the page and its list.
        ChoosePool(null, new RoutedEventArgs());
        Say(M.Mode == MineMode.Together && !(_pools.Count > 0), "without a pool to join, mining goes on as it was");
        Shot("02b-pool-empty");
        PoolKey Key() { var seed = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32); return new(Convert.ToHexStringLower(seed), Convert.ToHexStringLower([.. System.Security.Cryptography.SHA256.HashData(Mldsa.PublicKey(seed)).Reverse()]), M.Data.Address); }
        var (one, two) = (Key(), Key());
        M.Names = id => Task.FromResult<string?>(id == one.Id ? "Garuda" : id == two.Id ? "Nusantara Stake" : null);
        await M.Board.TakeAsync(PoolOffer.Make(App.Net, one, 1, true, 12, 48_300));
        await M.Board.TakeAsync(PoolOffer.Make(App.Net, two, 0, true, 3, 9_120));
        Refresh();
        Say(_pools.Count == 2 && _pools.All(p => p.Button == "Join"), "two pools are in the list");
        Shot("02c-pool-list");
        M.Join(_pools[0].Offer, _pools[0].Title);
        ShowThreads();
        Say(await Until(() => M.Mode == MineMode.Pool && M.Pool?.Rules.Fee == 1 && M.State == MiningState.Mining, 15), "it mines in the pool that was joined");
        await Task.Delay(1200);
        Shot("02d-pool-joined");
        ChooseTogether(null, new RoutedEventArgs());
        Lock();
        Shot("06-locked");
        await LockPart.FillAsync("not the password");
        Say(_locked && M.Wanted, "a wrong password does not open it, and mining goes on");
        Shot("07-wrong");
        await LockPart.FillAsync(password);
        Say(!_locked, "the password opens it");
        ChooseAlone(null, new RoutedEventArgs());
        StartOrStop(null, new RoutedEventArgs());
        Say(await Until(() => M.State == MiningState.Off, 10), "it stops");
        Shot("03-stopped");
        ChooseValidator(null, new RoutedEventArgs());
        Say(await Until(() => App.Validator.Known, 15), "the validator page knows the network");
        // The wallet popup: create a throw-away wallet and connect it.
        Button Pop(string label) => PopItems.Children.OfType<Button>().First(b => (string?)b.Content == label);
        void Press(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        List<TextBox> Fields() => [.. PopItems.Children.OfType<StackPanel>().SelectMany(p => p.Children.OfType<TextBox>())];
        App.Mining.SetRedeem("");
        ValidatorPart.Refresh();
        await Until(() => ValidatorPart.ActButton is { IsEffectivelyVisible: true } b && (string?)b.Content == "Connect", 20);
        Press(ValidatorPart.ActButton);
        await Until(() => PopPart.IsVisible, 5);
        Shot("05b-popup");
        Press(Pop("Create wallet"));
        await Until(() => PopYes.IsVisible && (string?)PopYes.Content == "I wrote them down", 5);
        var words = PopItems.Children.OfType<Avalonia.Controls.Primitives.UniformGrid>().First().Children.OfType<TextBlock>().Select(t => t.Text!.Trim().Split(' ')[1]).ToArray();
        Shot("05c-words");
        Press(PopYes);
        await Until(() => Fields().Count == 5, 5);
        var labels = PopItems.Children.OfType<StackPanel>().Select(p => p.Children.OfType<TextBlock>().First().Text!).ToArray();
        for (int k = 0; k < 3; k++) Fields()[k].Text = words[int.Parse(labels[k][5..]) - 1];
        var lastPassword = "test-only-" + Guid.NewGuid().ToString("N");
        Fields()[3].Text = Fields()[4].Text = lastPassword;
        Shot("05d-check");
        Press(PopYes);
        Say(await Until(() => App.Mining.Data.Redeem.Length > 0 && !PopPart.IsVisible, 20), "a wallet is created in the popup and connected");
        Shot("05e-connected");
        // A private key, a throw-away one too.
        var first = App.Mining.Data.Redeem;
        var walletPassword = lastPassword;
        // The same wallet after Bitgem Wallet gave it a vault account.
        using (var file = Vault.Open(Path.Combine(App.WalletFolder, "wallets.dat"), walletPassword))
        {
            var its = file.Wallets.First(w => w.HasGem);
            using (var keys = file.Keys(its)) its.Accounts.Add(new() { Address = keys.VaultAddress(0, App.Net), Name = "Vault" });
            file.Save();
        }
        // The vault of the same wallet, for the validator and for its reward.
        App.Mining.SetRedeem("");
        ValidatorPart.Refresh();
        await Until(() => ValidatorPart.ActButton is { IsEffectivelyVisible: true, IsEnabled: true } b && (string?)b.Content == "Connect", 20);
        Press(ValidatorPart.ActButton);
        await Until(() => PopPart.IsVisible, 5);
        Press(Pop("Use my wallet"));
        await Until(() => Fields().Count == 1, 5);
        Fields()[0].Text = walletPassword;
        Press(PopYes);
        await Until(() => PopItems.Children.OfType<Button>().Any(b => ((string?)b.Content ?? "").EndsWith("Vault")), 15);
        Shot("05e2-which");
        Press(PopItems.Children.OfType<Button>().First(b => ((string?)b.Content ?? "").EndsWith("Vault")));
        await Until(() => (string?)PopYes.Content == "Connect" && PopYes.IsVisible, 10);
        Press(PopYes);
        Say(await Until(() => Bech32m.IsVault(App.Mining.Data.Redeem, App.Net) && !PopPart.IsVisible, 10), "the vault of the wallet is connected");
        Say(M.Data.Address.Length > 0 && !Bech32m.IsVault(M.Data.Address, App.Net), "mining still pays an everyday address");
        App.Mining.SetReward(App.Mining.Data.Redeem);
        ValidatorPart.Refresh();
        Shot("05e3-vault");
        App.Mining.SetRedeem("");
        ValidatorPart.Refresh();
        await Until(() => ValidatorPart.ActButton is { IsEffectivelyVisible: true, IsEnabled: true } b && (string?)b.Content == "Connect", 20);
        Press(ValidatorPart.ActButton);
        await Until(() => PopPart.IsVisible, 5);
        Press(Pop("Import wallet"));
        await Until(() => Fields().Count == 2, 5);
        (Fields()[0].Text, Fields()[1].Text) = (Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), walletPassword);
        Shot("05f-key");
        Press(PopYes);
        await Until(() => (string?)PopYes.Content == "Yes, connect", 10);
        Shot("05g-key-address");
        Press(PopYes);
        Say(await Until(() => App.Mining.Data.Redeem.Length > 0 && App.Mining.Data.Redeem != first && !PopPart.IsVisible, 20), "a private key is imported and connected");
        Shot("05-validator");
        // The address that mining pays, and the reward address: Change asks for the app password.
        var paid = M.Data.Address;
        ChooseAlone(null, new RoutedEventArgs());
        PasteOrChange(null, new RoutedEventArgs());
        await Until(() => PopPart.IsVisible && Fields().Count == 1, 5);
        Shot("05k-address-password");
        Say(M.Data.Address == paid, "Change asks before it frees the GEM address");
        Fields()[0].Text = password;
        Press(PopYes);
        Say(await Until(() => !PopPart.IsVisible && M.Data.Address.Length == 0, 10), "the app password frees it");
        M.SetAddress(paid);
        ShowAddress();
        ChooseValidator(null, new RoutedEventArgs());
        App.Mining.SetReward(M.Data.Address);
        ValidatorPart.Refresh();
        Press(ValidatorPart.RewardChange);
        await Until(() => PopPart.IsVisible && Fields().Count == 1, 5);
        Fields()[0].Text = "not the password";
        Press(PopYes);
        Say(await Until(() => PopProblem.IsVisible, 10) && App.Mining.Data.Reward.Length > 0, "a wrong password does not free the reward address");
        Shot("05i-reward-password");
        Fields()[0].Text = password;
        Press(PopYes);
        Say(await Until(() => !PopPart.IsVisible && App.Mining.Data.Reward.Length == 0, 10), "the app password does");
        Shot("05j-reward-free");
        Root.UpdateLayout();
        MinePage.ScrollToEnd();
        Shot("05h-validator-end");
        ChooseLog(null, new RoutedEventArgs());
        Shot("09-log");
        ChooseSettings(null, new RoutedEventArgs());
        Shot("10-settings");
        Donate(null, new RoutedEventArgs());
        Say(QrPart.IsVisible && QrAddress.Text!.StartsWith(App.Net.Hrp + "1"), "the donation address is of this network");
        Shot("11-donate");
        CancelQr(null, new RoutedEventArgs());
        Say(await Until(() => !QrPart.IsVisible && Body.IsEnabled, 3), "the donation page closes");
        ChooseAlone(null, new RoutedEventArgs());
        var address = M.Data.Address;
        Lock();
        LockPart.DeleteNow();
        Shot("08-deleted");
        Say(_locked && !App.Lock.Exists && M.Data.Address == "" && M.Data.Blocks.Count == 0 && M.Log.Count == 0 && !File.Exists(M.LogFile), "deleting the app data leaves no password, address, block or log");
        password = Guid.NewGuid().ToString("N");
        await LockPart.FillAsync(password);
        Say(!_locked, "a new password opens the empty app");
        M.SetAddress(address);
        M.Start();
        await Until(() => M.Wanted, 5);
        Close();
        Say(Overlay.IsVisible, "closing while mining asks first");
        Shot("04-close");
        StopAndClose(null, new RoutedEventArgs());
        Console.WriteLine("DONE");
    }
}
